using UnityEngine;
using UnityEngine.Rendering;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Weather;
using DaggerfallWorkshop.Utility;

namespace IliacHorizon
{
    public sealed partial class Horizon
    {
        const int MistGrid=16, MistRadius=7, MistDim=MistGrid*(MistRadius*2+1)+1;
        const CameraEvent MistEvent=CameraEvent.BeforeForwardAlpha;
        Material mist;
        CommandBuffer mistDraw;
        Camera mistCamera;
        Texture2D mistField;
        Color[] mistSamples, mistPools;
        float[] ground, moisture, lastGround, lastMoisture;
        Color[] lastMist, lastPools;
        int[] changed;
        int mistX,mistY;
        bool haveMist,reuseMistTerrain;
        float mistScale;
        readonly bool[] mistNative=new bool[MistDim*MistDim];
        readonly bool[] previousNative=new bool[MistDim*MistDim];

        // Summed-area table of changed height or water samples. A final
        // lobe depends on four cells of smoothing plus twelve of shelter.
        bool ReuseMist(int x,int y,int dx,int dz,int r)
        {
            const int stride=MistDim+1;
            if(!haveMist || x<r || y<r || x>=MistDim-r || y>=MistDim-r ||
                x+dx<r || y+dz<r || x+dx>=MistDim-r || y+dz>=MistDim-r) return false;
            int a=x-r+(y-r)*stride,b=a+2*r+1,c=a+(2*r+1)*stride;
            return changed[a]-changed[b]-changed[c]+changed[c+2*r+1]==0;
        }
        float fogStrength=1, weatherWeight=-1;
        bool fogDirty=true, addedDepth;

        void InitValleyFog(Shader shader)
        {
            if(!shader || !shader.isSupported || !SystemInfo.SupportsTextureFormat(TextureFormat.RGBAHalf))
            {
                Debug.LogWarning("[IliacHorizon] Valley fog unavailable on this renderer.");
                return;
            }
            mist=new Material(shader);
        }

        // Return scattering colour in the renderer's working space.
        static Color NightAir()
        {
            Color moon=Shader.GetGlobalVector("_IliacMoonColor");
            Color sky=RenderSettings.ambientLight.linear;
            Color air=new Color(.005f,.008f,.014f)+sky*(.12f/Mathf.Max(1,sky.maxColorComponent*10))+moon*.055f;
            air.a=1;
            return QualitySettings.activeColorSpace==ColorSpace.Linear ? air : air.gamma;
        }

        static float Morning(float hour)
        {
            float t=hour-DaggerfallDateTime.DawnHour;
            return Mathf.SmoothStep(0,1,(t+3)/3)*(1-Mathf.SmoothStep(0,1,(t-.25f)/3.75f));
        }

        void UpdateValleyFog(GameManager game,StreamingWorld world,Camera camera)
        {
            var weather=game.WeatherManager;
            var now=DaggerfallUnity.Instance.WorldTime.Now;
            float hour=now.Hour+(now.Minute+now.Second/60f)/60f;
            float morning=Morning(hour);
            if(!mist || fogStrength<=0 || morning<=0 || !weather || !weather.PlayerWeather || !game.PlayerMotor ||
               game.PlayerMotor.IsSwimming || camera.orthographic)
            {
                DetachValleyFog();
                weatherWeight=-1;
                return;
            }

            // A cold pool responds to sustained weather, not individual gusts.
            float sky;
            switch(weather.PlayerWeather.WeatherType)
            {
                case WeatherType.Sunny: sky=1;break;
                case WeatherType.Cloudy: sky=.60f;break;
                case WeatherType.Overcast: sky=.19f;break;
                default: sky=0;break;
            }
            float target=sky;
            weatherWeight=weatherWeight<0 ? target : Mathf.MoveTowards(weatherWeight,target,Time.deltaTime*.055f);
            float daylight=Mathf.SmoothStep(0,1,(hour-DaggerfallDateTime.DawnHour)/2f);
            float strength=morning*weatherWeight*fogStrength*Mathf.Lerp(.60f,1.48f,daylight);
            // Keep the last complete field anchored to Horizon while DFU
            // streams the next ring. Never sample a partly loaded tile set.
            if(strength<.001f || (terrainStreaming && !haveMist))
            {
                DetachValleyFog();
                return;
            }
            if(!terrainStreaming && (fogDirty || !mistField))
            {
                var timer=System.Diagnostics.Stopwatch.StartNew();
                BuildMistField(world);
                if(timer.ElapsedMilliseconds>=10)
                    Debug.Log($"[IliacHorizon] Valley fog {timer.ElapsedMilliseconds}ms");
            }
            // The cached field can outlive its original centre during streaming.
            var origin=terrainRenderer.transform.position+new Vector3(
                (mistX+MistRadius-previousX)*tileSize,0,(previousY-mistY+MistRadius)*tileSize);
            float side=(MistDim-1)*tileSize/MistGrid;
            mist.SetVector("_MistOrigin",new Vector4(origin.x-MistRadius*tileSize,origin.y,
                origin.z-MistRadius*tileSize,1/side));
            mist.SetFloat("_MistCell",2*tileSize/MistGrid);
            mist.SetVector("_MistParams",new Vector4(strength,Mathf.Sqrt(morning),tileSize*5.5f,1f/MistDim));
            Color day=Color.Lerp(new Color(.83f,.84f,.85f),RenderSettings.fogColor,.32f);
            mist.SetVector("_MistColor",Color.Lerp(NightAir(),day,daylight));
            if(mistCamera==camera) return;
            DetachValleyFog();
            mistCamera=camera;
            addedDepth=(camera.depthTextureMode&DepthTextureMode.Depth)==0;
            camera.depthTextureMode|=DepthTextureMode.Depth;
            if(mistDraw==null)
            {
                mistDraw=new CommandBuffer { name="Iliac valley fog" };
                mistDraw.DrawProcedural(Matrix4x4.identity,mist,0,MeshTopology.Triangles,3);
            }
            camera.AddCommandBuffer(MistEvent,mistDraw);
        }

        // Test both sides of each axis. A single steep uphill side is a
        // hillside, while two opposing slopes can contain a cold air pool.
        float Shelter(int n,int step)
        {
            return Mathf.Min(ground[n-step],ground[n+step])-ground[n];
        }

        void BuildMistField(StreamingWorld world)
        {
            if(!mistField)
            {
                mistField=new Texture2D(MistDim,MistDim,TextureFormat.RGBAHalf,false,true)
                    { filterMode=FilterMode.Bilinear,wrapMode=TextureWrapMode.Clamp };
                mistSamples=new Color[MistDim*MistDim];
                mistPools=new Color[mistSamples.Length];
                ground=new float[mistSamples.Length];
                moisture=new float[mistSamples.Length];
                lastGround=new float[ground.Length];
                lastMoisture=new float[ground.Length];
                lastMist=new Color[ground.Length];
                lastPools=new Color[ground.Length];
                changed=new int[(MistDim+1)*(MistDim+1)];
                mist.SetTexture("_MistField",mistField);
            }
            var sampler=DaggerfallUnity.Instance.TerrainSampler;
            float ocean=sampler.OceanElevation,scale=world.TerrainScale;
            int x0=world.MapPixelX-MistRadius,y0=world.MapPixelY+MistRadius;
            int shiftX=(x0-mistX)*MistGrid,shiftZ=(mistY-y0)*MistGrid;
            bool reuse=haveMist && reuseMistTerrain && scale==mistScale && samples.Count==0;
            // Each native tile is read once. The outer band uses the same
            // fractional elevation source as the distant landscape.
            for(int j=0;j<=2*MistRadius;j++)
            for(int i=0;i<=2*MistRadius;i++)
            {
                int mx=x0+i,my=y0-j;
                var obj=Mathf.Abs(i-MistRadius)<=world.TerrainDistance && Mathf.Abs(j-MistRadius)<=world.TerrainDistance
                    ? world.GetTerrainFromPixel(mx,my) : null;
                var tile=obj ? obj.GetComponent<DaggerfallTerrain>() : null;
                var samples=tile ? tile.MapData.heightmapSamples : null;
                int last=samples==null ? 0 : samples.GetLength(0)-1;
                for(int v=0;v<(j==2*MistRadius ? MistGrid+1 : MistGrid);v++)
                for(int u=0;u<(i==2*MistRadius ? MistGrid+1 : MistGrid);u++)
                {
                    int n=i*MistGrid+u+(j*MistGrid+v)*MistDim;
                    float x=mx+u/(float)MistGrid,y=my-v/(float)MistGrid;
                    mistNative[n]=last>0;
                    int old=n+shiftX+shiftZ*MistDim;
                    // Reuse only unchanged distant samples. Newly loaded, promoted
                    // and retired native tiles must use the current height source.
                    if(last>0) ground[n]=samples[v*last/MistGrid,u*last/MistGrid]*sampler.MaxTerrainHeight*scale;
                    else if(reuse && (uint)(n%MistDim+shiftX)<MistDim && (uint)(n/MistDim+shiftZ)<MistDim && !previousNative[old])
                        ground[n]=lastGround[old];
                    else ground[n]=SmoothHeight(Mathf.Clamp(x,0,999),Mathf.Clamp(y,0,499),ocean)*scale;
                    var key=new Vector2Int((int)(x*RiverGrid),(int)(y*RiverGrid));
                    moisture[n]=riverGrid.ContainsKey(key) ? 1 : 0;
                }
            }
            System.Array.Copy(mistNative,previousNative,mistNative.Length);
            mistScale=scale;
            reuseMistTerrain=true;
            if(haveMist)
            {
                for(int z=0;z<MistDim;z++)
                {
                    int count=0;
                    for(int x=0;x<MistDim;x++)
                    {
                        int n=x+z*MistDim,old=n+shiftX+shiftZ*MistDim;
                        if(x+shiftX<0 || x+shiftX>=MistDim || z+shiftZ<0 || z+shiftZ>=MistDim ||
                            ground[n]!=lastGround[old] || moisture[n]!=lastMoisture[old]) count++;
                        int id=x+1+(z+1)*(MistDim+1);
                        changed[id]=count+changed[id-MistDim-1];
                    }
                }
            }
            for(int z=0;z<MistDim;z++)
            for(int x=0;x<MistDim;x++)
            {
                int n=x+z*MistDim;
                float h=ground[n];
                mistPools[n]=mistSamples[n]=new Color(h,0,0,0);
                if(x<12 || z<12 || x>=MistDim-12 || z>=MistDim-12 || h<=ocean*scale+.3f) continue;
                if(ReuseMist(x,z,shiftX,shiftZ,12))
                {
                    mistPools[n]=lastPools[n+shiftX+shiftZ*MistDim];
                    continue;
                }
                float pool=0,wet=0;
                for(int r=4;r<=12;r+=4)
                {
                    float axis=Mathf.Max(Shelter(n,r),Shelter(n,r*MistDim));
                    float diagonal=Mathf.Max(Shelter(n,r*(MistDim+1)),Shelter(n,r*(MistDim-1)));
                    float mean=(ground[n-r]+ground[n+r]+ground[n-r*MistDim]+ground[n+r*MistDim])*.25f;
                    pool=Mathf.Max(pool,Mathf.Min(Mathf.Max(axis,diagonal),mean-h));
                }
                for(int dz=-3;dz<=3;dz++)
                for(int dx=-3;dx<=3;dx++)
                    wet=Mathf.Max(wet,moisture[n+dz*MistDim+dx]*(1-(dx*dx+dz*dz)/13f));
                float sheltered=Mathf.SmoothStep(0,1,(pool-1)/18);
                float low=Mathf.Min(Mathf.Min(ground[n-3],ground[n+3]),Mathf.Min(ground[n-3*MistDim],ground[n+3*MistDim]));
                float river=wet*(1-Mathf.SmoothStep(0,1,(h-low)/14f));
                float depth=Mathf.Min(54,pool*.75f+river*18);
                float density=Mathf.Clamp01(sheltered+river*.77f);
                mistPools[n]=new Color(h,depth,density,1);
            }
            // Round narrow pools without transporting mist up steep slopes.
            // Use map coordinates so patches stay put as the grid streams.
            for(int z=12;z<MistDim-12;z++)
            for(int x=12;x<MistDim-12;x++)
            {
                int n=x+z*MistDim;
                if(ReuseMist(x,z,shiftX,shiftZ,16))
                {
                    mistSamples[n]=lastMist[n+shiftX+shiftZ*MistDim];
                    continue;
                }
                if(mistPools[n].a==0) continue;
                float mass=0,height=0,total=0;
                for(int dz=-4;dz<=4;dz++)
                for(int dx=-4;dx<=4;dx++)
                {
                    int r2=dx*dx+dz*dz;
                    if(r2>=17) continue;
                    float w=1-r2/17f;
                    w*=w;
                    total+=w;
                    Color q=mistPools[n+dz*MistDim+dx];
                    if(q.b<=0) continue;
                    float rise=Mathf.Max(0,ground[n]-q.r);
                    float available=Mathf.Clamp01(1-rise/(q.g+4));
                    float weight=w*q.b*available;
                    mass+=weight;
                    height+=weight*q.g*available;
                }
                if(mass<=0) continue;
                float u=x0+x/(float)MistGrid,v=y0-z/(float)MistGrid;
                float patch=Mathf.PerlinNoise(u*1.35f,v*1.35f)*.7f+Mathf.PerlinNoise(u*3.1f,v*3.1f)*.3f;
                float lobe=Mathf.SmoothStep(0,1,(patch-.22f)/.51f);
                float density=mass/total*(.28f+1.15f*lobe);
                float depth=height/mass*Mathf.Sqrt(Mathf.Clamp01(density*3))*(.65f+.68f*lobe);
                mistSamples[n]=new Color(ground[n],depth,density,1);
            }
            mistField.SetPixels(mistSamples);
            mistField.Apply(false,false);
            mistX=x0;mistY=y0;haveMist=true;
            var tmp=ground;ground=lastGround;lastGround=tmp;
            tmp=moisture;moisture=lastMoisture;lastMoisture=tmp;
            var colors=mistSamples;mistSamples=lastMist;lastMist=colors;
            colors=mistPools;mistPools=lastPools;lastPools=colors;
            fogDirty=false;
        }

        void DetachValleyFog()
        {
            if(mistCamera)
            {
                mistCamera.RemoveCommandBuffer(MistEvent,mistDraw);
                if(addedDepth && mistCamera.depthTextureMode==DepthTextureMode.Depth)
                    mistCamera.depthTextureMode=DepthTextureMode.None;
            }
            mistCamera=null;
        }

        void DisposeValleyFog()
        {
            DetachValleyFog();
            if(mistDraw!=null) mistDraw.Release();
            Destroy(mistField);
            Destroy(mist);
        }
    }
}

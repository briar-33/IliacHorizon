using System;
using System.Collections.Generic;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using UnityEngine;

namespace IliacHorizon
{
    public sealed partial class Horizon
    {
        // Work in the same colour space as the terrain shader. Read only a small
        // downsample, even for replacement textures without CPU read access.
        Material sampleMaterial;
        Texture2D swatch;
        readonly Vector4[] rects = new Vector4[4];
        readonly Dictionary<int, Color[]> groundRecords = new Dictionary<int, Color[]>();
        readonly Dictionary<int, GroundPalette> liveGround = new Dictionary<int, GroundPalette>();
        readonly Dictionary<int, Texture> groundSources = new Dictionary<int, Texture>();
        readonly Dictionary<int, Stand> stands = new Dictionary<int, Stand>();
        readonly List<Vector4> sizes = new List<Vector4>();
        readonly List<Vector2> atlasUV = new List<Vector2>();
        readonly List<Vector4> treeData = new List<Vector4>();
        bool adaptationFailed;

        sealed class Stand
        {
            public int Tiles, Trees;
            public float TotalHeight, Area;
            public Texture Atlas;
            public Color Tint;
            public Texture ModelTexture;
            public Color ModelTint;
            public int Models;
        }

        Color[] ReadSwatches(Texture source, bool array, bool alphaCutout, int dimension=0)
        {
            if (!swatch)
                swatch = new Texture2D(64, 16, TextureFormat.RGBA32, false, true);
            var active = RenderTexture.active;
            var target = RenderTexture.GetTemporary(64, 16, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            try
            {
                // Combine terrain and road records in a single GPU readback.
                bool ground=dimension>0;
                int last=array ? ((Texture2DArray)source).depth-1 : dimension*dimension/4-1;
                float pixelsPerTile=array ? source.width : source.width/(float)Math.Max(1,dimension);
                float mip=ground ? Mathf.Max(0,Mathf.Log(pixelsPerTile/4f,2f)) : 0;
                sampleMaterial.SetVector("_GroundSample",new Vector4(dimension,last,mip,ground ? 1 : 0));
                if (array)
                    sampleMaterial.SetTexture("_Layers", source);
                else
                {
                    sampleMaterial.SetTexture("_Atlas", source);
                    sampleMaterial.SetVectorArray("_Rects", rects);
                }
                Graphics.Blit(Texture2D.whiteTexture, target, sampleMaterial, array ? 1 : 0);
                swatch.ReadPixels(new Rect(0,0,64,16), 0, 0, false);
                var pixels = swatch.GetPixels32();
                var result = new Color[ground ? 64 : 4];
                for (int k = 0; k < result.Length; k++)
                {
                    Color sum = Color.clear;
                    int count = 0;
                    int side=ground ? 4 : 16;
                    int cols=64/side;
                    for (int y = 0; y < side; y++)
                    for (int x = 0; x < side; x++)
                    {
                        Color32 c = pixels[(y+k/cols*side)*64+(k%cols)*side+x];
                        if (alphaCutout && c.a < 128) continue;
                        sum += (Color)c;
                        count++;
                    }
                    if (count > 0) result[k] = sum / count;
                }
                return result;
            }
            finally
            {
                RenderTexture.active = active;
                RenderTexture.ReleaseTemporary(target);
            }
        }

        readonly int[] patchArchives=new int[4];
        static readonly string[] patchNames={"","_Biome1","_Biome2","_Biome3"};
        bool groundWarning;
        readonly HashSet<int> sampledGround=new HashSet<int>();

        void ReadGround(Material mat,int archive,Texture source=null)
        {
            if(!mat) return;
            if(!source && mat.HasProperty("_TileTexArr")) source=mat.GetTexture("_TileTexArr");
            if(!source && mat.HasProperty("_TileAtlasTex")) source=mat.GetTexture("_TileAtlasTex");
            if(!source || (groundSources.TryGetValue(archive,out var previous) && previous==source)) return;
            if(!sampledGround.Add(archive)) return;
            bool array=source is Texture2DArray;
            int dim=mat.HasProperty("_TilesetDim") ? Mathf.RoundToInt(mat.GetFloat("_TilesetDim")) : 16;
            int records=array ? ((Texture2DArray)source).depth : dim*dim/4;
            if(records<4 || (array && sampleMaterial.passCount<2) || (!array && !(source is Texture2D))) return;
            Color[] c=ReadSwatches(source,array,false,Math.Max(1,dim));
            if(c[2].grayscale<.001f) return;
            resetGrid=true;
            liveGround[archive]=new GroundPalette {Water=c[0],Dirt=c[1],Grass=c[2],Stone=c[3],
                Paving=records>46 ? c[46] : c[3],Tracks=records>54 ? c[54] : c[1]};
            groundRecords[archive]=c;
            groundSources[archive]=source;
            Debug.Log($"[IliacHorizon] Ground palette {archive} from {source.name} ({source.width}px) grass={c[2]} dirt={c[1]}");
        }

        void ReadPatch(Material mat,int x,int y,bool winter)
        {
            if(!mat) return;
            var maps=DaggerfallUnity.Instance.ContentReader.MapFileReader;
            int first=GroundArchive(maps,x,y,winter);
            ReadGround(mat,first);
            if(!mat.HasProperty("_BiomeWeights")) return;
            // Match the centre-first archive order of the Lands blending shader.
            patchArchives[0]=first;
            int count=1;
            for(int k=1;k<9 && count<4;k++)
            {
                int i=(k+4)%9;
                int id=GroundArchive(maps,Mathf.Clamp(x+i%3-1,0,999),Mathf.Clamp(y+1-i/3,0,499),winter);
                if(Array.IndexOf(patchArchives,id,0,count)>=0) continue;
                patchArchives[count]=id;
                if(!liveGround.ContainsKey(id) && mat.HasProperty(patchNames[count]))
                {
                    var extra=mat.GetTexture(patchNames[count]);
                    if(extra && extra!=mat.GetTexture(mat.HasProperty("_TileTexArr") ? "_TileTexArr" : "_TileAtlasTex"))
                        ReadGround(mat,id,extra);
                }
                count++;
            }
        }

        // DFU asset injection replaces some or all billboards with Unity tree instances.
        // Sample at most 128 instances per tile and query prototype bounds only once.
        void ReadModels(TerrainData data, Stand stand)
        {
            int total = data.treeInstanceCount;
            if (total == 0) return;
            var prototypes = data.treePrototypes;
            var extents = new Vector2[prototypes.Length];
            float largest = 0;
            Texture foliage = null;
            for (int i = 0; i < prototypes.Length; i++)
            {
                var prefab = prototypes[i].prefab;
                if (!prefab) continue;
                foreach (var filter in prefab.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (!filter.sharedMesh) continue;
                    var size = Vector3.Scale(filter.sharedMesh.bounds.size, filter.transform.lossyScale);
                    float width = Mathf.Max(Mathf.Abs(size.x), Mathf.Abs(size.z));
                    float height = Mathf.Abs(size.y);
                    extents[i] = Vector2.Max(extents[i], new Vector2(width, height));
                    if (height < 4 || width * height <= largest) continue;
                    var renderer = filter.GetComponent<MeshRenderer>();
                    var mat = renderer ? renderer.sharedMaterial : null;
                    if (!mat || !mat.HasProperty("_MainTex") || !(mat.mainTexture is Texture2D)) continue;
                    largest = width * height;
                    foliage = mat.mainTexture;
                }
            }
            int stride = (total + 127) / 128;
            for (int i = 0; i < total; i += stride)
            {
                var item = data.GetTreeInstance(i);
                if (item.prototypeIndex < 0 || item.prototypeIndex >= extents.Length) continue;
                Vector2 size = extents[item.prototypeIndex];
                float height = size.y * item.heightScale;
                float width = size.x * item.widthScale;
                if (height < 4 || height > 50 || width < 1) continue;
                int count = Mathf.Min(stride, total - i);
                stand.Models += count;
                stand.TotalHeight += count * height;
                stand.Area += count * height * Mathf.Min(width,height);
            }
            if (foliage && foliage != stand.ModelTexture)
            {
                for (int i = 0; i < 4; i++)
                    rects[i] = new Vector4((i%2)*.5f,(i/2)*.5f,.5f,.5f);
                var swatches = ReadSwatches(foliage, false, true);
                Color sum = Color.clear;
                foreach (var c in swatches) sum += c;
                stand.ModelTint = sum.a > 0 ? sum / sum.a : Color.clear;
                stand.ModelTexture = foliage;
            }
        }

        void ReadStand(GameObject obj, Stand stand)
        {
            var batch = obj.GetComponentInChildren<DaggerfallBillboardBatch>();
            if (!batch || batch.transform.parent != obj.transform) return;
            var filter = batch.GetComponent<MeshFilter>();
            var mesh = filter ? filter.sharedMesh : null;
            if (!mesh || !mesh.isReadable || mesh.vertexCount < 4) return;
            mesh.GetTangents(sizes);
            if (sizes.Count != mesh.vertexCount) return;

            var renderer = batch.GetComponent<MeshRenderer>();
            var mat = renderer ? renderer.sharedMaterial : null;
            var atlas = mat ? mat.mainTexture : null;
            bool sample = atlas && stand.Atlas != atlas;
            if (sample) mesh.GetUVs(0, atlasUV);
            int found = 0;
            for (int i = 0; i + 3 < sizes.Count; i += 4)
            {
                // DFU stores full width and height in each billboard tangent.
                Vector4 s = sizes[i];
                if (s.y < 4 || s.x < 1 || s.y > 50) continue;
                stand.Trees++;
                stand.TotalHeight += s.y;
                stand.Area += Mathf.Min(s.x, s.y) * s.y;
                if (!sample || found == 4 || atlasUV.Count != sizes.Count) continue;
                Vector2 lo = Vector2.Min(atlasUV[i], atlasUV[i+3]);
                Vector2 span = Vector2.Max(atlasUV[i], atlasUV[i+3]) - lo;
                // Prefer the crown to the trunk.
                rects[found++] = new Vector4(lo.x,lo.y + span.y*.28f,span.x,span.y*.72f);
            }
            if (found == 0) return;
            for (int i = found; i < 4; i++) rects[i] = rects[0];
            var swatches = ReadSwatches(atlas, false, true);
            Color tint = Color.clear;
            for (int i = 0; i < found; i++) tint += swatches[i];
            if (tint.a > 0) stand.Tint = tint / tint.a;
            stand.Atlas = atlas;
        }

        void Adapt(StreamingWorld world, bool winter)
        {
            if (!sampleMaterial) return;
            if (winter != previousWinter) ResetSamples();
            sampledGround.Clear();
            foreach (var stand in stands.Values)
            {
                stand.Tiles = stand.Trees = stand.Models = 0;
                stand.Area = stand.TotalHeight = 0;
            }
            try
            {
                int radius = world.TerrainDistance;
                for (int dy = -radius; dy <= radius; dy++)
                for (int dx = -radius; dx <= radius; dx++)
                {
                    bool edge=Mathf.Max(Mathf.Abs(dx),Mathf.Abs(dy))==radius;
                    if(!edge && (dx!=0 || dy!=0)) continue;
                    var obj = world.GetTerrainFromPixel(world.MapPixelX + dx,world.MapPixelY + dy);
                    if (!obj) continue;
                    var tile = obj.GetComponent<DaggerfallTerrain>();
                    if (!tile) continue;
                    int climate = tile.MapData.worldClimate;
                    if (!stands.TryGetValue(climate, out var stand)) stands[climate] = stand = new Stand();
                    var terrain=obj.GetComponent<Terrain>();
                    if(edge || !liveGround.ContainsKey(GroundArchive(DaggerfallUnity.Instance.ContentReader.MapFileReader,
                        tile.MapPixelX,tile.MapPixelY,winter)))
                    {
                        try
                        {
                            var mat=terrain ? terrain.materialTemplate : null;
                            ReadPatch(mat ? mat : tile.TerrainMaterial,tile.MapPixelX,tile.MapPixelY,winter);
                        }
                        catch(Exception ex)
                        {
                            if(!groundWarning) Debug.LogWarning("[IliacHorizon] Cannot sample terrain material: "+ex.Message);
                            groundWarning=true;
                        }
                    }
                    if(adaptationFailed || !edge || stand.Tiles>=6 || !distantVegetation ||
                        tile.MapData.hasLocation || !terrain || !terrain.terrainData) continue;
                    int before = stand.Trees + stand.Models;
                    ReadStand(obj,stand);
                    ReadModels(terrain.terrainData, stand);
                    if (stand.Trees + stand.Models > before) stand.Tiles++;
                }
            }
            catch (Exception ex)
            {
                adaptationFailed = true;
                stands.Clear();
                Debug.LogWarning("[IliacHorizon] Using fallback trees: " + ex);
            }
        }

        void ResetSamples()
        {
            resetGrid=true;
            groundWarning=false;
            liveGround.Clear();
            groundRecords.Clear();
            groundSources.Clear();
            stands.Clear();
        }
    }
}

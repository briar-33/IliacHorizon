using System;
using Unity.Collections;
using System.Collections.Generic;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Utility.ModSupport;
using DaggerfallWorkshop.Game.Utility.ModSupport.ModSettings;
using DaggerfallWorkshop.Game.Weather;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;
using DaggerfallWorkshop.Game.Serialization;

namespace IliacHorizon
{
    public sealed partial class Horizon : MonoBehaviour
    {
        const int detailedRadius = 32;
        const int distantStep = 8;
        const int ridgeDepth = 116;
        const int wrothgarHalfLength = 56;
        const int dragontailHalfLength = 48;
        int? wrothgarCenter;
        int? dragontailCenter;
        const float tileSize = MapsFile.WorldMapTerrainDim * MeshReader.GlobalScale;
        readonly List<Vector3> vertices = new List<Vector3>();
        readonly List<Vector2> mapPositions = new List<Vector2>();
        readonly List<Vector3> waterColors = new List<Vector3>();
        // RGB tracks, W canopy coverage for the Lands forest biomes.
        readonly List<Vector4> trackColors = new List<Vector4>();
        readonly List<Vector4> soilColors = new List<Vector4>();
        readonly List<Vector4> rockColors = new List<Vector4>();
        readonly Dictionary<int, GroundPalette> palettes = new Dictionary<int, GroundPalette>();

        struct GroundPalette
        {
            public Color Water;
            public Color Grass;
            public Color Dirt;
            public Color Stone, Paving, Tracks;
        }

        readonly List<Color> colors = new List<Color>();
        readonly List<int> triangles = new List<int>();
        readonly List<float> columns = new List<float>();
        readonly List<float> rows = new List<float>();
        readonly Dictionary<int, float> stockHeights = new Dictionary<int, float>();

        static readonly int FogColorId = Shader.PropertyToID("_HorizonFogColor");
        static readonly int FogParametersId = Shader.PropertyToID("_HorizonFogParameters");


        const int surfaceSamplesPerTile = 32;
        static readonly int SurfaceMaskId = Shader.PropertyToID("_HorizonSurfaceMask");
        static readonly int SurfaceBoundsId = Shader.PropertyToID("_HorizonSurfaceBounds");
        static readonly int HazeId = Shader.PropertyToID("_HorizonHazeExtinction");
        static readonly int SeamBoundsId = Shader.PropertyToID("_HorizonSeamBounds");
        bool atmosphericHaze = true;
        int hazeVisibilityKm = 800;
        Texture2D canopyMask;
        Texture2D coastMask;
        Texture2D surfaceMask, edgeAlbedo;
        Color[] edgeSamples;
        Color32[] surfacePixels, baseCoverage;
        int surfaceOriginX = int.MinValue;
        int surfaceOriginY = int.MinValue;
        bool previousWinter;
        bool? previewWinter;

        DebugFlight debugFlight;
        NearSea nearSea;
        Mesh mesh;
        Material material;
        MeshRenderer terrainRenderer;
        Camera cameraInUse;
        float oldClip;
        float appliedClip;
        bool disableDistanceFog = true;
        bool suppressedFog;
        PostProcessLayer cameraEffects;
        bool suppressedDeferredFog;
        bool enhancedWater = true, distantMountains = true, distantVegetation = true;
        int lastFogState = -1;
        int lastHazeVisibilityKm;
        int previousX = -1, previousY = -1, previousRadius;
        Transform previousTile;
        bool terrainStreaming;
        bool meshDirty = true;
        CloudShadows cloudShadows;
        bool dynamicWind;
        WindZone windZone, stockWind;
        float baseWind, baseTurbulence;
        readonly WindParticles rain = new WindParticles();
        readonly WindParticles snow = new WindParticles();

        sealed class WindParticles
        {
            ParticleSystem system;
            ParticleSystem.MinMaxCurve x, y, z;
            ParticleSystemSimulationSpace space;

            public void Push(GameObject particles, Vector3 velocity)
            {
                if (!particles || !particles.activeInHierarchy) { Reset(); return; }
                if (!system)
                {
                    var candidate = particles.GetComponent<ParticleSystem>();
                    if (!candidate || candidate.velocityOverLifetime.enabled) return;
                    system = candidate;
                    var original = system.velocityOverLifetime;
                    x = original.x;
                    y = original.y;
                    z = original.z;
                    space = original.space;
                }
                var module = system.velocityOverLifetime;
                module.space = ParticleSystemSimulationSpace.World;
                module.x = velocity.x;
                module.y = 0f;
                module.z = velocity.z;
                module.enabled = true;
            }

            public void Reset()
            {
                if (!system) return;
                var module = system.velocityOverLifetime;
                module.enabled = false;
                module.space = space;
                module.x = x;
                module.y = y;
                module.z = z;
                system = null;
            }
        }
        Light waterSun;
        int lastSolarState=-1;
        float windFactor = 1f, waveOffset;
        Func<float, float, float> heightSource;
        Func<float,float,float> basinSource;

        [Invoke(StateManager.StateTypes.Start, 0)]
        public static void Init(InitParams args)
        {
            var shader = args.Mod.GetAsset<Shader>("IliacHorizon.shader");
            if (!shader)
            {
                Debug.LogError("[Iliac Bay Enhancements - Horizon] Missing terrain shader.");
                args.Mod.IsReady = true;
                return;
            }

            var host = new GameObject("Iliac Bay Enhancements - Horizon");
            DontDestroyOnLoad(host);
            var horizon = host.AddComponent<Horizon>();
            horizon.debugFlight = host.AddComponent<DebugFlight>();
            horizon.debugFlight.enabled = false;
            horizon.Initialize(shader);
            horizon.InitValleyFog(args.Mod.GetAsset<Shader>("ValleyFog.shader"));
            var sampleShader = args.Mod.GetAsset<Shader>("SamplePalette.shader");
            if (sampleShader && sampleShader.isSupported)
                horizon.sampleMaterial = new Material(sampleShader);
            horizon.cloudShadows = host.AddComponent<CloudShadows>();
            horizon.cloudShadows.Initialize(args.Mod);
            var seaShader = args.Mod.GetAsset<Shader>("NearSea.shader");
            if (seaShader)
                horizon.nearSea = new NearSea(host.transform, seaShader);
            args.Mod.MessageReceiver = horizon.ReceiveMessage;
            args.Mod.LoadSettingsCallback = horizon.ApplySettings;
            if (args.Mod.HasSettings)
            {
                EnvironmentSettings.Install(args.Mod);
                args.Mod.LoadSettings();
            }
            Debug.Log("[Iliac Bay Enhancements - Horizon] Initialized. Live settings available: " + args.Mod.HasSettings);
            args.Mod.IsReady = true;
        }

        void ApplySettings(ModSettings settings, ModSettingsChange change)
        {
            EnvironmentSettings.ApplySettings(settings);
            fogStrength=settings.GetValue<bool>("Rendering","ValleyFog")
                ? Mathf.Clamp(settings.GetValue<int>("Rendering","ValleyFogDensity"),0,200)*.01f : 0;
            cloudShadows.MoonTest = settings.GetValue<bool>("Debug", "MoonlightTest");
            cloudShadows.RotateStars = settings.GetValue<bool>("DynamicSkies", "RotatingStars");
            cloudShadows.MoonStrength = settings.GetValue<bool>("Debug", "Moonlight")
                ? Mathf.Clamp(settings.GetValue<int>("Debug", "MoonlightStrength"), 0, 200) * 0.01f : 0f;
            cloudShadows.Boost = Mathf.Clamp(settings.GetValue<int>("DynamicSkies", "CloudyCoverageBoost"), 0, 100) * 0.002f;
            cloudShadows.Scale = 100f / Mathf.Clamp(settings.GetValue<int>("DynamicSkies", "CloudySizePercent"), 100, 250);
            cloudShadows.Strength = settings.GetValue<bool>("DynamicSkies", "CloudShadows")
                ? Mathf.Clamp(settings.GetValue<int>("DynamicSkies", "CloudShadowStrength"), 0, 80) * 0.01f : 0f;
            debugFlight.enabled = settings.GetValue<bool>("Debug", "DebugFlightEnabled");
            dynamicWind = settings.GetValue<bool>("Rendering", "DynamicWind");
            atmosphericHaze = settings.GetValue<bool>("Rendering", "AtmosphericHazeEnabled");
            hazeVisibilityKm = Mathf.Clamp(settings.GetValue<int>("Rendering", "ClearAirVisibilityKm"), 10, 800);
            disableDistanceFog = settings.GetValue<bool>("Rendering", "DisableVanillaDistanceFog");
            bool oldWater = enhancedWater, oldMountains = distantMountains, oldVegetation = distantVegetation;
            enhancedWater = settings.GetValue<bool>("Water", "EnhancedWater");
            distantMountains = settings.GetValue<bool>("Rendering", "DistantMountains");
            distantVegetation = settings.GetValue<bool>("Rendering", "DistantVegetation");
            var water = new Vector4(enhancedWater ? 1f : 0f,
                settings.GetValue<bool>("Water", "AnimatedWaves") ? 1f : 0f,
                settings.GetValue<bool>("Water", "Whitecaps") ? 1f : 0f,
                settings.GetValue<bool>("Water", "ShoreFoam") ? 1f : 0f);
            material.SetVector("_IliacWater", water);
            Shader.SetGlobalVector("_IliacWater", water);
            Shader.SetGlobalFloat("_IliacHasWaterSettings",1);
            if (nearSea != null) nearSea.SetOptions(water);
            if (oldWater != enhancedWater || oldMountains != distantMountains || oldVegetation != distantVegetation)
                InvalidateMesh();
            enabled = settings.GetValue<bool>("Rendering", "DistantTerrainEnabled");
        }

        void Initialize(Shader shader)
        {
            var ground = new GameObject("Distant ground");
            ground.transform.SetParent(transform, false);
            mesh = new Mesh { name = "Iliac Bay Enhancements - Horizon terrain" };
            mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.MarkDynamic();
            material = new Material(shader);
            canopyMask = CreateCanopyMask();
            material.SetTexture("_HorizonCanopyMask", canopyMask);
            ground.AddComponent<MeshFilter>().sharedMesh = mesh;
            terrainRenderer = ground.AddComponent<MeshRenderer>();
            terrainRenderer.sharedMaterial = material;
            terrainRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            terrainRenderer.receiveShadows = false;
            terrainRenderer.enabled = false;
        }

        static Texture2D CreateCanopyMask()
        {
            const int size = 128;
            var pixels = new Color32[size * size];
            var random = new System.Random(411);
            for (int tree = 0; tree < 710; tree++)
            {
                int centerX = random.Next(size);
                int centerY = random.Next(size);
                int radius = random.Next(2, 5);
                for (int y = -radius; y <= radius + 2; y++)
                {
                    for (int x = -radius; x <= radius + 2; x++)
                    {
                        bool crown = x * x + y * y <= radius * radius;
                        int shadowX = x - 2;
                        int shadowY = y - 2;
                        bool shadow = shadowX * shadowX + shadowY * shadowY <= radius * radius;
                        if (!crown && !shadow)
                            continue;

                        int index = ((centerY + y + size) % size) * size + (centerX + x + size) % size;
                        Color32 pixel = pixels[index];
                        // Preserve the sparse mask in RG. BA carries the
                        // closed canopy with overlapping crowns and shadows.
                        if (crown)
                        {
                            pixel.b = (byte)(x+y<0 ? 255 : 170);
                            if(tree<95) pixel.r=pixel.b;
                        }
                        if (shadow)
                        {
                            pixel.a=255;
                            if(tree<95) pixel.g=255;
                        }
                        pixels[index] = pixel;
                    }
                }
            }

            var texture = new Texture2D(size, size, TextureFormat.RGBA32, true, true)
            {
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Repeat,
            };
            texture.SetPixels32(pixels);
            texture.Apply(true, true);
            return texture;
        }

        void ReceiveMessage(string message, object data, DFModMessageCallback callback)
        {
            if (message == "SetSeasonPreview" && data is int mode)
            {
                previewWinter = mode == 0 ? (bool?)null : mode == 4;
                return;
            }
            if(message=="SetOutcrops")
            {
                outcrops=data as Dictionary<int,List<Vector4>>;
                InvalidateMesh();
                return;
            }
            if(message=="SetGroundArchive")
            {
                biomeArchive=data as Func<int,int>;
                resetGrid=true;
                InvalidateMesh();
                return;
            }
            if (message == "SetBasinSource")
            {
                resetGrid=true; basinSource=data as Func<float,float,float>;
                InvalidateMesh();
                return;
            }
            if (message == "SetRiverProfile")
            {
                riverProfile = data as Action<int,int,int,List<Vector4>>;
                roadsCurrent = false;
                InvalidateMesh();
                return;
            }
            if (message == "SetRoadSource" || message == "SetRiverSource")
            {
                if (message == "SetRiverSource") riverSource = data as Action<int, int, int, List<Vector4>>;
                else roadSource = data as Action<int, int, int, List<Vector4>>;
                roadsCurrent = false;
                InvalidateMesh();
                return;
            }
            if (message != "SetHeightSource")
                return;

            var source = data as Func<float, float, float>;
            bool accepted = data == null || source != null;
            if (accepted)
            {
                resetGrid=true; heightSource = source;
                InvalidateMesh();
            }
            if (callback != null)
                callback(message, accepted);
        }

        void OnEnable()
        {
            StreamingWorld.OnUpdateTerrainsStart += BeginTerrainStreaming;
            StreamingWorld.OnUpdateTerrainsEnd += EndTerrainStreaming;
            Camera.onPreCull += BeforeCameraRender;
            Camera.onPostRender += AfterCameraRender;
            SaveLoadManager.OnLoad += OnLoad;
            InvalidateMesh();
        }

        void OnLoad(SaveData_v1 save)
        {
            RestoreView();
            nearSea?.Invalidate();
            haveMist=false;
            palettes.Clear();
            ResetSamples();
            adaptationFailed = false;
            roadsCurrent = false;
            probeSampler = null;
            terrainStreaming = false;
            previousTile = null;
            InvalidateMesh();
        }

        void InvalidateMesh()
        {
            meshDirty = true;
        }

        void BeginTerrainStreaming()
        {
            terrainStreaming = true;
        }

        void EndTerrainStreaming()
        {
            terrainStreaming = false;
            InvalidateMesh();
        }

        void LateUpdate()
        {
            RestoreFogVisibility();
            var game = GameManager.HasInstance ? GameManager.Instance : null;
            var world = game == null ? null : game.StreamingWorld;
            var camera = Camera.main;
            var tile = world && world.IsReady && !game.IsPlayerInside ? world.PlayerTerrainTransform : null;
            if (!tile || !camera)
            {
                terrainRenderer.enabled = false;
                if (nearSea != null)
                    nearSea.SetVisible(false, Vector3.zero);
                previousTile = null;
                RestoreView();
                return;
            }

            if (!terrainStreaming)
                UpdateProbes(world);
            bool winter = EnvironmentSettings.PreviewWinter ?? previewWinter ?? (DaggerfallUnity.Instance.WorldTime.Now.SeasonValue == DaggerfallWorkshop.Utility.DaggerfallDateTime.Seasons.Winter);
            if (!terrainStreaming && (meshDirty || previousTile != tile || previousX != world.MapPixelX ||
                previousY != world.MapPixelY || previousRadius != world.TerrainDistance || previousWinter != winter))
            {
                Rebuild(world, winter);
                meshDirty = false;
                previousWinter = winter;
                previousTile = tile;
                previousX = world.MapPixelX;
                previousY = world.MapPixelY;
                previousRadius = world.TerrainDistance;
            }

            // Follow the same floating origin as the streamed tile.
            if (!previousTile)
            {
                DetachValleyFog();
                terrainRenderer.enabled = false;
                if (nearSea != null)
                    nearSea.SetVisible(false, Vector3.zero);
                return;
            }

            var origin = tile.position + new Vector3(
                (previousX - world.MapPixelX) * tileSize, 0,
                (world.MapPixelY - previousY) * tileSize);
            terrainRenderer.transform.position = origin;
            terrainRenderer.enabled = true;
            if (nearSea != null)
                nearSea.SetVisible(enhancedWater && !terrainStreaming, origin);
            ApplyView(camera);
            // DFU's deferred fog is queued by PostProcessLayer.OnPreCull.
            // A global Camera.onPreCull callback can run after that command is queued.
            if (disableDistanceFog && cameraEffects && cameraEffects.isActiveAndEnabled &&
                cameraEffects.fog != null && cameraEffects.fog.enabled && IsDistanceFog(game))
            {
                cameraEffects.fog.enabled = false;
                suppressedDeferredFog = true;
            }
            var weather=game.WeatherManager;
            bool directSun=weather && weather.PlayerWeather &&
                weather.PlayerWeather.WeatherType==WeatherType.Sunny &&
                !DaggerfallUnity.Instance.WorldTime.Now.IsNight;
            // The forward pass can select another light. Bind the actual
            // daylight source for all three water materials, even in deferred.
            if(!waterSun && game.SunlightManager) waterSun=game.SunlightManager.GetComponent<Light>();
            Light source=waterSun && waterSun.isActiveAndEnabled ? waterSun : RenderSettings.sun;
            Vector4 ray=Vector4.zero;
            if(directSun && source && source.isActiveAndEnabled && source.type==LightType.Directional)
            {
                Vector3 dir=-source.transform.forward;
                ray=new Vector4(dir.x,dir.y,dir.z,Mathf.Clamp(source.intensity,0,1.5f));
                Shader.SetGlobalVector("_IliacSunTint",source.color);
            }
            int solarState=!directSun ? 0 : ray.w>0 && ray.y>0 ? 1 : 2;
            if(lastSolarState!=solarState)
            {
                lastSolarState=solarState;
                Debug.Log($"[IliacHorizon] Water sun clear={directSun} light={source} direction/strength={ray}");
            }
            Shader.SetGlobalVector("_IliacSunRay",ray);
            Shader.SetGlobalFloat("_IliacDirectSun",directSun ? 1f : 0f);
            UpdateWind(game.WeatherManager);
            cloudShadows.UpdateMoon(game.WeatherManager, camera.transform.position);
            UpdateValleyFog(game,world,camera);
        }

        void UpdateWind(WeatherManager weather)
        {
            if (!dynamicWind || !weather || !weather.PlayerWeather)
            {
                RestoreWind();
                return;
            }
            // The stock zone shares its transform with WeatherManager.
            // Rotate our own component instead of rotating the game object.
            if (!windZone)
            {
                var obj = new GameObject("Iliac outdoor wind");
                obj.transform.SetParent(transform, false);
                windZone = obj.AddComponent<WindZone>();
                windZone.mode = WindZoneMode.Directional;
                obj.SetActive(false);
            }
            if (!windZone.gameObject.activeSelf)
            {
                stockWind = weather.GetComponent<WindZone>();
                baseWind = stockWind ? stockWind.windMain : 0.2f;
                baseTurbulence = stockWind ? stockWind.windTurbulence : 0.1f;
                if (stockWind)
                {
                    stockWind.windMain = 0f;
                    stockWind.windTurbulence = 0f;
                }
                windZone.windPulseMagnitude = 0.15f;
                windZone.windPulseFrequency = 0.25f;
                windZone.gameObject.SetActive(true);
            }
            float target;
            switch (weather.PlayerWeather.WeatherType)
            {
                case WeatherType.Fog: target = 0.32f; break;
                case WeatherType.Cloudy: target = 1f; break;
                case WeatherType.Overcast: target = 1.25f; break;
                case WeatherType.Rain: target = 1.55f; break;
                case WeatherType.Thunder: target = 2.45f; break;
                case WeatherType.Snow: target = 1.35f; break;
                default: target = 0.72f; break;
            }
            float gust = Mathf.PerlinNoise(Time.time * 0.14f, 4.7f);
            target *= 0.65f + gust * 0.7f;
            windFactor = Mathf.Lerp(windFactor, target, 1f - Mathf.Exp(-Time.deltaTime * 0.55f));
            cloudShadows.UpdateBreeze(windFactor);
            Vector3 direction = cloudShadows.WindDirection;
            windZone.transform.rotation = Quaternion.LookRotation(direction);
            windZone.windMain = baseWind * windFactor;
            windZone.windTurbulence = baseTurbulence * windFactor;
            rain.Push(weather.PlayerWeather.RainParticles, direction * (windFactor * 2.4f));
            snow.Push(weather.PlayerWeather.SnowParticles, direction * (windFactor * 0.85f));
            // Integrate speed so changing weather never resets the wave phase.
            waveOffset += (windFactor - 1f) * 0.42f * Time.deltaTime;
            Shader.SetGlobalVector("_IliacWind", new Vector4(waveOffset, windFactor - 1f, 0, 0));
        }

        void RestoreWind()
        {
            if (cloudShadows) cloudShadows.StopBreeze();
            rain.Reset();
            snow.Reset();
            if (windZone && windZone.gameObject.activeSelf) windZone.gameObject.SetActive(false);
            if (stockWind)
            {
                if (stockWind.windMain == 0f) stockWind.windMain = baseWind;
                if (stockWind.windTurbulence == 0f) stockWind.windTurbulence = baseTurbulence;
            }
            stockWind = null;
            if (windFactor != 1f || waveOffset != 0f)
            {
                windFactor = 1f;
                waveOffset = 0f;
                Shader.SetGlobalVector("_IliacWind", Vector4.zero);
            }
        }

        // Fixed-size cache. An index collision costs a miss, never a stale sample.
        struct GridSample
        {
            public int Key,Climate;
            public float Elevation;
            public bool Desert;
            public GroundPalette Palette;
        }
        GridSample[] gridSamples;
        bool resetGrid=true;
        int rebuildCount;

        ITerrainNature forestProvider;
        float denseForest;
        void SyncForestDensity()
        {
            var provider=DaggerfallUnity.Instance.TerrainNature;
            if(ReferenceEquals(provider,forestProvider)) return;
            forestProvider=provider;
            denseForest=0;
            if(provider?.GetType().FullName=="IliacLandsAndRoads.LandsTerrain+WildernessNature")
            {
                if(provider.GetType().GetProperty("ForestPercent")?.GetValue(provider) is int percentWO)
                    denseForest=.35f*Mathf.InverseLerp(100,400,percentWO);
                return;
            }
            if(provider==null || provider.GetType().FullName!="IliacLandsAndRoads.LandsTerrain+DenseForestNature") return;
            var lands=ModManager.Instance.GetModFromGUID("c170f061-282e-4e88-a9d5-d6be8bb960ca");
            if(lands==null || !lands.HasSettings) return;
            int percent=lands.GetSettings().GetValue<int>("Vegetation","ForestDensityPercent");
            denseForest=Mathf.InverseLerp(100,400,percent);
        }

        void Rebuild(StreamingWorld world, bool winter)
        {
            int near = world.TerrainDistance;
            int minX = world.MapPixelX - near, maxX = world.MapPixelX + near + 1;
            int minY = world.MapPixelY - near - 1, maxY = world.MapPixelY + near;
            material.SetVector(SeamBoundsId, new Vector4(minX, minY, maxX, maxY));
            int reused=0;
            var timer=System.Diagnostics.Stopwatch.StartNew();
            int detail = Mathf.Max(detailedRadius, near + 1);
            BuildAxis(columns, MapsFile.MinMapPixelX, MapsFile.MaxMapPixelX,
                world.MapPixelX - detail, world.MapPixelX + detail);
            BuildAxis(rows, MapsFile.MinMapPixelY - 1, MapsFile.MaxMapPixelY - 1,
                world.MapPixelY - detail, world.MapPixelY + detail);

            int width = columns.Count;
            vertices.Clear();
            treeData.Clear();
            fogDirty=true;
            if(biomeArchive!=null)
            {
                biomeArchives.Clear();
                string region=GameManager.Instance.PlayerGPS.CurrentRegionName;
                if(region!=biomeRegion) resetGrid=true;
                biomeRegion=region;
            }
            SyncForestDensity();
            Adapt(world, winter);
            if(resetGrid || samples.Count!=0) reuseMistTerrain=false;
            if(gridSamples==null) gridSamples=new GridSample[1<<18];
            else if(resetGrid || winter!=previousWinter || samples.Count!=0)
                Array.Clear(gridSamples,0,gridSamples.Length);
            resetGrid=false;
            long adaptMs=timer.ElapsedMilliseconds;
            colors.Clear();
            waterColors.Clear();
            soilColors.Clear();
            trackColors.Clear();
            rockColors.Clear();
            mapPositions.Clear();
            triangles.Clear();
            var sampler = DaggerfallUnity.Instance.TerrainSampler;
            float ocean = sampler.OceanElevation;
            material.SetFloat("_HorizonSeaLevel", ocean * world.TerrainScale);
            UpdateCoastMask(ocean);
            var dfu = DaggerfallUnity.Instance;
            var maps = dfu.ContentReader.MapFileReader;
            var textureReader = new DaggerfallWorkshop.Utility.TextureReader(dfu.Arena2Path);
            UpdateSurfaceMask(world,winter);
            if (roadSource != null)
                material.SetVector("_HorizonPaving", GetGroundPalette(textureReader, GroundArchive(maps, world.MapPixelX, world.MapPixelY, winter)).Paving);
            riverScale = world.TerrainScale;
            long surfaceMs=timer.ElapsedMilliseconds;
            UpdateRoadMask(world);
            long roadsMs=timer.ElapsedMilliseconds;
            if (riverProfile != null || riverSource != null)
            {
                var block = new MaterialPropertyBlock();
                for (int y=minY+1;y<=maxY;y++)
                for (int x=minX;x<maxX;x++)
                {
                    var obj = world.GetTerrainFromPixel(x,y);
                    var river = obj ? obj.transform.Find("River") : null;
                    var renderer = river ? river.GetComponent<MeshRenderer>() : null;
                    if (!renderer) continue;
                    block.SetVector("_RiverTint",GetGroundPalette(textureReader,GroundArchive(maps,x,y,winter)).Water);
                    renderer.SetPropertyBlock(block);
                }
            }
            long tintMs=timer.ElapsedMilliseconds;
            float terrainScale=world.TerrainScale;
            float beach=sampler.BeachElevation;
            int playerX=world.MapPixelX,playerY=world.MapPixelY;
            foreach (float y in rows)
            {
                foreach (float x in columns)
                {
                    bool mixedClimate=x!=Mathf.Floor(x) || y!=Mathf.Floor(y) ||
                        (Mathf.Abs(x-playerX)<=detail && Mathf.Abs(y-playerY)<=detail);
                    // Axis positions are exact quarter tiles. Keep the two
                    // climate treatments distinct at the moving detail edge.
                    int key=1+((int)(x*4)+((int)(y*4)+4)*4096)*2+(mixedClimate ? 1 : 0);
                    // Mix both axes before indexing. A single slot caused systematic
                    // evictions between rows of the quarter-tile lattice.
                    uint hash=unchecked((uint)key*2654435761u);
                    hash=unchecked((hash^(hash>>16))*2246822519u);
                    int slot=(int)(hash>>14);
                    int limit=(slot+6)&(gridSamples.Length-1);
                    for(int probe=slot;probe!=limit;probe=(probe+1)&(gridSamples.Length-1))
                    {
                        int prior=gridSamples[probe].Key;
                        if(prior==0 || prior==key){slot=probe;break;}
                    }
                    ref GridSample sample=ref gridSamples[slot];
                    int climate;
                    bool desert;
                    GroundPalette palette;
                    float elevation;
                    if(sample.Key==key)
                    {
                        climate=sample.Climate;
                        desert=sample.Desert;
                        palette=sample.Palette;
                        elevation=sample.Elevation;
                        reused++;
                    }
                    else
                    {
                        elevation=SmoothHeight(x,y,ocean);
                        climate = maps.GetClimateIndex(
                            Mathf.Clamp(Mathf.CeilToInt(x) - 1, MapsFile.MinMapPixelX, MapsFile.MaxMapPixelX - 1),
                            Mathf.Clamp(Mathf.CeilToInt(y), MapsFile.MinMapPixelY, MapsFile.MaxMapPixelY - 1));
                        var climateSettings = MapsFile.GetWorldClimateSettings(climate);
                        desert = climateSettings.ClimateType == DaggerfallConnect.DFLocation.ClimateBaseType.Desert;
                        palette = GetGroundPalette(textureReader, biomeArchive!=null ? BiomeArchive(climate) : climateSettings.GroundArchive + (winter && !desert ? 1 : 0));
                        // Match the near-field climate transition at fractional grid vertices.
                        if (mixedClimate)
                        {
                            float u = x + .14f * (Mathf.PerlinNoise(x*4f,y*4f)-.5f);
                            float v = y - .14f * (Mathf.PerlinNoise(y*4f+17f,x*4f)-.5f);
                            int bx = Mathf.RoundToInt(u), by = Mathf.RoundToInt(v);
                            float wx = Mathf.SmoothStep(0,1,.5f+(u-bx)*1.7f);
                            float wy = Mathf.SmoothStep(0,1,.5f+(v-by)*1.7f);
                            GroundPalette mixed = default;
                            for (int k = 0; k < 4; k++)
                            {
                                float w = ((k&1)==0 ? 1-wx : wx) * (k<2 ? 1-wy : wy);
                                if (w <= 0) continue;
                                int px = Mathf.Clamp(bx-1+(k&1),MapsFile.MinMapPixelX,MapsFile.MaxMapPixelX-1);
                                int py = Mathf.Clamp(by+(k>>1),MapsFile.MinMapPixelY,MapsFile.MaxMapPixelY-1);
                                var part = GetGroundPalette(textureReader,GroundArchive(maps,px,py,winter));
                                mixed.Water += part.Water*w;
                                mixed.Grass += part.Grass*w;
                                mixed.Dirt += part.Dirt*w;
                                mixed.Tracks += part.Tracks*w;
                                mixed.Stone += part.Stone*w;
                            }
                            palette = mixed;
                        }
                        sample=new GridSample {Key=key,Climate=climate,Desert=desert,Palette=palette,Elevation=elevation};
                    }
                    float height = elevation * terrainScale;
                    bool edge = ((x == minX || x == maxX) && y >= minY && y <= maxY) ||
                        ((y == minY || y == maxY) && x >= minX && x <= maxX);
                    if (edge)
                    {
                        int tx = Mathf.Clamp(Mathf.FloorToInt(x), minX, maxX-1);
                        int ty = Mathf.Clamp(Mathf.CeilToInt(y), minY+1, maxY);
                        var obj = world.GetTerrainFromPixel(tx, ty);
                        var terrain = obj ? obj.GetComponent<Terrain>() : null;
                        if (terrain && terrain.terrainData)
                            height = terrain.terrainData.GetInterpolatedHeight(x-tx, ty-y)
                                + obj.transform.position.y - world.PlayerTerrainTransform.position.y;
                    }

                    vertices.Add(new Vector3((x - playerX) * tileSize, height, (playerY - y) * tileSize));
                    mapPositions.Add(new Vector2(x, y));
                    float dryShore = Mathf.SmoothStep(0f, 1f,
                        Mathf.InverseLerp(ocean, beach + 5f, elevation));
                    bool forest = climate == (int)MapsFile.Climates.Woodlands ||
                        climate == (int)MapsFile.Climates.MountainWoods ||
                        climate == (int)MapsFile.Climates.HauntedWoodlands ||
                        climate == (int)MapsFile.Climates.Rainforest;
                    float vegetation = forest ? Mathf.Clamp(elevation / 1024f + 0.28f, 0.55f, 1f) :
                        Mathf.Clamp(elevation / 1024f, 0.25f, 0.65f) * (desert ? 0.25f : 1f);
                    Vector4 tree = Vector4.zero;
                    if (distantVegetation && stands.TryGetValue(climate, out var stand) && stand.Tiles > 0)
                    {
                        // Crown area is more robust than raw counts for large replacement sprites.
                        float cover = stand.Area / (stand.Tiles * tileSize * tileSize);
                        int trees = stand.Trees + stand.Models;
                        float measured = Mathf.Clamp01(cover * 4f + trees / (stand.Tiles * 1800f));
                        float confidence = Mathf.Min(.92f, stand.Tiles * .32f);
                        vegetation = Mathf.Lerp(vegetation, measured, confidence);
                        Color tint = stand.Models > stand.Trees && stand.ModelTint.a > 0 ? stand.ModelTint : stand.Tint;
                        if (trees > 0 && tint.a > 0)
                        {
                            tree = new Vector4(tint.r, tint.g, tint.b, Mathf.Clamp(stand.TotalHeight / trees, 5f, 24f));
                        }
                    }
                    float dense=distantVegetation && forest ? denseForest : 0;
                    vegetation=Mathf.Lerp(vegetation,1,dense);
                    treeData.Add(tree);
                    float water = elevation <= ocean + 0.1f ? 1f : 0f;
                    var vertexColor = palette.Grass;
                    waterColors.Add(new Vector3(palette.Water.r, palette.Water.g, palette.Water.b));
                    vertexColor.a = water;
                    colors.Add(vertexColor);
                    trackColors.Add(new Vector4(palette.Tracks.r,palette.Tracks.g,palette.Tracks.b,dense*dryShore*(1-water)));
                    soilColors.Add(new Vector4(palette.Dirt.r, palette.Dirt.g, palette.Dirt.b, dryShore));
                    rockColors.Add(new Vector4(palette.Stone.r, palette.Stone.g, palette.Stone.b, distantVegetation ? vegetation * (1f - water) : 0f));
                }
            }

            long terrainMs=timer.ElapsedMilliseconds;
            if (enhancedWater && nearSea != null)
                nearSea.Rebuild(world,columns,rows,waterColors);
            long seaMs=timer.ElapsedMilliseconds;
            for (int row = 0; row < rows.Count - 1; row++)
            {
                for (int col = 0; col < width - 1; col++)
                {
                    if (columns[col] >= minX && columns[col + 1] <= maxX &&
                        rows[row] >= minY && rows[row + 1] <= maxY)
                    {
                        AddSeamStrip(world, row, col, width, minX, maxX, minY, maxY);
                        continue;
                    }
                    int i = row * width + col;
                    if (RiverPatch(i,width,world,minX,maxX,minY,maxY))
                    {
                        if (distantVegetation) AddTreeStand(i,width,minX,maxX,minY,maxY,ocean*world.TerrainScale);
                        continue;
                    }
                    triangles.Add(i);
                    triangles.Add(i + 1);
                    triangles.Add(i + width);
                    triangles.Add(i + 1);
                    triangles.Add(i + width + 1);
                    triangles.Add(i + width);
                    if (distantVegetation && columns[col + 1] <= columns[col] + 1 && rows[row + 1] <= rows[row] + 1)
                        AddTreeStand(i, width, minX, maxX, minY, maxY, ocean * world.TerrainScale);
                }
            }

            long gridMs=timer.ElapsedMilliseconds;
            if (distantMountains) AddOutcrops(world,near,ocean*world.TerrainScale);
            if (distantMountains) AppendEasternRanges(world, maps, ocean);
            mesh.Clear();
            mesh.SetVertices(vertices);
            mesh.SetColors(colors);
            mesh.SetTangents(treeData);
            mesh.SetUVs(0, mapPositions);
            mesh.SetUVs(1, soilColors);
            mesh.SetUVs(2, rockColors);
            mesh.SetUVs(3, waterColors);
            mesh.SetUVs(4, trackColors);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            long ms=timer.ElapsedMilliseconds;
            if(++rebuildCount<=3 || rebuildCount%20==0 || ms>=100)
                Debug.Log($"[IliacHorizon] Stream {ms}ms adapt={adaptMs} surface={surfaceMs-adaptMs} roads={roadsMs-surfaceMs} water={tintMs-roadsMs+seaMs-terrainMs} grid={terrainMs-tintMs+gridMs-seaMs} upload={ms-gridMs} reused={reused}/{width*rows.Count}");
        }

        Dictionary<int,List<Vector4>> outcrops;
        // Anchor silhouettes to the same distant grid. The location origin owns
        // the object even if the mountain spans more than one terrain.
        void AddOutcrops(StreamingWorld world,int near,float sea)
        {
            if(outcrops==null) return;
            int cx=world.MapPixelX,cy=world.MapPixelY;
            int range=Math.Min(100,near+72);
            for(int y=Math.Max(0,cy-range);y<=Math.Min(499,cy+range);y++)
            for(int x=Math.Max(0,cx-range);x<=Math.Min(999,cx+range);x++)
            {
                int distance=Math.Max(Math.Abs(x-cx),Math.Abs(y-cy));
                if(distance<=near || !outcrops.TryGetValue(y*1024+x,out var group)) continue;
                foreach(var p in group)
                {
                    bool rock=p.w==0;
                    if(rock && distance>near+6) continue;
                    float radius=tileSize*p.z;
                    float fade=1-Mathf.SmoothStep(0,1,Mathf.InverseLerp(range-16,range,distance));
                    if(radius*fade<distance*1.1f) continue;
                    int col=columns.BinarySearch(p.x),row=rows.BinarySearch(p.y);
                    if(col<0) col=~col-1;
                    if(row<0) row=~row-1;
                    if(col<0 || row<0 || col+1>=columns.Count || row+1>=rows.Count) continue;
                    int a=row*columns.Count+col,b=a+columns.Count;
                    float u=Mathf.InverseLerp(columns[col],columns[col+1],p.x);
                    float v=Mathf.InverseLerp(rows[row],rows[row+1],p.y);
                    float ground=Mathf.Lerp(Mathf.Lerp(vertices[a].y,vertices[a+1].y,u),
                        Mathf.Lerp(vertices[b].y,vertices[b+1].y,u),v);
                    if(ground<=sea) continue;
                    float seed=p.x*23.4f+p.y*7.9f;
                    float height=(rock ? radius*.68f : p.w*tileSize)*fade;
                    // Keep tiny silhouettes cheap. Add shoulders and broken crests on larger projections.
                    float apparent=radius/Mathf.Max(1,distance*tileSize);
                    int sides=rock ? 5 : apparent>.06f ? 10 : apparent>.032f ? 8 : apparent>.015f ? 6 : 5;
                    if(!rock && distance<=near+14) sides=Mathf.Max(sides,10);
                    int rings=apparent>.09f ? 4 : apparent>.042f ? 3 : 2;
                    if(rings==4) sides=14;
                    int start=vertices.Count;
                    Vector4 stone=rockColors[a];
                    void Point(float dx,float dz,float h,float tint)
                    {
                        vertices.Add(new Vector3((p.x-cx)*tileSize+dx,ground+h,(cy-p.y)*tileSize+dz));
                        mapPositions.Add(new Vector2(p.x+dx/tileSize,p.y-dz/tileSize));
                        colors.Add(new Color(stone.x*tint,stone.y*tint,stone.z*tint,0));
                        treeData.Add(Vector4.zero); trackColors.Add(Vector4.zero);
                        // Local coordinates keep the stone grain stationary across origin and LOD changes.
                        rockColors.Add(new Vector4(dx/radius,h/radius,dz/radius,seed%97));
                        soilColors.Add(new Vector4(0,0,0,2));
                        waterColors.Add(Vector3.zero);
                    }
                    float cosine=Mathf.Cos(seed),sine=Mathf.Sin(seed);
                    float stepCos=Mathf.Cos(2*Mathf.PI/sides),stepSin=Mathf.Sin(2*Mathf.PI/sides);
                    float ox=radius*.13f*cosine,oz=radius*.13f*sine;
                    Point(ox,oz,height,1.08f);
                    for(int i=0;i<sides;i++)
                    {
                        float dx=radius*cosine,dz=radius*sine;
                        float ridge=Mathf.Sin(seed*3+i*8.34f);
                        float spur=sine*(3-4*sine*sine)*.12f;
                        float nextCos=cosine*stepCos-sine*stepSin;
                        sine=sine*stepCos+cosine*stepSin;
                        cosine=nextCos;
                        float edge=.47f+.12f*ridge+spur;
                        if(rings==4)
                        {
                            float cap=.16f+.065f*ridge;
                            Point(ox+dx*cap,oz+dz*cap,height*(.87f+spur+.08f*ridge),1.04f+.09f*ridge);
                        }
                        Point(dx*edge+ox*.4f,dz*edge+oz*.4f,height*(.58f+.16f*ridge-spur),.92f+.13f*ridge);
                        if(rings>=3)
                        {
                            float baseEdge=.74f+spur+.08f*ridge;
                            Point(dx*baseEdge,dz*baseEdge,height*(.24f+.1f*ridge+spur),.82f+.1f*ridge);
                        }
                        Point(dx*(1+spur),dz*(1+spur),-radius*.44f,.67f);
                        int left=start+1+i*rings,right=start+1+((i+1)%sides)*rings;
                        triangles.Add(start); triangles.Add(right); triangles.Add(left);
                        for(int j=1;j<rings;j++,left++,right++)
                        {
                            triangles.Add(left); triangles.Add(right); triangles.Add(left+1);
                            triangles.Add(left+1); triangles.Add(right); triangles.Add(right+1);
                        }
                    }
                }
            }
        }

        // One camera-facing triangle per crown in the first few distant map pixels.
        // Sample the same diagonal as the ground, including the native seam heights.
        void AddTreeStand(int i, int width, int minX, int maxX, int minY, int maxY, float sea)
        {
            Vector2 origin = mapPositions[i];
            float spanX = mapPositions[i+1].x - origin.x, spanY = mapPositions[i+width].y - origin.y;
            float dx = Mathf.Max(minX - origin.x - spanX, origin.x - maxX);
            float dy = Mathf.Max(minY - origin.y - spanY, origin.y - maxY);
            if (Mathf.Max(dx, dy) >= 4)
                return;
            var random = new System.Random(((int)(origin.x*4) * 73856093) ^ ((int)(origin.y*4) * 19349663));
            int attempts = treeData[i].w > 0f ? 520 + (int)(rockColors[i].w * 460f) : 520;
            // Spend most of the extra triangles in the first ring. The
            // ground mask continues past the individual silhouettes.
            float dense=(trackColors[i].w+trackColors[i+1].w+trackColors[i+width].w+trackColors[i+width+1].w)*.25f;
            float band=1-Mathf.SmoothStep(0,1,Mathf.Max(dx,dy)/1.75f);
            attempts = Mathf.RoundToInt((attempts+dense*band*1850f)*spanX*spanY);
            for (int n = 0; n < attempts; n++)
            {
                float u = (float)random.NextDouble(), v = (float)random.NextDouble();
                float chance = (float)random.NextDouble(), size = (float)random.NextDouble();
                Vector2 p = origin + new Vector2(u * spanX, v * spanY);
                float edge = Mathf.Max(Mathf.Max(minX - p.x, p.x - maxX), Mathf.Max(minY - p.y, p.y - maxY));
                float fade = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.7f, 4f, edge));
                int a = i + 1, b = i + width, c = i;
                if (u + v > 1f)
                {
                    c += width + 1;
                    float oldU = u;
                    u = 1f - v;
                    v = 1f - oldU;
                }
                float w = 1f - u - v;
                float density = rockColors[a].w * u + rockColors[b].w * v + rockColors[c].w * w;
                float grove=Mathf.PerlinNoise(p.x * 4f, p.y * 4f);
                if (chance > density * fade * Mathf.Lerp(.18f+1.22f*grove,.72f+.42f*grove,dense))
                    continue;
                if(dense>0 && roadSize>0 && OnRoad(p)) continue;
                Vector3 root = vertices[a] * u + vertices[b] * v + vertices[c] * w;
                if (riverGrid.TryGetValue(Vector2Int.RoundToInt(p*RiverGrid),out var channel))
                {
                    if (channel.x<1) continue;
                    root.y = Mathf.Lerp(root.y,channel.y*riverScale+.18f,channel.z);
                }
                if (root.y < sea + 2f)
                    continue;
                float height = 8f + size * 10f;
                Color tint = colors[c] * (0.23f + size * 0.21f);
                Vector4 tree = treeData[a] * u + treeData[b] * v + treeData[c] * w;
                if (tree.w > 0.01f)
                {
                    float blend = Mathf.Clamp01(tree.w / 5f);
                    height = Mathf.Lerp(height, tree.w * (0.72f + size * .56f), blend);
                    tint = Color.Lerp(tint, new Color(tree.x, tree.y, tree.z) * (.65f + size * .4f), blend);
                }
                // Small understory sprites skew the measured mean downward.
                // Keep the distant silhouette representative of canopy trees.
                height = Mathf.Clamp(height * 1.28f, 10f + 5f * size, 36f);
                tint.a = 0;
                for (int k = -1; k <= 1; k++)
                {
                    // Leave room inside the triangle for a rounded crown.
                    float offset = k * height * Mathf.Lerp(.51f,.82f,dense);
                    float tip=1+.38f*dense;
                    triangles.Add(vertices.Count);
                    vertices.Add(root + new Vector3(offset, k == 0 ? height*tip : -height * 0.14f, 0));
                    mapPositions.Add(p);
                    colors.Add(tint);
                    treeData.Add(Vector4.zero);
                    trackColors.Add(Vector4.zero);
                    soilColors.Add(new Vector4(offset, k, k == 0 ? 1f+.333333f*dense : 0f, -1f-dense));
                    rockColors.Add(Vector4.zero);
                    waterColors.Add(Vector3.zero);
                }
            }
        }

        void UpdateCoastMask(float ocean)
        {
            if (coastMask)
            {
                material.SetFloat("_HorizonCoastEnabled", heightSource == null && samples.Count == 0 ? 1f : 0f);
                return;
            }

            // The one-sample-per-tile coastline is independent of the coarse geometry triangles.
            int width = MapsFile.MaxMapPixelX + 1;
            int height = MapsFile.MaxMapPixelY + 1;
            var pixels = new Color32[width * height];
            var woods = DaggerfallUnity.Instance.ContentReader.WoodsFileReader;
            var sampler=DaggerfallUnity.Instance.TerrainSampler;
            float unit=sampler.GetType().FullName=="Monobelisk.InterestingTerrainSampler" ? sampler.MeanTerrainHeightScale : 8f;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float elevation = woods.GetHeightMapValue(x - 1, y - 1) * unit;
                    byte land = (byte)Mathf.RoundToInt(Mathf.InverseLerp(ocean - 8f, ocean + 12f, elevation) * 255f);
                    pixels[y * width + x] = new Color32(land, 0, 0, 255);
                }
            }

            coastMask = new Texture2D(width, height, TextureFormat.RGBA32, false, true)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
            };
            coastMask.SetPixels32(pixels);
            coastMask.Apply(false, true);
            material.SetTexture("_HorizonCoastMask", coastMask);
            material.SetFloat("_HorizonCoastEnabled", heightSource == null && samples.Count == 0 ? 1f : 0f);
        }

        Action<int, int, int, List<Vector4>> roadSource, riverSource;
        readonly List<Vector4> segments = new List<Vector4>();
        Texture2D roadMask;
        byte[] roadPixels;
        Vector2 roadOrigin;
        int roadSize;
        const int RoadResolution=48;

        bool OnRoad(Vector2 point)
        {
            int x=Mathf.FloorToInt((point.x-roadOrigin.x)*RoadResolution);
            int y=Mathf.FloorToInt((point.y-roadOrigin.y)*RoadResolution);
            if(x<0 || y<0 || x>=roadSize || y>=roadSize) return false;
            int id=4*(y*roadSize+x);
            return roadPixels[id]>48 || roadPixels[id+1]>48;
        }
        bool roadsCurrent;
        int roadCenterX,roadCenterY,roadRadius;

        Action<int,int,int,List<Vector4>> riverProfile;
        float riverScale;
        const int RiverGrid = 32;
        // The channel is narrower than one normal Horizon triangle. Only refine
        // cells touched by its valley. Outside the valley the original edges stay linear.
        readonly HashSet<Vector2Int> riverCells = new HashSet<Vector2Int>();
        readonly Dictionary<Vector2Int,Vector3> riverGrid = new Dictionary<Vector2Int,Vector3>();

        void IndexRivers(int first)
        {
            riverGrid.Clear();
            for (int i=first;i+1<segments.Count;i+=2)
            {
                Vector4 a = segments[i], b = segments[i+1];
                Vector2 start = (Vector2)a*RiverGrid, end = (Vector2)b*RiverGrid;
                Vector2 d = end-start;
                float inv = 1f/Mathf.Max(.000001f,d.sqrMagnitude);
                float apron = riverProfile == null ? 1f : Mathf.Clamp(3.5f + a.z*RiverGrid + Mathf.Abs(a.w-b.w)*.96f,4f,14f);
                float pad = Mathf.Max(a.z,b.z)*RiverGrid+apron;
                int left = Mathf.FloorToInt(Mathf.Min(start.x,end.x)-pad);
                int right = Mathf.CeilToInt(Mathf.Max(start.x,end.x)+pad);
                int bottom = Mathf.FloorToInt(Mathf.Min(start.y,end.y)-pad);
                int top = Mathf.CeilToInt(Mathf.Max(start.y,end.y)+pad);
                for (int y=bottom;y<=top;y++)
                for (int x=left;x<=right;x++)
                {
                    Vector2 delta = new Vector2(x,y)-start;
                    float t = Mathf.Clamp01(Vector2.Dot(delta,d)*inv);
                    float edge = (delta-d*t).magnitude-Mathf.Lerp(a.z,b.z,t)*RiverGrid;
                    if (edge>=apron) continue;
                    var key = new Vector2Int(x,y);
                    if (riverGrid.TryGetValue(key,out var old) && old.x<=edge) continue;
                    float blend = 1-Mathf.SmoothStep(0,1,Mathf.InverseLerp(.5f,apron,edge));
                    riverGrid[key] = new Vector3(edge,Mathf.Lerp(a.w,b.w,t),blend);
                }
                if (riverProfile == null) continue; // Surface rivers only mask vegetation.
                // Quarter pixel buckets also cover the coarser half-pixel outer grid.
                for (int y=(bottom-1)/8;y<=top/8;y++)
                for (int x=(left-1)/8;x<=right/8;x++)
                    riverCells.Add(new Vector2Int(x,y));
            }
        }

        bool RiverPatch(int i,int width,StreamingWorld world,int minX,int maxX,int minY,int maxY)
        {
            if (riverCells.Count==0) return false;
            Vector2 origin = mapPositions[i];
            int nx = Mathf.RoundToInt((mapPositions[i+1].x-origin.x)*RiverGrid);
            int ny = Mathf.RoundToInt((mapPositions[i+width].y-origin.y)*RiverGrid);
            if (nx>16 || ny>16) return false;
            var key = Vector2Int.RoundToInt(origin*RiverGrid);
            bool touched = false;
            for (int y=0;y<ny;y+=8)
            for (int x=0;x<nx;x+=8)
                touched |= riverCells.Contains(new Vector2Int((key.x+x)/8,(key.y+y)/8));
            if (!touched) return false;
            int first = vertices.Count;
            for (int y=0;y<=ny;y++)
            for (int x=0;x<=nx;x++)
            {
                float u=x/(float)nx,v=y/(float)ny;
                int a=i,b=i+1,c=i+width;
                if (u+v>1) { a=i+width+1; b=i+width; c=i+1; u=1-u; v=1-v; }
                float w=1-u-v;
                Vector3 pos=vertices[a]*w+vertices[b]*u+vertices[c]*v;
                Vector2Int pt = new Vector2Int(key.x+x,key.y+y);
                Vector2 p=(Vector2)pt/RiverGrid;
                if (riverGrid.TryGetValue(pt,out var stage))
                    pos.y = Mathf.Lerp(pos.y,stage.y*world.TerrainScale+.18f,stage.z);
                if ((p.x==minX || p.x==maxX) && p.y>=minY && p.y<=maxY ||
                    (p.y==minY || p.y==maxY) && p.x>=minX && p.x<=maxX)
                {
                    int tx=Mathf.Clamp(Mathf.FloorToInt(p.x),minX,maxX-1);
                    int ty=Mathf.Clamp(Mathf.CeilToInt(p.y),minY+1,maxY);
                    var obj=world.GetTerrainFromPixel(tx,ty);
                    var terrain=obj ? obj.GetComponent<Terrain>() : null;
                    if (terrain && terrain.terrainData)
                    {
                        pos.y=terrain.terrainData.GetInterpolatedHeight(p.x-tx,ty-p.y)
                            +obj.transform.position.y-world.PlayerTerrainTransform.position.y;
                        if (stage.z>0 && stage.x<.4f)
                            pos.y=Mathf.Max(pos.y,stage.y*world.TerrainScale+.18f);
                    }
                }
                vertices.Add(pos);
                mapPositions.Add(p);
                colors.Add(colors[a]*w+colors[b]*u+colors[c]*v);
                treeData.Add(treeData[a]*w+treeData[b]*u+treeData[c]*v);
                trackColors.Add(trackColors[a]*w+trackColors[b]*u+trackColors[c]*v);
                soilColors.Add(soilColors[a]*w+soilColors[b]*u+soilColors[c]*v);
                rockColors.Add(rockColors[a]*w+rockColors[b]*u+rockColors[c]*v);
                waterColors.Add(waterColors[a]*w+waterColors[b]*u+waterColors[c]*v);
                if (x==nx || y==ny) continue;
                int m=first+y*(nx+1)+x, n=m+nx+1;
                triangles.Add(m); triangles.Add(m+1); triangles.Add(n);
                triangles.Add(m+1); triangles.Add(n+1); triangles.Add(n);
            }
            return true;
        }

        void UpdateRoadMask(StreamingWorld world)
        {
            // The mask extends ten tiles past native terrain. Keep at least
            // eight tiles of padding for the vegetation and fog lookups.
            if (roadsCurrent && Math.Abs(roadCenterX-world.MapPixelX)<=2 &&
                Math.Abs(roadCenterY-world.MapPixelY)<=2 && roadRadius==world.TerrainDistance)
                return;
            roadCenterX=world.MapPixelX;
            roadCenterY=world.MapPixelY;
            roadRadius=world.TerrainDistance;
            roadsCurrent = true;
            roadSize=0;
            material.SetVector("_HorizonRoadBounds", Vector4.zero);
            if (roadSource == null)
                return;
            const int resolution = RoadResolution;
            int radius = world.TerrainDistance + 10;
            int span = 2 * radius + 1, size = span * resolution;
            if (size > SystemInfo.maxTextureSize || !SystemInfo.SupportsTextureFormat(TextureFormat.RGBA32))
                return;
            try
            {
                segments.Clear();
                roadSource(world.MapPixelX, world.MapPixelY, radius, segments);
                riverCells.Clear();
                if (riverProfile != null)
                {
                    int first = segments.Count;
                    riverProfile(world.MapPixelX,world.MapPixelY,radius,segments);
                    IndexRivers(first);
                }
                else if (riverSource != null)
                {
                    int first = segments.Count;
                    riverSource(world.MapPixelX, world.MapPixelY, radius, segments);
                    IndexRivers(first);
                }
                if (segments.Count == 0)
                    return;
                if (!roadMask || roadMask.width != size)
                {
                    Destroy(roadMask);
                    roadMask = new Texture2D(size, size, TextureFormat.RGBA32, true, true)
                        { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear };
                    roadPixels = new byte[4 * size * size];
                }
                else
                    Array.Clear(roadPixels, 0, roadPixels.Length);
                var origin = new Vector2(world.MapPixelX - radius, world.MapPixelY - radius - 1);
                for (int i = 0; i + 1 < segments.Count; i += 2)
                {
                    Vector2 a = ((Vector2)segments[i] - origin) * resolution;
                    Vector2 b = ((Vector2)segments[i+1] - origin) * resolution;
                    StampRoad(a, b, segments[i].z * resolution, size, segments[i].w >= 2 ? 2 : (int)segments[i].w);
                }
                roadMask.SetPixelData(roadPixels, 0);
                roadMask.Apply();
                roadOrigin=origin;
                roadSize=size;
                material.SetTexture("_HorizonRoadMask", roadMask);
                material.SetVector("_HorizonRoadBounds", new Vector4(origin.x, origin.y, 1f/span, 1f/span));
            }
            catch (Exception ex)
            {
                roadSource = null;
                Debug.LogWarning("[IliacHorizon] Road preview disabled: " + ex);
            }
        }

        void StampRoad(Vector2 a, Vector2 b, float radius, int size, int channel)
        {
            Vector2 ab = b - a;
            float inverse = 1f / Mathf.Max(0.00001f, ab.sqrMagnitude);
            Vector2 pad = Vector2.one * (radius + 1);
            Vector2 lo = Vector2.Max(Vector2.zero, Vector2.Min(a,b) - pad);
            Vector2 hi = Vector2.Min(Vector2.one * size, Vector2.Max(a,b) + pad);
            for (int y = (int)lo.y; y < hi.y; y++)
            for (int x = (int)lo.x; x < hi.x; x++)
            {
                Vector2 delta = new Vector2(x+0.5f,y+0.5f) - a;
                float distance = (delta - ab * Mathf.Clamp01(Vector2.Dot(delta, ab)*inverse)).magnitude;
                int index = 4 * (y * size + x) + channel;
                byte opacity = (byte)(255 * Mathf.Clamp01(radius + 0.6f - distance));
                if (opacity > roadPixels[index])
                    roadPixels[index] = opacity;
            }
        }

        void UpdateSurfaceMask(StreamingWorld world,bool winter)
        {
            // Recreate the stock ground noise just around the native terrain boundary.
            int radius = world.TerrainDistance + 5;
            int span = radius * 2 + 1;
            int size = span * surfaceSamplesPerTile;
            int originX = world.MapPixelX - radius;
            int originY = world.MapPixelY - radius - 1;

            if (surfaceMask && surfaceMask.width == size && originX == surfaceOriginX && originY == surfaceOriginY && previousWinter==winter && !meshDirty) return;
            bool reuse=surfaceMask && surfaceMask.width==size;
            if (!reuse)
            {
                Destroy(surfaceMask);
                surfaceMask = new Texture2D(size, size, TextureFormat.RGBA32, true, true)
                {
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Trilinear,
                };
                surfacePixels = new Color32[size * size];
                baseCoverage = new Color32[size * size];
            }

            FillCoverage(baseCoverage,surfacePixels,size,originX,originY,
                reuse ? (originX-surfaceOriginX)*surfaceSamplesPerTile : size,
                (originY-surfaceOriginY)*surfaceSamplesPerTile);
            Array.Copy(surfacePixels,baseCoverage,surfacePixels.Length);
            MatchEdgeCoverage(world,originX,originY,size,winter);
            BlendSurfaceCorners(surfacePixels,size);
            surfaceMask.SetPixels32(surfacePixels);
            surfaceMask.Apply();
            surfaceOriginX = originX;
            surfaceOriginY = originY;
            material.SetTexture(SurfaceMaskId, surfaceMask);
            material.SetVector(SurfaceBoundsId, new Vector4(originX, originY, 1f / span, 1f / span));
        }

        // Copy only raw noise. Native seam blending must be applied afresh.
        static void FillCoverage(Color32[] previous,Color32[] surfacePixels,int size,int originX,int originY,int dx,int dy)
        {
            int left=Mathf.Clamp(-dx,0,size),right=Mathf.Clamp(size-dx,0,size);
            const float seed = 417028f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    if(x==left && right>left && y+dy>=0 && y+dy<size)
                    {
                        Array.Copy(previous,(y+dy)*size+x+dx,surfacePixels,y*size+x,right-left);
                        x=right-1;
                        continue;
                    }
                    float worldX = (originX + (x + 0.5f) / surfaceSamplesPerTile) * MapsFile.WorldMapTileDim;
                    float worldZ = MapsFile.MaxWorldTileCoordZ -
                        (originY + (y + 0.5f) / surfaceSamplesPerTile) * MapsFile.WorldMapTileDim;
                    float weight = 0.9f * Mathf.PerlinNoise(seed + worldX * 0.05f, seed + worldZ * 0.05f) +
                        0.36f * Mathf.PerlinNoise(seed + worldX * 0.10f, seed + worldZ * 0.10f) +
                        0.144f * Mathf.PerlinNoise(seed + worldX * 0.20f, seed + worldZ * 0.20f);
                    surfacePixels[y * size + x] = new Color32(
                        weight >= 0.5f && weight <= 0.95f ? (byte)255 : (byte)0,
                        weight > 0.95f ? (byte)255 : (byte)0, 0, 255);
                }
            }

        }

        // The four edge strips do not cover the diagonal quadrants. Continue
        // both strips into each corner, matching their values along both axes.
        void BlendSurfaceCorners(Color32[] pixels,int size)
        {
            const int pad=5*surfaceSamplesPerTile, band=3*surfaceSamplesPerTile;
            for(int sx=-1;sx<=1;sx+=2)
            for(int sy=-1;sy<=1;sy+=2)
            {
                int first=(sx<0 ? pad : size-pad-1)+size*(sy<0 ? pad : size-pad-1);
                for(int j=1;j<=band;j++)
                for(int i=1;i<=band;i++)
                {
                    int x=i*sx,y=j*sy*size;
                    var a=pixels[first+x];
                    var b=pixels[first+y];
                    float wx=i/(float)(i+j)*(1-Mathf.SmoothStep(0,1,(j-1f)/surfaceSamplesPerTile));
                    float wy=j/(float)(i+j)*(1-Mathf.SmoothStep(0,1,(i-1f)/surfaceSamplesPerTile));
                    var original=pixels[first+x+y];
                    // Transfer just the correction so the original noise continues.
                    var ax=baseCoverage[first+x];
                    var by=baseCoverage[first+y];
                    float g=Mathf.Clamp(original.r+wx*(a.r-ax.r)+wy*(b.r-by.r),0,255);
                    float r=Mathf.Clamp(original.g+wx*(a.g-ax.g)+wy*(b.g-by.g),0,255-g);
                    pixels[first+x+y]=new Color32((byte)g,(byte)r,(byte)(wx*a.b+wy*b.b),255);
                }
            }
        }

        // Estimate the mix from rendered native tiles along each boundary.
        // Work in material weights so weather, biome palettes and lighting
        // still apply to the extrapolated surface as the player travels.
        void MatchEdgeCoverage(StreamingWorld world,int ox,int oy,int size,bool winter)
        {
            const int dim=MapsFile.WorldMapTileDim;
            int r=world.TerrainDistance;
            int width=(2*r+1)*surfaceSamplesPerTile;
            if(!edgeAlbedo || edgeAlbedo.width!=width)
            {
                Destroy(edgeAlbedo);
                edgeAlbedo=new Texture2D(width,4,TextureFormat.RGBA32,false,true)
                    {wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Bilinear};
                edgeSamples=new Color[width*4];
                material.SetTexture("_HorizonEdgeAlbedo",edgeAlbedo);
            }
            Array.Clear(edgeSamples,0,edgeSamples.Length);
            var maps=DaggerfallUnity.Instance.ContentReader.MapFileReader;
            for(int edge=0;edge<4;edge++)
            for(int k=-r;k<=r;k++)
            {
                int dx=edge<2 ? (edge==0 ? -1 : 1) : 0;
                int dy=edge<2 ? 0 : (edge==2 ? -1 : 1);
                int mx=world.MapPixelX+(dx!=0 ? dx*r : k);
                int my=world.MapPixelY+(dy!=0 ? dy*r : k);
                var obj=world.GetTerrainFromPixel(mx,my);
                var tile=obj ? obj.GetComponent<DaggerfallTerrain>() : null;
                if(!tile || tile.MapData.hasLocation) continue;
                var records=tile.TileMap;
                if(records==null || records.Length!=dim*dim) continue;
                // Estimate the local biome mix from the whole rendered tile.
                // Preserve fine patches in the outer band instead of stretching
                // the row of pixels at the edge out across the landscape.
                float grassSum=0,rockSum=0,land=0;
                for(int y=2;y<dim;y+=5)
                for(int x=2;x<dim;x+=5)
                    AccumulateCover(records[x+y*dim].a>>2,ref grassSum,ref rockSum,ref land);
                if(land<32) continue;
                float meanGrass=grassSum/land,meanRock=rockSum/land;
                groundRecords.TryGetValue(GroundArchive(maps,mx,my,winter),out var swatches);
                // Estimate visible crown area, accounting for overlapping billboards.
                // Keep this separate from the density slider and the sprite count.
                byte crowns=0;
                if(distantVegetation && stands.TryGetValue(tile.MapData.worldClimate,out var sample) && sample.Tiles>0)
                {
                    float area=sample.Area/(sample.Tiles*tileSize*tileSize);
                    crowns=(byte)Mathf.RoundToInt(255*(1-Mathf.Exp(-.55f*area)));
                }
                for(int u=0;u<surfaceSamplesPerTile;u++)
                {
                    float grass=0,rock=0,count=0;
                    Color sum=Color.clear;
                    int samples=0;
                    for(int t=Math.Max(0,4*u-4);t<Math.Min(dim,4*u+8);t++)
                    for(int d=0;d<12;d++)
                    {
                        int x=dx==0 ? t : dx<0 ? d : dim-1-d;
                        int y=dy==0 ? dim-1-t : dy<0 ? dim-1-d : d;
                        int record=records[x+y*dim].a>>2;
                        AccumulateCover(record,ref grass,ref rock,ref count);
                        // Preserve the actual tint of mixed tiles. Ignore roads and water.
                        if(swatches!=null && (record==1 || record==2 || record==3 ||
                            (record>=10 && record<=12) || (record>=15 && record<=17) || record==51 || record==53))
                        {
                            sum+=swatches[record];
                            samples++;
                        }
                    }
                    if(count<12) continue;
                    if(samples>=12)
                    {
                        Color avg=sum/samples;
                        avg.a=1;
                        edgeSamples[edge*width+(k+r)*surfaceSamplesPerTile+u]=avg;
                    }
                    for(int d=0;d<surfaceSamplesPerTile*3;d++)
                    {
                        int x=(mx-ox)*surfaceSamplesPerTile+(dx==0 ? u : dx<0 ? -1-d : surfaceSamplesPerTile+d);
                        int y=(my-1-oy)*surfaceSamplesPerTile+(dy==0 ? u : dy<0 ? -1-d : surfaceSamplesPerTile+d);
                        int id=x+size*y;
                        float dist=d/(float)surfaceSamplesPerTile;
                        float blend=1-Mathf.SmoothStep(0,1,dist/.45f);
                        float influence=.72f*(1-Mathf.SmoothStep(0,1,dist/3));
                        var old=surfacePixels[id];
                        float g=Mathf.Lerp(old.r,255*meanGrass,influence);
                        float r0=Mathf.Lerp(old.g,255*meanRock,influence);
                        surfacePixels[id]=new Color32((byte)Mathf.Lerp(g,255*grass/count,blend),
                            (byte)Mathf.Lerp(r0,255*rock/count,blend),crowns,255);
                    }
                }
            }
            edgeAlbedo.SetPixels(edgeSamples);
            edgeAlbedo.Apply(false);
        }

        static void AccumulateCover(int id,ref float grass,ref float rock,ref float count)
        {
            if(id==2) grass++;
            else if(id==3) rock++;
            else if(id>=10 && id<=12) grass+=(id-9)*.25f;
            else if(id==51) grass+=.5f;
            else if(id==53) { grass+=.5f; rock+=.5f; }
            else if(id>=15 && id<=17) { rock+=(id-14)*.25f; grass+=(18-id)*.25f; }
            else if(id!=1) return;
            count++;
        }

        static Func<int,int> biomeArchive;
        static readonly Dictionary<int,int> biomeArchives=new Dictionary<int,int>();
        static int BiomeArchive(int climate)
        {
            if(!biomeArchives.TryGetValue(climate,out int archive))
                biomeArchives[climate]=archive=biomeArchive(climate);
            return archive;
        }
        string biomeRegion;
        static int GroundArchive(MapsFile maps, int x, int y, bool winter)
        {
            if(biomeArchive!=null) return BiomeArchive(maps.GetClimateIndex(x,y));
            var climate = MapsFile.GetWorldClimateSettings(maps.GetClimateIndex(x, y));
            bool desert = climate.ClimateType == DaggerfallConnect.DFLocation.ClimateBaseType.Desert;
            return climate.GroundArchive + (winter && !desert ? 1 : 0);
        }

        GroundPalette GetGroundPalette(DaggerfallWorkshop.Utility.TextureReader reader, int archive)
        {
            GroundPalette palette;
            if (liveGround.TryGetValue(archive, out palette))
                return palette;
            if (!palettes.TryGetValue(archive, out palette))
            {
                palette.Water = AverageGroundTexture(reader, archive, 0, new Color(0.23f, 0.40f, 0.57f));
                palette.Grass = AverageGroundTexture(reader, archive, 2, new Color(0.20f, 0.29f, 0.115f));
                palette.Dirt = AverageGroundTexture(reader, archive, 1, new Color(0.36f, 0.26f, 0.15f));
                palette.Stone = AverageGroundTexture(reader, archive, 3, new Color(0.28f, 0.27f, 0.24f));
                palette.Tracks = AverageGroundTexture(reader, archive, 54, new Color(.36f,.26f,.15f));
                palette.Paving = AverageGroundTexture(reader, archive, 46, palette.Stone);
                palettes.Add(archive, palette);
            }
            return palette;
        }

        static Color AverageGroundTexture(DaggerfallWorkshop.Utility.TextureReader reader, int archive, int record, Color fallback)
        {
            var settings = new GetTextureSettings
            {
                archive = archive,
                record = record,
                stayReadable = true,
                alphaIndex = -1,
            };
            var result = reader.GetTexture2D(settings);
            var texture = result.albedoMap;
            if (!texture)
                return WorkingColor(fallback);

            try
            {
                Color sum = Color.clear;
                var pixels = texture.GetPixels32();
                bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
                foreach (Color32 pixel in pixels)
                {
                    Color color = pixel;
                    sum += linear ? color.linear : color;
                }
                return pixels.Length > 0 ? sum / pixels.Length : WorkingColor(fallback);
            }
            finally
            {
                Destroy(texture);
            }
        }

        static Color WorkingColor(Color srgb)
        {
            return QualitySettings.activeColorSpace == ColorSpace.Linear ? srgb.linear : srgb;
        }

        void AddSeamStrip(StreamingWorld world, int row, int col, int width, int minX, int maxX, int minY, int maxY)
        {
            int i = row * width + col;
            if (columns[col] == minX && col > 0)
                AddOverlap(world, i + width, i, Vector3.right);
            if (columns[col + 1] == maxX && col + 2 < width)
                AddOverlap(world, i + 1, i + width + 1, Vector3.left);
            if (rows[row] == minY && row > 0)
                AddOverlap(world, i, i + 1, Vector3.back);
            if (rows[row + 1] == maxY && row + 2 < rows.Count)
                AddOverlap(world, i + width + 1, i + width, Vector3.forward);
        }

        void AddOverlap(StreamingWorld world, int a, int b, Vector3 inward)
        {
            // Extend under the native boundary so mismatched edge samples cannot expose the sky.
            // The native edge can dip far below the chord on steep terrain.
            // Measure its largest deviation and tuck the strip below that dip.
            var mid = (mapPositions[a] + mapPositions[b]) * .5f;
            var direction = new Vector2(inward.x, -inward.z);
            int x = Mathf.FloorToInt(mid.x + direction.x * .01f);
            int y = Mathf.CeilToInt(mid.y + direction.y * .01f);
            var obj = world.GetTerrainFromPixel(x,y);
            var native = obj ? obj.GetComponent<Terrain>() : null;
            var data = native ? native.terrainData : null;
            float depth = tileSize * .04f;
            if (data)
            {
                int count = Mathf.CeilToInt((data.heightmapResolution-1) *
                    Vector2.Distance(mapPositions[a],mapPositions[b]));
                float baseY = obj.transform.position.y - world.PlayerTerrainTransform.position.y;
                for (int k = 0; k <= count; k++)
                {
                    float t = k/(float)count;
                    var point = Vector2.Lerp(mapPositions[a],mapPositions[b],t) + direction*.018f;
                    float actual = data.GetInterpolatedHeight(point.x-x, y-point.y) + baseY;
                    depth = Mathf.Max(depth, Mathf.Lerp(vertices[a].y,vertices[b].y,t) - actual + 8f);
                }
            }
            Vector3 offset = inward * (tileSize * .018f) + Vector3.down * depth;
            int innerA = vertices.Count;
            int innerB = innerA + 1;
            vertices.Add(vertices[a] + offset);
            vertices.Add(vertices[b] + offset);
            treeData.Add(treeData[a]);
            treeData.Add(treeData[b]);
            colors.Add(colors[a]);
            colors.Add(colors[b]);
            waterColors.Add(waterColors[a]);
            waterColors.Add(waterColors[b]);
            trackColors.Add(trackColors[a]);
            trackColors.Add(trackColors[b]);
            soilColors.Add(soilColors[a]);
            soilColors.Add(soilColors[b]);
            rockColors.Add(rockColors[a]);
            rockColors.Add(rockColors[b]);
            var mapOffset = direction * .018f;
            mapPositions.Add(mapPositions[a] + mapOffset);
            mapPositions.Add(mapPositions[b] + mapOffset);
            triangles.Add(a);
            triangles.Add(b);
            triangles.Add(innerA);
            triangles.Add(b);
            triangles.Add(innerB);
            triangles.Add(innerA);
        }

        void AppendEasternRanges(StreamingWorld world, MapsFile maps, float ocean)
        {
            if (!wrothgarCenter.HasValue)
                wrothgarCenter = GetRegionLatitude(maps, "Wrothgarian Mountains");
            if (!dragontailCenter.HasValue)
                dragontailCenter = GetRegionLatitude(maps, "Dragontail Mountains");

            int halfGap = wrothgarCenter.HasValue && dragontailCenter.HasValue
                ? Mathf.Abs(wrothgarCenter.Value - dragontailCenter.Value) / 2
                : wrothgarHalfLength;
            int bankoraiHalfLength = halfGap / 3;
            int adjacentLimit = halfGap - bankoraiHalfLength - 2;
            if (wrothgarCenter.HasValue)
                AppendRidge(world, ocean, wrothgarCenter.Value, Mathf.Min(wrothgarHalfLength, adjacentLimit),
                    29f, 6500f, 2850f, 3.2f, new Color(0.29f, 0.30f, 0.31f), true);
            if (dragontailCenter.HasValue)
                AppendRidge(world, ocean, dragontailCenter.Value, Mathf.Min(dragontailHalfLength, adjacentLimit),
                    32f, 7600f, 3600f, 8.7f, new Color(0.33f, 0.325f, 0.32f), false);
            if (wrothgarCenter.HasValue && dragontailCenter.HasValue)
            {
                int bankoraiCenter = (wrothgarCenter.Value + dragontailCenter.Value) / 2;
                AppendRidge(world, ocean, bankoraiCenter, bankoraiHalfLength,
                    24f, 3800f, 3150f, 13.4f, new Color(0.31f, 0.31f, 0.305f), false);
            }
        }

        static int? GetRegionLatitude(MapsFile maps, string name)
        {
            var region = maps.GetRegion(name);
            if (region.MapTable == null || region.MapTable.Length == 0)
                return null;

            int totalY = 0;
            foreach (var location in region.MapTable)
                totalY += MapsFile.LongitudeLatitudeToMapPixel(location.Longitude, location.Latitude).Y;
            return totalY / region.MapTable.Length;
        }

        void AppendRidge(StreamingWorld world, float ocean, int center, int halfLength,
            float crestDistance, float peakHeight, float snowAltitude, float seed, Color rockColor, bool druadachBehind)
        {
            halfLength = Mathf.Min(halfLength, (int)Mathf.Min(center - rows[0], rows[rows.Count - 1] - center));
            if (halfLength < 2)
                return;

            const int step = 2;
            const int width = ridgeDepth / step;
            int first = vertices.Count;
            int eastEdge = MapsFile.MaxMapPixelX;
            Color rock = WorkingColor(rockColor);
            Color snow = WorkingColor(new Color(0.79f, 0.83f, 0.88f));

            for (int dy = -halfLength; dy <= halfLength; dy += step)
            {
                int y = center + dy;
                int row = rows.BinarySearch(y);
                float edgeHeight;
                if (row >= 0)
                    edgeHeight = vertices[(row + 1) * columns.Count - 1].y;
                else
                {
                    int next = ~row;
                    edgeHeight = Mathf.Lerp(vertices[next * columns.Count - 1].y,
                        vertices[(next + 1) * columns.Count - 1].y,
                        Mathf.InverseLerp(rows[next - 1], rows[next], y));
                }
                float along = dy / (float)halfLength;
                float taper = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.55f, 1f, Mathf.Abs(along)));

                for (int dx = step; dx <= ridgeDepth; dx += step)
                {
                    float depthFade = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(druadachBehind ? 91f : 48f, druadachBehind ? ridgeDepth : 76f, dx));
                    float crest = crestDistance + 16f * (Mathf.PerlinNoise(seed, dy * 0.075f + 21f) - 0.5f);
                    float crossSection = RidgeFace(dx, crest, 29f, 19f);
                    float relief = Mathf.PerlinNoise(seed + 2f, dy * 0.093f + 37f);
                    float crags = Mathf.PerlinNoise(seed + dx * 0.13f, dy * 0.32f + 19f);
                    float massif = Mathf.PerlinNoise(seed + 8f, dy * 0.042f + 51f);
                    float peaks = Mathf.Lerp(0.32f, 1.17f, massif) *
                        Mathf.Lerp(0.57f, 1f, relief) * Mathf.Lerp(0.85f, 1.15f, crags);
                    float foothills = Mathf.PerlinNoise(dx * 0.14f + 5f, dy * 0.12f + 13f);
                    float rise = Mathf.SmoothStep(0f, 1f, dx / 10f);
                    float spurs = RidgeFace(dx, crest - 15f, 18f, 13f) * foothills;
                    float height = Mathf.Lerp(edgeHeight, ocean * world.TerrainScale, rise * (1f - taper * depthFade)) +
                        taper * depthFade * rise * (450f * foothills +
                            peakHeight * (crossSection * peaks + spurs * 0.23f));

                    if (druadachBehind)
                    {
                        float shiftedAlong = (dy + halfLength * 0.20f) / halfLength;
                        float druadachTaper = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.35f, 0.78f, Mathf.Abs(shiftedAlong)));
                        float druadachCrest = 73f + 9f * Mathf.Sin(dy * 0.15f + 0.8f);
                        float face = RidgeFace(dx, druadachCrest, 32f, 26f);
                        float summits = 0.30f + 0.70f * Mathf.PerlinNoise(17.6f, dy * 0.12f + 27f);
                        height += 8700f * face * summits * druadachTaper * taper * depthFade;
                    }

                    int x = eastEdge + dx;
                    vertices.Add(new Vector3((x - world.MapPixelX) * tileSize, height, (world.MapPixelY - y) * tileSize));
                    mapPositions.Add(new Vector2(x, y));
                    float gullies = Mathf.Pow(1f - Mathf.Abs(2f * crags - 1f), 3f);
                    float snowLine = snowAltitude + 850f * foothills - 600f * gullies;
                    Color surface = Color.Lerp(rock * (0.82f + 0.35f * crags), snow, Mathf.SmoothStep(0f, 1f,
                        Mathf.InverseLerp(snowLine, snowLine + 450f, height)) *
                        Mathf.Lerp(0.52f, 1f, gullies));
                    surface.a = 0f;
                    colors.Add(surface);
                    treeData.Add(Vector4.zero);
                    trackColors.Add(Vector4.zero);
                    soilColors.Add(new Vector4(surface.r, surface.g, surface.b, 0f));
                    rockColors.Add(new Vector4(surface.r, surface.g, surface.b, 0f));
                    waterColors.Add(new Vector3(surface.r, surface.g, surface.b));
                }
            }

            // Stitch the first ridge column to the actual edge vertices. A
            // separately sampled edge cuts across valleys on the variable LOD grid.
            int edgeRow = rows.BinarySearch(center - halfLength);
            if (edgeRow < 0) edgeRow = ~edgeRow;
            int edgeEnd = rows.BinarySearch(center + halfLength);
            if (edgeEnd < 0) edgeEnd = ~edgeEnd - 1;
            int ridgeEnd = 2 * halfLength / step;
            int ridgeRow = 0;
            while (edgeRow < edgeEnd || ridgeRow < ridgeEnd)
            {
                int edge = (edgeRow + 1) * columns.Count - 1;
                int ridge = first + ridgeRow * width;
                triangles.Add(edge);
                triangles.Add(ridge);
                if (edgeRow < edgeEnd && (ridgeRow == ridgeEnd ||
                    rows[edgeRow + 1] <= mapPositions[ridge + width].y))
                {
                    triangles.Add(edge + columns.Count);
                    edgeRow++;
                }
                else
                {
                    triangles.Add(ridge + width);
                    ridgeRow++;
                }
            }

            for (int row = 0; row < ridgeEnd; row++)
            {
                for (int col = 0; col < width - 1; col++)
                {
                    int i = first + row * width + col;
                    triangles.Add(i);
                    triangles.Add(i + 1);
                    triangles.Add(i + width);
                    triangles.Add(i + 1);
                    triangles.Add(i + width + 1);
                    triangles.Add(i + width);
                }
            }
        }

        static float RidgeFace(float x, float crest, float nearWidth, float farWidth)
        {
            float width = x < crest ? nearWidth : farWidth;
            float slope = Mathf.Clamp01(1f - Mathf.Abs(x - crest) / width);
            return slope * slope * (0.65f + 0.35f * slope);
        }

        static void BuildAxis(List<float> axis, int min, int max, int detailMin, int detailMax)
        {
            axis.Clear();
            // The close grid retains every tile edge. Farther away, use a map-aligned grid.
            for (int coordinate = min; coordinate <= max; coordinate++)
            {
                if (coordinate == min || coordinate == max || (coordinate - min) % distantStep == 0 ||
                    ((coordinate-min)%4==0 && coordinate>=detailMin-64 && coordinate<=detailMax+64) ||
                    (coordinate >= detailMin && coordinate <= detailMax))
                    axis.Add(coordinate);
                if (coordinate < min || coordinate >= max || coordinate < detailMin || coordinate >= detailMax)
                    continue;
                float distance = Mathf.Abs(coordinate + .5f - (detailMin + detailMax)*.5f);
                int divisions = distance < 13f ? 4 : 2;
                for (int k = 1; k < divisions; k++)
                    axis.Add(coordinate + k / (float)divisions);
            }
        }

        ITerrainSampler probeSampler;
        readonly Dictionary<Vector2Int, float> samples = new Dictionary<Vector2Int, float>();
        readonly Queue<Vector2Int> probes = new Queue<Vector2Int>();
        int probeX, probeY, probeRadius;
        bool probeFailed;

        // A sampler job generates a whole heightmap. Use all four corners and
        // spread the outer ring across frames, then rebuild once per completed ring.
        void UpdateProbes(StreamingWorld world)
        {
            var active = DaggerfallUnity.Instance.TerrainSampler;
            if (active != probeSampler)
            {
                nearSea?.Invalidate();
                probeSampler = active;
                probeFailed = false;
                resetGrid=true; samples.Clear();
                probes.Clear();
                probeRadius = -1;
                InvalidateMesh();
            }
            // WoD probes populate a cache consumed only by live terrain promotion.
            if(active.GetType().FullName=="Monobelisk.InterestingTerrainSampler") return;
            if (heightSource != null || active.GetType() == typeof(DefaultTerrainSampler) || probeFailed)
                return;
            int near = world.TerrainDistance;
            if (probeRadius != near || probeX != world.MapPixelX || probeY != world.MapPixelY)
            {
                probeRadius = near;
                probeX = world.MapPixelX;
                probeY = world.MapPixelY;
                probes.Clear();
                if (samples.Count > 8192) { resetGrid=true; samples.Clear(); }
                int r = near + 5;
                for (int y = (probeY-r) & ~1; y <= probeY+r; y += 2)
                for (int x = (probeX-r) & ~1; x <= probeX+r; x += 2)
                {
                    if (x < MapsFile.MinMapPixelX || y < MapsFile.MinMapPixelY ||
                        x >= MapsFile.MaxMapPixelX || y >= MapsFile.MaxMapPixelY ||
                        (Math.Abs(x-probeX) < near && Math.Abs(y-probeY) < near))
                        continue;
                    var key = new Vector2Int(x,y);
                    if (!samples.ContainsKey(key))
                        probes.Enqueue(key);
                }
            }
            if (probes.Count == 0)
                return;
            var point = probes.Dequeue();
            var state = UnityEngine.Random.state;
            try
            {
                Probe(point.x, point.y);
            }
            catch (Exception ex)
            {
                resetGrid=true; samples.Clear();
                probes.Clear();
                probeFailed = true;
                Debug.LogWarning("[IliacHorizon] Falling back to stock heights for " + active.GetType() + ": " + ex);
            }
            finally { UnityEngine.Random.state = state; }
            if (probes.Count == 0)
                InvalidateMesh();
        }

        void Probe(int x, int y)
        {
            int n = probeSampler.HeightmapDimension;
            if (n < 2 || n > 513)
                throw new InvalidOperationException("Unsupported heightmap dimension " + n);
            var pixel = TerrainHelper.GetMapPixelData(DaggerfallUnity.Instance.ContentReader, x, y);
            pixel.nativeArrayList = new List<IDisposable>();
            int count = MapsFile.WorldMapTileDim * MapsFile.WorldMapTileDim;
            try
            {
                pixel.heightmapData = new NativeArray<float>(n*n, Allocator.TempJob);
                pixel.tilemapData = new NativeArray<byte>(count, Allocator.TempJob);
                pixel.tileMap = new NativeArray<Color32>(count, Allocator.TempJob);
                pixel.avgMaxHeight = new NativeArray<float>(new float[] { 0, float.MinValue }, Allocator.TempJob);
                probeSampler.ScheduleGenerateSamplesJob(ref pixel).Complete();
                for (int dy = 0; dy <= 1; dy++)
                for (int dx = 0; dx <= 1; dx++)
                {
                    float value = pixel.heightmapData[(dy*n+dx)*(n-1)] * probeSampler.MaxTerrainHeight;
                    if (float.IsNaN(value) || float.IsInfinity(value))
                        throw new InvalidOperationException("Invalid height");
                    samples[new Vector2Int(x+dx,y-dy)] = Mathf.Max(probeSampler.OceanElevation, value);
                }
            }
            finally
            {
                foreach (var array in pixel.nativeArrayList)
                    array.Dispose();
                if (pixel.heightmapData.IsCreated) pixel.heightmapData.Dispose();
                if (pixel.tilemapData.IsCreated) pixel.tilemapData.Dispose();
                if (pixel.tileMap.IsCreated) pixel.tileMap.Dispose();
                if (pixel.avgMaxHeight.IsCreated) pixel.avgMaxHeight.Dispose();
            }
        }

        // Monotone cubic interpolation rounds crests without overshooting into water.
        static float Cubic(float a, float b, float c, float d, float t)
        {
            float delta = c-b;
            float left = (b-a)*delta > 0 ? 2f*(b-a)*delta/(c-a) : 0f;
            float right = (d-c)*delta > 0 ? 2f*(d-c)*delta/(d-b) : 0f;
            return b + t*(left + t*(3f*delta-2f*left-right+t*(left+right-2f*delta)));
        }

        float SmoothHeight(float x, float y, float ocean)
        {
            int ix = Mathf.FloorToInt(x), iy = Mathf.FloorToInt(y);
            // The close mesh includes quarter-pixel vertices. Use the
            // actual drainage surface where Lands owns the entire sample.
            if(basinSource!=null && (ix!=x || iy!=y))
            {
                float basinHeight=basinSource(x,y);
                if(basinHeight>=0) return basinHeight;
            }
            float RowAt(int row)
            {
                row = Mathf.Clamp(row, MapsFile.MinMapPixelY-1, MapsFile.MaxMapPixelY-1);
                if (x == ix) return SampleHeight(ix,row,ocean);
                return Cubic(SampleHeight(Mathf.Max(ix-1,MapsFile.MinMapPixelX),row,ocean),
                    SampleHeight(ix,row,ocean), SampleHeight(ix+1,row,ocean),
                    SampleHeight(Mathf.Min(ix+2,MapsFile.MaxMapPixelX),row,ocean), x-ix);
            }
            if (y == iy) return RowAt(iy);
            return Cubic(RowAt(iy-1), RowAt(iy), RowAt(iy+1), RowAt(iy+2), y-iy);
        }

        float SampleHeight(int x, int y, float ocean)
        {
            if (heightSource != null)
                return heightSource(x, y);

            int key = (y + 1) * (MapsFile.MaxMapPixelX + 1) + x;
            float elevation;
            if (!stockHeights.TryGetValue(key, out elevation))
            {
                var woods = DaggerfallUnity.Instance.ContentReader.WoodsFileReader;
                // Coordinates match the default sampler's south-west tile corner.
                int mapX = x - 1;
                if(probeSampler?.GetType().FullName=="Monobelisk.InterestingTerrainSampler")
                    return Mathf.Max(ocean,woods.GetHeightMapValue(mapX,y)*probeSampler.MeanTerrainHeightScale);
                float baseHeight = woods.GetHeightMapValue(mapX, y) * 8f;
                float detailHeight = woods.GetLargeMapData(mapX, y)[2, 3] * 4f;
                elevation = baseHeight + detailHeight;
                stockHeights.Add(key, elevation);
            }

            elevation = Mathf.Max(ocean, elevation);
            if (samples.Count != 0 && samples.TryGetValue(new Vector2Int(x,y), out float actual))
            {
                float distance = Mathf.Max(Mathf.Abs(x-probeX-0.5f), Mathf.Abs(y-probeY+0.5f)) - probeRadius - 0.5f;
                return Mathf.Lerp(actual, elevation, Mathf.SmoothStep(0, 1, (distance-2f)/3f));
            }
            return elevation;
        }

        void ApplyView(Camera camera)
        {
            if (cameraInUse != camera)
            {
                RestoreView();
                cameraInUse = camera;
                cameraEffects = camera.GetComponent<PostProcessLayer>();
                oldClip = camera.farClipPlane;
            }
            else if (!Mathf.Approximately(camera.farClipPlane, appliedClip))
                oldClip = camera.farClipPlane;

            // Reserve depth for the native grid, including its diagonal and the
            // vertical distance in debug flight. The shader handles the far mesh.
            float extent = (previousRadius + 1) * tileSize;
            float altitude = camera.transform.position.y - terrainRenderer.transform.position.y;
            float limit = Mathf.Sqrt(2f * extent * extent + altitude * altitude);
            appliedClip = Mathf.Max(oldClip, Mathf.Ceil(limit / (0.8f * tileSize)) * tileSize);
            if (!Mathf.Approximately(camera.farClipPlane, appliedClip))
                camera.farClipPlane = appliedClip;
        }

        void AfterCameraRender(Camera camera)
        {
            if (camera == cameraInUse) RestoreFogVisibility();
        }

        static bool IsDistanceFog(GameManager game)
        {
            var weather = game.WeatherManager;
            if (!weather || !weather.PlayerWeather || game.PlayerMotor.IsSwimming)
                return false;
            var type = weather.PlayerWeather.WeatherType;
            var profile = weather.currentOutdoorFogSettings;
            return (type == WeatherType.None || type == WeatherType.Cloudy || type == WeatherType.Overcast) &&
                RenderSettings.fogMode == profile.fogMode &&
                Mathf.Approximately(RenderSettings.fogDensity, profile.density);
        }

        void BeforeCameraRender(Camera camera)
        {
            if (camera != cameraInUse || !terrainRenderer.enabled)
                return;

            var game = GameManager.Instance;
            var weather = game.WeatherManager;
            var weatherType = weather.PlayerWeather.WeatherType;
            cloudShadows.Project(game, camera, weatherType == WeatherType.Cloudy);
            bool technicalFog = IsDistanceFog(game);

            if (disableDistanceFog && technicalFog && RenderSettings.fog)
            {
                RenderSettings.fog = false;
                suppressedFog = true;
            }

            // Supply fog directly so the bundle does not depend on Unity retaining fog shader variants.
            Color hazeColor=RenderSettings.fogColor;
            if(technicalFog && atmosphericHaze && !RenderSettings.fog)
            {
                var clock=DaggerfallUnity.Instance.WorldTime.Now;
                float hour=clock.Hour+clock.Minute/60f;
                float daylight=Mathf.SmoothStep(0,1,(hour-DaggerfallWorkshop.Utility.DaggerfallDateTime.DawnHour)/2f)
                    *Mathf.SmoothStep(0,1,(DaggerfallWorkshop.Utility.DaggerfallDateTime.DuskHour-hour)/2f);
                if(daylight<1)
                {
                    Color night=NightAir();
                    hazeColor=Color.Lerp(QualitySettings.activeColorSpace==ColorSpace.Linear ? night.gamma : night,
                        hazeColor,daylight);
                }
            }
            material.SetColor(FogColorId,hazeColor);
            // Five percent contrast at the selected visibility distance in clear air.
            float hazeExtinction = technicalFog && atmosphericHaze && !RenderSettings.fog ? 2.996f / (hazeVisibilityKm * 1000f) : 0f;
            material.SetFloat(HazeId, hazeExtinction);
            var fogParameters = new Vector4(
                RenderSettings.fog ? (float)RenderSettings.fogMode : 0f,
                RenderSettings.fogStartDistance, RenderSettings.fogEndDistance, RenderSettings.fogDensity);
            material.SetVector(FogParametersId, fogParameters);
            Shader.SetGlobalVector("_IliacRiverFog", fogParameters);
            Shader.SetGlobalColor("_IliacRiverFogColor", RenderSettings.fogColor);
            if (nearSea != null)
            {
                fogParameters.x = RenderSettings.fog ? (float)RenderSettings.fogMode : 0f;
                nearSea.SetFog(FogColorId, RenderSettings.fogColor, FogParametersId, fogParameters);
            }

            int fogState = (int)weatherType * 32 + (int)RenderSettings.fogMode * 8 + (hazeExtinction > 0f ? 4 : 0) +
                (RenderSettings.fog ? 2 : 0) + (disableDistanceFog ? 1 : 0);
            if (fogState != lastFogState || hazeVisibilityKm != lastHazeVisibilityKm)
            {
                lastFogState = fogState;
                lastHazeVisibilityKm = hazeVisibilityKm;
                Debug.Log("[Iliac Bay Enhancements - Horizon] Outdoor camera fog: " + weatherType + ", mode=" + RenderSettings.fogMode +
                    ", enabled=" + RenderSettings.fog + ", start=" + RenderSettings.fogStartDistance +
                    ", end=" + RenderSettings.fogEndDistance + ", density=" + RenderSettings.fogDensity +
                    ", deferredFogSuppressed=" + suppressedDeferredFog + ", DisableVanillaDistanceFog=" + disableDistanceFog + ", hazeVisibilityKm=" + hazeVisibilityKm + ", hazeExtinction=" + hazeExtinction);
            }
        }

        void RestoreFogVisibility()
        {
            if (suppressedDeferredFog && cameraEffects && cameraEffects.fog != null)
                cameraEffects.fog.enabled = true;
            suppressedDeferredFog = false;
            if (suppressedFog)
                RenderSettings.fog = true;
            suppressedFog = false;
        }

        void RestoreView()
        {
            DetachValleyFog();
            RestoreWind();
            if (cloudShadows)
                cloudShadows.Release();
            RestoreFogVisibility();
            if (cameraInUse && Mathf.Approximately(cameraInUse.farClipPlane, appliedClip))
                cameraInUse.farClipPlane = oldClip;
            cameraInUse = null;
            cameraEffects = null;
            lastFogState = -1;
        }

        void OnDisable()
        {
            StreamingWorld.OnUpdateTerrainsStart -= BeginTerrainStreaming;
            StreamingWorld.OnUpdateTerrainsEnd -= EndTerrainStreaming;
            terrainStreaming = false;
            Camera.onPreCull -= BeforeCameraRender;
            Camera.onPostRender -= AfterCameraRender;
            SaveLoadManager.OnLoad -= OnLoad;
            if (terrainRenderer)
                terrainRenderer.enabled = false;
            if (nearSea != null)
                nearSea.SetVisible(false, Vector3.zero);
            RestoreView();
        }

        void OnDestroy()
        {
            if (nearSea != null)
                nearSea.Dispose();
            DisposeValleyFog();
            Destroy(surfaceMask);
            Destroy(edgeAlbedo);
            Destroy(roadMask);
            Destroy(sampleMaterial);
            Destroy(swatch);
            Destroy(canopyMask);
            Destroy(coastMask);
            Destroy(mesh);
            Destroy(material);
        }
    }
}

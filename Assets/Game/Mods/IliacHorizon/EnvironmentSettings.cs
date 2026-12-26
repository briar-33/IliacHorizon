using System;
using System.IO;
using FullSerializer;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Weather;
using DaggerfallWorkshop.Game.Utility.ModSupport;
using DaggerfallWorkshop.Game.Utility.ModSupport.ModSettings;
using UnityEngine;
using Seasons = DaggerfallWorkshop.Utility.DaggerfallDateTime.Seasons;

namespace IliacHorizon
{
    public sealed class HorizonWeatherPreview : MonoBehaviour
    {
        int mode;

        internal void Select(int value)
        {
            if (mode == value)
                return;
            mode = value;
            enabled = true;
        }

        void LateUpdate()
        {
            if (!GameManager.HasInstance)
                return;
            var game = GameManager.Instance;
            if (!game.IsPlayingGame() || game.IsPlayerInside)
                return;
            var weather = game.WeatherManager;
            if (!weather || !weather.PlayerWeather || !weather.PlayerWeather.PlayerGps ||
                !weather.PlayerWeather.PlayerGps.ReadyCheck())
                return;
            if (mode == 0)
            {
                weather.SetWeatherFromWeatherClimateArray();
                enabled = false;
                return;
            }
            // DFU orders its weather types from Sunny (0) to Snow (6).
            var selected = (WeatherType)(mode - 1);
            if (weather.PlayerWeather.WeatherType != selected)
                weather.SetWeather(selected);
        }
    }

    internal static class EnvironmentSettings
    {
        internal static void Install(Mod mod)
        {
            StreamingWorld.OnPreInitWorld += () => worldStarted = true;
            StreamingWorld.OnUpdateTerrainsStart += BeginStreaming;
            StreamingWorld.OnUpdateTerrainsEnd += EndStreaming;
            try
            {
                Migrate(mod);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Iliac Bay Enhancements - Horizon] Settings migration skipped. " + ex.Message);
            }
        }

        static fsData ReadValues(string path)
        {
            if (!File.Exists(path)) return null;
            var root = fsJsonParser.Parse(File.ReadAllText(path));
            return Entry(root, "Values");
        }

        static fsData Entry(fsData parent, string key)
        {
            fsData value;
            return parent != null && parent.IsDictionary && parent.AsDictionary.TryGetValue(key, out value)
                ? value : null;
        }

        static void Migrate(Mod mod)
        {
            var dir = Directory.GetParent(mod.PersistentDataDirectory);
            string file = Path.Combine(dir.FullName, "modsettings.json");
            var current = ReadValues(file);
            if (File.Exists(file) && current == null) return;
            var old = ReadValues(Path.Combine(dir.Parent.FullName, "c170f061-282e-4e88-a9d5-d6be8bb960ca", "modsettings.json"));
            ModSettingsData data = null;
            foreach (string key in new[] { "SeasonPreview", "WeatherPreview", "Moonlight", "MoonlightStrength", "MoonlightTest", "DisableVanillaDistanceFog" })
            {
                bool fog = key == "DisableVanillaDistanceFog";
                bool moon = key.StartsWith("Moonlight", StringComparison.Ordinal);
                string section = fog ? "Rendering" : "Debug";
                if (Entry(Entry(current, section), key) != null) continue;
                var source = moon ? Entry(Entry(current, "DynamicSkies"), key)
                    : fog ? Entry(Entry(current, "Debug"), "DisableDistanceFog")
                    : Entry(Entry(current, "Preview"), key) ?? Entry(Entry(old, "Debug"), key);
                if (source == null || !source.IsString) continue;
                if (data == null)
                {
                    data = ModSettingsData.Make(mod);
                    data.LoadLocalValues();
                }
                data[section].Keys[key].TextValue = source.AsString;
            }
            if (data != null) data.Save();
        }

        static int preview;
        static HorizonWeatherPreview weatherPreview;
        static bool streaming, restore, worldStarted;
        static readonly Seasons[] seasons = { Seasons.Summer, Seasons.Spring, Seasons.Summer, Seasons.Fall, Seasons.Winter };

        internal static void ApplySettings(ModSettings settings)
        {
            var dfu = DaggerfallUnity.Instance;
            int weather = Mathf.Clamp(settings.GetValue<int>("Debug", "WeatherPreview"), 0, 7);
            if (weather != 0 && !weatherPreview)
                weatherPreview = dfu.gameObject.AddComponent<HorizonWeatherPreview>();
            if (weatherPreview)
                weatherPreview.Select(weather);
            int mode = Mathf.Clamp(settings.GetValue<int>("Debug", "SeasonPreview"), 0, seasons.Length - 1);
            if (preview == mode)
                return;
            preview = mode;
            restore = mode == 0;
            if (worldStarted && !streaming)
                RefreshPreview();
        }

        static void BeginStreaming() { streaming = true; }
        static void EndStreaming()
        {
            streaming = false;
            RefreshPreview();
        }

        static void RefreshPreview()
        {
            if ((preview == 0 && !restore) || !GameManager.HasInstance)
                return;
            var world = GameManager.Instance.StreamingWorld;
            if (!world || !world.PlayerTerrainTransform)
                return;
            var dfu = DaggerfallUnity.Instance;
            Seasons season = preview == 0 ? dfu.WorldTime.Now.SeasonValue : seasons[preview];
            int radius = world.TerrainDistance;
            for (int dx = -radius; dx <= radius; dx++)
            for (int dy = -radius; dy <= radius; dy++)
            {
                var obj = world.GetTerrainFromPixel(world.MapPixelX + dx, world.MapPixelY + dy);
                if (!obj || !obj.activeInHierarchy)
                    continue;
                var chunk = obj.GetComponent<DaggerfallTerrain>();
                if (!chunk || !chunk.TerrainMaterial)
                    continue;
                var climate = MapsFile.GetWorldClimateSettings(chunk.MapData.worldClimate);
                bool snow = season == Seasons.Winter && climate.ClimateType != DFLocation.ClimateBaseType.Desert;
                PreviewGround(chunk.TerrainMaterial, climate.GroundArchive + (snow ? 1 : 0));
                var batch = obj.GetComponentInChildren<DaggerfallBillboardBatch>();
                int archive = DaggerfallWorkshop.Utility.ClimateSwaps.GetNatureArchive(climate.NatureSet, season);
                if (batch && batch.TextureArchive != archive &&
                    (dfu.TerrainNature.GetType() == typeof(DefaultTerrainNature) ||
                     dfu.TerrainNature.GetType().FullName == "IliacLandsAndRoads.LandsTerrain+DenseForestNature"))
                {
                    batch.SetMaterial(archive);
                    dfu.TerrainNature.LayoutNature(chunk, batch, world.TerrainScale, Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy)));
                }
            }
            restore = false;
        }

        // Preserve the per-chunk tile map, including the road layout.
        static void PreviewGround(Material target, int archive)
        {
            var reader = DaggerfallUnity.Instance.MaterialReader;
            if (target.HasProperty(TileTexArrUniforms.TileTexArr))
            {
                var source = reader.GetTerrainTextureArrayMaterial(archive);
                if (!source || target.GetTexture(TileTexArrUniforms.TileTexArr) == source.GetTexture(TileTexArrUniforms.TileTexArr))
                    return;
                foreach (int id in new[] { TileTexArrUniforms.TileTexArr, TileTexArrUniforms.TileNormalMapTexArr,
                    TileTexArrUniforms.TileParallaxMapTexArr, TileTexArrUniforms.TileMetallicGlossMapTexArr })
                    target.SetTexture(id, source.GetTexture(id));
                foreach (string key in new[] { KeyWords.NormalMap, KeyWords.HeightMap, KeyWords.MetallicGlossMap })
                    if (source.IsKeywordEnabled(key)) target.EnableKeyword(key); else target.DisableKeyword(key);
            }
            else if (target.HasProperty(TileUniforms.TileAtlasTex))
            {
                var source = reader.GetTerrainTilesetMaterial(archive);
                if (source)
                    target.SetTexture(TileUniforms.TileAtlasTex, source.GetTexture(TileUniforms.TileAtlasTex));
            }
        }

        internal static bool? PreviewWinter { get { return preview == 0 ? (bool?)null : preview == 4; } }
    }
}

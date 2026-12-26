using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using DaggerfallWorkshop.Game.Utility;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace IliacHorizon.Editor
{
    public static class HorizonBuild
    {
        const string Manifest = "Assets/Game/Mods/IliacHorizon/IliacHorizon.dfmod.json";
        // Previous installation names are used only to retire duplicate bundles.
        const string LegacyName = "iliac horizon.dfmod";
        const string LandsManifest = "Assets/Game/Mods/IliacLandsAndRoads/IliacLandsAndRoads.dfmod.json";
        const string LandsLegacyName = "iliac lands & settlements.dfmod";
        const string Executable = "DaggerfallUnity.exe";
        const string ModsDirectory = "DaggerfallUnity_Data/StreamingAssets/Mods";
        const string InstallPreference = "IliacHorizon.GameDirectory";

        [MenuItem("DFU_Iliac Bay Enhancements/Horizon/Build Mod (Batch)")]
        public static void BuildMod()
        {
            BuildBundle();
        }

        [MenuItem("DFU_Iliac Bay Enhancements/Horizon/Build Mod & Deploy")]
        public static void BuildModAndDeploy()
        {
            string game = FindGame();
            if (string.IsNullOrEmpty(game))
                return;

            InstallAndLaunch(game, new KeyValuePair<string, string>(BuildBundle(), LegacyName));
        }

        [MenuItem("DFU_Iliac Bay Enhancements/Lands & Roads/Build Mod (Batch)")]
        public static void BuildLands()
        {
            BuildLandsBundle();
        }

        [MenuItem("DFU_Iliac Bay Enhancements/Lands & Roads/Build Mod & Deploy")]
        public static void BuildLandsAndDeploy()
        {
            string game = FindGame();
            if (!string.IsNullOrEmpty(game))
                InstallAndLaunch(game, new KeyValuePair<string, string>(BuildLandsBundle(), LandsLegacyName));
        }

        [MenuItem("DFU_Iliac Bay Enhancements/Build All Mods & Launch")]
        public static void BuildAllModsAndLaunch()
        {
            string game = FindGame();
            if (string.IsNullOrEmpty(game))
                return;

            string qolBundle = DFU_QoL.Editor.ModBuildPipeline.BuildBundle();
            if (qolBundle == null)
                return;

            string horizonBundle = BuildBundle();
            string landsBundle = BuildLandsBundle();
            InstallAndLaunch(game,
                new KeyValuePair<string, string>(qolBundle, "DFU_QoL.dfmod"),
                new KeyValuePair<string, string>(horizonBundle, LegacyName),
                new KeyValuePair<string, string>(landsBundle, LandsLegacyName));
        }

        static void InstallAndLaunch(string game, params KeyValuePair<string, string>[] packages)
        {
            string mods = Path.Combine(game, ModsDirectory);
            Directory.CreateDirectory(mods);
            foreach (var package in packages)
            {
                DFU_QoL.Editor.ModBuildPipeline.InstallBundle(package.Key, mods, package.Value);
                if (package.Value == LandsLegacyName)
                {
                    string previous = Path.Combine(mods, "iliac bay enhancements - lands & settlements.dfmod");
                    if (File.Exists(previous))
                        File.Move(previous, previous + "." + Guid.NewGuid().ToString("N") + ".bak");
                }
            }
            Debug.Log("[DFU Mods] Installed packages in " + mods);
            Process.Start(new ProcessStartInfo(Path.Combine(game, Executable)) { WorkingDirectory = game });
        }

        static string BuildBundle()
        {
            return BuildBundle(Manifest, "IliacHorizon");
        }

        static string BuildLandsBundle()
        {
            return BuildBundle(LandsManifest, "IliacLandsAndRoads");
        }

        static string BuildBundle(string manifestPath, string moduleName)
        {
            string project = Directory.GetParent(Application.dataPath).FullName;
            string output = Path.Combine(project, "Builds/StandaloneWindows/" + moduleName);
            var manifest = JsonUtility.FromJson<BuildManifest>(File.ReadAllText(Path.Combine(project, manifestPath)));
            if (manifest == null || string.IsNullOrWhiteSpace(manifest.ModTitle) || manifest.Files == null || manifest.Files.Length == 0)
                throw new InvalidDataException(moduleName + " manifest has no assets.");

            string bundleName = manifest.ModTitle.ToLowerInvariant() + ".dfmod";
            Directory.CreateDirectory(output);
            string staging = AssetDatabase.GUIDToAssetPath(
                AssetDatabase.CreateFolder("Assets", moduleName + "Build-" + Guid.NewGuid().ToString("N")));
            if (string.IsNullOrEmpty(staging))
                throw new IOException("Unable to create the staging folder for " + moduleName);

            try
            {
                var assets = new List<string> { manifestPath };
                var scripts = new List<string>();
                foreach (string asset in manifest.Files)
                {
                    if (!File.Exists(Path.Combine(project, asset)))
                        throw new FileNotFoundException("Missing mod asset.", asset);
                    if (Path.GetExtension(asset) == ".cs")
                        scripts.Add(asset);
                    else
                        assets.Add(asset);
                }

                // DFU loads .dll.bytes directly, bypassing its runtime C# compiler.
                string tempAssembly = Path.Combine(project, "Temp", Path.GetFileName(staging), moduleName + ".dll");
                string asmDirectory = Path.GetDirectoryName(tempAssembly);
                Directory.CreateDirectory(asmDirectory);
                try
                {
                    if (!ModAssemblyBuilder.Compile(tempAssembly, scripts.ToArray()))
                        throw new IOException(moduleName + " script compilation failed.");
                    string assemblyAsset = staging + "/" + moduleName + ".dll.bytes";
                    File.WriteAllBytes(Path.Combine(project, assemblyAsset), ReadReleaseAssembly(tempAssembly));
                    AssetDatabase.ImportAsset(assemblyAsset, ImportAssetOptions.ForceSynchronousImport);
                    if (!AssetDatabase.LoadAssetAtPath<TextAsset>(assemblyAsset))
                        throw new IOException("Could not import the compiled assembly for " + moduleName);
                    assets.Add(assemblyAsset);
                }
                finally
                {
                    foreach (string file in Directory.GetFiles(asmDirectory))
                        File.Delete(file);
                    Directory.Delete(asmDirectory);
                }

                var build = new AssetBundleBuild { assetBundleName = bundleName, assetNames = assets.ToArray() };
                var result = BuildPipeline.BuildAssetBundles(output, new[] { build },
                    BuildAssetBundleOptions.None, BuildTarget.StandaloneWindows64);
                string bundle = Path.Combine(output, bundleName);
                if (!result || Array.IndexOf(result.GetAllAssetBundles(), bundleName) < 0 ||
                    !File.Exists(bundle) || new FileInfo(bundle).Length == 0)
                    throw new IOException(moduleName + " asset bundle build failed.");

                Debug.Log("[" + moduleName + "] Built " + bundle);
                return bundle;
            }
            finally
            {
                AssetDatabase.DeleteAsset(staging);
            }
        }

        static string FindGame()
        {
            string configured = Environment.GetEnvironmentVariable("DFU_GAME_DIR");
            string remembered = EditorPrefs.GetString(InstallPreference);
            foreach (string candidate in new[] { configured, remembered })
            {
                if (IsGameDirectory(candidate))
                    return candidate;
            }

            string selected = EditorUtility.OpenFolderPanel("Select the Daggerfall Unity installation", "", "");
            if (string.IsNullOrEmpty(selected))
                return null;
            if (!IsGameDirectory(selected))
                throw new DirectoryNotFoundException("DaggerfallUnity.exe was not found in " + selected);

            EditorPrefs.SetString(InstallPreference, selected);
            return selected;
        }

        // Roslyn embeds an absolute PDB path even when only the DLL is shipped.
        static byte[] ReadReleaseAssembly(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            for (int i = 0; i + 24 < data.Length; i++)
            {
                if (data[i] != 'R' || data[i+1] != 'S' || data[i+2] != 'D' || data[i+3] != 'S')
                    continue;
                // CodeView RSDS signature, GUID and age precede the UTF-8 path.
                int start = i + 24;
                int end = Array.IndexOf(data, (byte)0, start);
                if (end <= start) continue;
                string pdb = System.Text.Encoding.UTF8.GetString(data, start, end - start);
                if (!pdb.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
                byte[] name = System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(pdb));
                Array.Clear(data, start, end - start);
                Array.Copy(name, 0, data, start, name.Length);
                break;
            }
            return data;
        }

        static bool IsGameDirectory(string path)
        {
            return !string.IsNullOrEmpty(path) && File.Exists(Path.Combine(path, Executable));
        }

        [Serializable]
        class BuildManifest
        {
#pragma warning disable 0649 // Filled by Unity's JSON deserializer.
            public string ModTitle;
            public string[] Files;
#pragma warning restore 0649
        }
    }
}

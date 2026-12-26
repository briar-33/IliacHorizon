using System.Collections.Generic;
using System.Reflection;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.UserInterface;
using DaggerfallWorkshop.Game.Utility.ModSupport;
using DaggerfallWorkshop.Game.Utility.ModSupport.ModSettings;
using UnityEngine;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game.Weather;

namespace IliacHorizon
{
    public sealed class CloudShadows : MonoBehaviour
    {
        const float Size = 4800f;
        Vector2 cookiePhase;
        int tileX,tileY;
        bool haveTile;

        // Follow DFU's floating origin without following the eye. Accumulate
        // tile steps in the current light frame so solar rotation does not
        // rotate the projection about a point hundreds of kilometres away.
        Vector2 GroundAnchor(StreamingWorld world,Matrix4x4 view)
        {
            if(!world || !world.PlayerTerrainTransform) return Vector2.zero;
            if(haveTile && (world.MapPixelX!=tileX || world.MapPixelY!=tileY))
            {
                const float size=DaggerfallConnect.Arena2.MapsFile.WorldMapTerrainDim*
                    MeshReader.GlobalScale;
                var step=new Vector3(world.MapPixelX-tileX,0,tileY-world.MapPixelY)*size;
                cookiePhase+=(Vector2)view.MultiplyVector(step)/Size;
                cookiePhase.x=Mathf.Repeat(cookiePhase.x,1);
                cookiePhase.y=Mathf.Repeat(cookiePhase.y,1);
            }
            tileX=world.MapPixelX;tileY=world.MapPixelY;haveTile=true;
            return (Vector2)view.MultiplyPoint3x4(world.PlayerTerrainTransform.position)/Size-cookiePhase;
        }
        internal float Strength, Boost, Scale = 1f, MoonStrength;
        Light moon;
        internal bool MoonTest;
        internal bool RotateStars;
        StarRotation stars;
        int lastMoonState = -1;
        Color scattered, ambientBefore, ambientApplied;
        bool ambientChanged;
        bool breeze, changedMotion;
        float breezeSpeed = 1f;
        double previousTime = -1;
        Vector2 drift;
        float oldSpeed, oldBlendSpeed;
        internal Vector3 WindDirection { get; private set; }
        Mod owner, skies;
        Material generator;
        Light sun;
        float originalSize;
        RenderTexture mask, coverageMap;
        static readonly string[] required = { "_CloudDirection", "_CloudSpeed",
            "_CloudBlendSpeed", "_CloudBlendScale", "_CloudBlendLB", "_CloudBlendUB" };
        Material checkedSky;
        bool compatible;
        readonly Layer lower = new Layer("_Cloud");
        readonly Layer upper = new Layer("_CloudTop");
        Camera adjustedCamera;
        Material adjustedSky;

        sealed class Layer
        {
            readonly string diffuse, normal, cutoff, maximum, bending, opacity;
            Vector2 originalScale, originalNormal, offset, normalOffset;
            float originalCutoff, originalMaximum;
            bool adjusted;

            public Layer(string prefix)
            {
                diffuse = prefix + "Diffuse";
                normal = prefix + "Normal";
                cutoff = prefix + "AlphaCutoff";
                maximum = prefix + "AlphaMax";
                bending = prefix + "Bending";
                opacity = prefix + "Opacity";
            }

            public Texture Read(Material sky, Material target, string slot, float scale, float boost, Vector2 motion)
            {
                Texture tex = sky.HasProperty(diffuse) ? sky.GetTexture(diffuse) : null;
                if (!tex || !sky.HasProperty(cutoff) || !sky.HasProperty(maximum))
                {
                    target.SetVector(slot, Vector4.zero);
                    return null;
                }
                originalScale = sky.GetTextureScale(diffuse);
                originalCutoff = sky.GetFloat(cutoff);
                originalMaximum = sky.GetFloat(maximum);
                offset = sky.GetTextureOffset(diffuse);
                adjusted = scale != 1f || boost != 0f || motion != Vector2.zero;
                if (adjusted)
                {
                    sky.SetTextureScale(diffuse, originalScale * scale);
                    sky.SetTextureOffset(diffuse, offset + motion);
                    if (sky.HasProperty(normal))
                    {
                        originalNormal = sky.GetTextureScale(normal);
                        normalOffset = sky.GetTextureOffset(normal);
                        sky.SetTextureOffset(normal, normalOffset + motion);
                        sky.SetTextureScale(normal, originalNormal * scale);
                    }
                    sky.SetFloat(cutoff, originalCutoff - boost);
                    sky.SetFloat(maximum, originalMaximum - boost);
                }
                Vector2 st = sky.GetTextureScale(diffuse), applied = sky.GetTextureOffset(diffuse);
                target.SetVector(slot + "UV", new Vector4(st.x, st.y, applied.x, applied.y));
                target.SetVector(slot, new Vector4(sky.GetFloat(cutoff), sky.GetFloat(maximum),
                    sky.HasProperty(bending) ? sky.GetFloat(bending) : 0.25f,
                    sky.HasProperty(opacity) ? sky.GetFloat(opacity) : 1f));
                return tex;
            }

            public void Restore(Material sky)
            {
                if (!adjusted) return;
                sky.SetTextureScale(diffuse, originalScale);
                sky.SetTextureOffset(diffuse, offset);
                if (sky.HasProperty(normal))
                {
                    sky.SetTextureScale(normal, originalNormal);
                    sky.SetTextureOffset(normal, normalOffset);
                }
                sky.SetFloat(cutoff, originalCutoff);
                sky.SetFloat(maximum, originalMaximum);
                adjusted = false;
            }
        }

        void OnEnable() { Camera.onPostRender += AfterRender; }
        void OnDisable()
        {
            Camera.onPostRender -= AfterRender;
            Release();
        }

        void AfterRender(Camera camera)
        {
            if (camera == adjustedCamera) RestoreSky();
        }

        void RestoreSky()
        {
            if (ambientChanged)
            {
                if (RenderSettings.ambientLight == ambientApplied)
                    RenderSettings.ambientLight = ambientBefore;
                ambientChanged = false;
            }
            if (adjustedSky)
            {
                if (stars != null) stars.Restore(adjustedSky);
                lower.Restore(adjustedSky);
                upper.Restore(adjustedSky);
                if (changedMotion)
                {
                    adjustedSky.SetFloat("_CloudSpeed", oldSpeed);
                    adjustedSky.SetFloat("_CloudBlendSpeed", oldBlendSpeed);
                }
            }
            changedMotion = false;
            adjustedSky = null;
            adjustedCamera = null;
        }
        bool Available { get { return generator && skies.Enabled && skies.IsReady; } }

        internal void Initialize(Mod mod)
        {
            owner = mod;
            skies = ModManager.Instance.GetMod("Dynamic Skies");
            if (skies == null || !skies.Enabled) return;
            var starShader = mod.GetAsset<Shader>("StarRotation.shader");
            if (starShader && starShader.isSupported) stars = new StarRotation(starShader);
            Shader shader = mod.GetAsset<Shader>("CloudMask.shader");
            if (shader && shader.isSupported) generator = new Material(shader);
        }

        // DFU 1.1.1 has no public API for conditional settings. Only touch our
        // own controls, leaving the saved preferences intact when unavailable.
        static readonly BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        static readonly FieldInfo modField = typeof(ModSettingsWindow).GetField("mod", flags);
        static readonly FieldInfo controlsField = typeof(ModSettingsWindow).GetField("uiControls", flags);
        static readonly FieldInfo settingsField = typeof(ModSettingsWindow).GetField("settings", flags);
        ModSettingsWindow lockedWindow;
        readonly Dictionary<Key, string> originals = new Dictionary<Key, string>();

        void Update()
        {
            if (Available || !DaggerfallUI.HasInstance || modField == null || controlsField == null || settingsField == null) return;
            var ui = DaggerfallUI.UIManager;
            var window = ui == null ? null : ui.TopWindow as ModSettingsWindow;
            if (window == null || !ReferenceEquals(modField.GetValue(window), owner)) return;
            var controls = controlsField.GetValue(window) as Dictionary<Key, BaseScreenComponent>;
            if (controls == null || controls.Count == 0) return;
            if (window != lockedWindow)
            {
                var settings = settingsField.GetValue(window) as ModSettingsData;
                if (settings == null) return;
                lockedWindow = window;
                window.OnClose += delegate
                {
                    if (lockedWindow != window) return;
                    lockedWindow = null;
                    originals.Clear();
                };
                originals.Clear();
                var dependent = new List<Key>();
                foreach (Key key in settings["DynamicSkies"].Keys) dependent.Add(key);
                foreach (string name in new[] { "Moonlight", "MoonlightStrength", "MoonlightTest" })
                    dependent.Add(settings["Debug"].Keys[name]);
                foreach (Key key in dependent)
                {
                    if (!controls.TryGetValue(key, out var control)) continue;
                    originals[key] = key.TextValue;
                    control.Enabled = false;
                    // DFU places the label immediately before its control on the same page.
                    var page = control.Parent as Panel;
                    if (page == null) continue;
                    for (int i = 1; i < page.Components.Count; i++)
                    {
                        if (page.Components[i] != control) continue;
                        var label = page.Components[i - 1] as TextLabel;
                        if (label != null)
                        {
                            label.TextColor = Color.gray;
                            label.ToolTipText = "Requires Dynamic Skies to be installed and enabled.";
                        }
                        break;
                    }
                }
            }

            // Reset and preset operations refresh even invisible controls.
            foreach (var item in originals)
            {
                if (item.Key.TextValue == item.Value) continue;
                item.Key.TextValue = item.Value;
                item.Key.OnRefreshWindow(controls[item.Key]);
            }
        }

        internal void Project(GameManager game, Camera camera, bool cloudy)
        {
            RestoreSky();
            var sky = RenderSettings.skybox;
            if (!Available || !sky) { Release(); return; }
            if (checkedSky != sky)
            {
                checkedSky = sky;
                compatible = true;
                foreach (string key in required) compatible &= sky.HasProperty(key);
            }
            if (!compatible) { Release(); return; }
            // Override only during this camera's render. Never write into preset files.
            adjustedSky = sky;
            adjustedCamera = camera;
            if (stars != null)
            {
                if (RotateStars) stars.Apply(sky, game.StreamingWorld.MapPixelY);
                else stars.Clear();
            }
            if (moon && moon.enabled)
            {
                ambientBefore = RenderSettings.ambientLight;
                RenderSettings.ambientLight = ambientBefore + scattered;
                ambientApplied = RenderSettings.ambientLight;
                ambientChanged = true;
            }
            float scale = cloudy ? Scale : 1f, boost = cloudy ? Boost : 0f;
            // Integrate UV displacement instead of multiplying the current wind
            // by time-of-day, which would jump on gusts, heading changes and midnight.
            Vector2 motion = Vector2.zero;
            if (breeze)
            {
                oldSpeed = sky.GetFloat("_CloudSpeed");
                oldBlendSpeed = sky.GetFloat("_CloudBlendSpeed");
                changedMotion = true;
                sky.SetFloat("_CloudSpeed", 0f);
                sky.SetFloat("_CloudBlendSpeed", 0f);
                motion = drift;
            }
            Texture texture = lower.Read(sky, generator, "_Lower", scale, boost, motion);
            Texture top = upper.Read(sky, generator, "_Upper", scale, boost, motion * 0.75f);
            if ((!texture && !top) || Strength <= 0f || DaggerfallUnity.Instance.WorldTime.Now.IsNight ||
                !DaggerfallUnity.Settings.ExteriorLightShadows || QualitySettings.shadows == ShadowQuality.Disable ||
                QualitySettings.shadowDistance <= 0f)
            {
                ReleaseMask();
                return;
            }
            if (!sun)
            {
                var manager = game.SunlightManager;
                if (!manager) { ReleaseMask(); return; }
                sun = manager.GetComponent<Light>();
            }
            if (!sun || !sun.isActiveAndEnabled || sun.type != LightType.Directional ||
                sun.shadows == LightShadows.None || sun.shadowStrength <= 0f ||
                (sun.cookie && sun.cookie != mask))
            {
                ReleaseMask();
                return;
            }
            bool first = !mask;
            if (first)
            {
                originalSize = sun.cookieSize;
                coverageMap = new RenderTexture(256, 256, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                {
                    useMipMap = true, autoGenerateMips = true,
                    name = "Iliac Horizon cloud coverage"
                };
                mask = new RenderTexture(256, 256, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                {
                    wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear,
                    name = "Iliac Bay Enhancements - Horizon cloud shadows"
                };
            }
            // Project the same light-space coordinates on the custom distant meshes.
            Matrix4x4 view = sun.transform.worldToLocalMatrix;
            Shader.SetGlobalMatrix("_IliacCloudView", view);
            Shader.SetGlobalFloat("_IliacCloudScale", 1f / Size);
            Vector2 anchor = GroundAnchor(game.StreamingWorld,view);
            generator.SetVector("_Anchor", new Vector4(anchor.x, anchor.y, 0, 0));
            generator.SetVector("_SunRay", -sun.transform.forward);
            generator.SetVector("_Right", sun.transform.right);
            generator.SetVector("_Up", sun.transform.up);
            generator.SetTexture("_TopTex", top ? top : Texture2D.blackTexture);
            var now = DaggerfallWorkshop.DaggerfallUnity.Instance.WorldTime.Now;
            float time = now.Hour * 3600 + now.Minute * 60 + now.Second;
            float angle = sky.GetFloat("_CloudDirection") * Mathf.Deg2Rad;
            generator.SetVector("_Wind", new Vector4(Mathf.Cos(angle) * time, Mathf.Sin(angle) * time,
                sky.GetFloat("_CloudSpeed"), sky.GetFloat("_CloudBlendSpeed")));
            generator.SetVector("_Blend", new Vector4(sky.GetFloat("_CloudBlendLB"), sky.GetFloat("_CloudBlendUB"),
                sky.GetFloat("_CloudBlendScale"), Strength));
            generator.SetFloat("_Fade", sky.HasProperty("_CloudFadeHeight") ? sky.GetFloat("_CloudFadeHeight") : 0f);
            var previous = RenderTexture.active;
            try
            {
                Graphics.Blit(texture ? texture : Texture2D.blackTexture, coverageMap, generator, 0);
                Graphics.Blit(coverageMap, mask, generator, 1);
            }
            finally { RenderTexture.active = previous; }
            if (sun.cookie != mask)
            {
                sun.cookieSize = Size;
                sun.cookie = mask;
                Debug.Log("[Iliac Bay Enhancements - Horizon] Cloud mask applied to sunlight and horizon. Strength=" + Strength);
            }
            Shader.SetGlobalTexture("_IliacCloudMask", mask);
        }

        internal void Release()
        {
            RestoreSky();
            if (stars != null) stars.Clear();
            ReleaseMask();
            DisableMoon();
        }

        void ReleaseMask()
        {
            if (!mask) return;
            if (sun && sun.cookie == mask)
            {
                sun.cookie = null;
                sun.cookieSize = originalSize;
            }
            Shader.SetGlobalFloat("_IliacCloudScale", 0f);
            Shader.SetGlobalTexture("_IliacCloudMask", Texture2D.whiteTexture);
            mask.Release();
            Destroy(mask);
            mask = null;
            coverageMap.Release();
            Destroy(coverageMap);
            coverageMap = null;
        }

        // Calendar-based wind survives midnight, fast travel and reloading.
        // Hash integer intervals so long-running games retain sub-hour precision.
        static float HeadingSample(int interval, uint seed)
        {
            unchecked
            {
                uint x = (uint)interval + seed;
                x = (x ^ (x >> 16)) * 0x7feb352du;
                x = (x ^ (x >> 15)) * 0x846ca68bu;
                return (x ^ (x >> 16)) / 4294967296f;
            }
        }

        static float WindBand(double interval, float span, uint seed)
        {
            int index = (int)interval;
            float t = Mathf.SmoothStep(0f, 1f, (float)(interval - index));
            float a = (HeadingSample(index, seed) - 0.5f) * span;
            float b = (HeadingSample(index + 1, seed) - 0.5f) * span;
            return Mathf.LerpAngle(a, b, t);
        }

        internal void UpdateBreeze(float strength)
        {
            var now = DaggerfallUnity.Instance.WorldTime.Now;
            double time = (double)now.ToSeconds() + (now.Second - (int)now.Second);
            double hours = time / 3600.0;
            float heading = WindBand(hours / 36.0 + 0.37, 360f, 411u)
                + WindBand(hours / 8.0 + 0.61, 20f, 971u)
                + WindBand(hours / 2.0 + 0.13, 3f, 5279u);
            float dt = (float)(time - previousTime);
            if (!breeze || dt < 0f || dt > 60f) dt = 0f;
            previousTime = time;
            breeze = true;
            breezeSpeed = Mathf.Lerp(breezeSpeed, strength, 1f - Mathf.Exp(-dt / 90f));
            float angle = heading * Mathf.Deg2Rad;
            WindDirection = new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle));
            // Sampling coordinates travel opposite the visible cloud features.
            drift -= new Vector2(WindDirection.x, WindDirection.z) * (dt * breezeSpeed * 0.0025f / 12f);
            drift.x %= 4f;
            drift.y %= 4f;
        }

        internal void StopBreeze()
        {
            breeze = false;
            previousTime = -1f;
        }

        static Vector3 Orbit(Material sky, string prefix, float time)
        {
            Vector3 angles = sky.GetVector(prefix + "OrbitAngle");
            float a = time * sky.GetFloat(prefix + "OrbitSpeed");
            float x = Mathf.Cos(a) * sky.GetFloat(prefix + "SemiMajAxis");
            float z = Mathf.Sin(a) * sky.GetFloat(prefix + "SemiMinAxis");
            // Dynamic Skies rotates its XZ ellipse around Z, Y, then X.
            Quaternion rotation = Quaternion.AngleAxis(angles.x, Vector3.right) *
                Quaternion.AngleAxis(angles.y, Vector3.up) *
                Quaternion.AngleAxis(angles.z, Vector3.forward);
            return rotation * Quaternion.AngleAxis(sky.GetFloat(prefix + "OrbitOffset"), Vector3.up) * new Vector3(x, 0, z).normalized;
        }

        static float Contribution(Vector3 direction, LunarPhases phase)
        {
            if ((int)phase <= 0 || direction.y <= 0f) return 0f;
            float lit = 0.5f - 0.5f * Mathf.Cos((int)phase * Mathf.PI / 4f);
            return lit * Mathf.SmoothStep(0f, 1f, direction.y * 4f);
        }

        internal void UpdateMoon(WeatherManager weather, Vector3 eye)
        {
            Material sky = RenderSettings.skybox;
            var now = DaggerfallUnity.Instance.WorldTime.Now;
            if (MoonStrength <= 0f || !now.IsNight || !weather || !weather.PlayerWeather)
            {
                lastMoonState = -1;
                DisableMoon();
                return;
            }
            if (!Available || !sky || !sky.HasProperty("_MoonOrbitAngle") || !sky.HasProperty("_SecundaOrbitAngle"))
            {
                if (lastMoonState != -2)
                    Debug.LogWarning("[Iliac Bay Enhancements - Horizon] Moonlight unavailable: Dynamic Skies or orbit data missing.");
                lastMoonState = -2;
                DisableMoon();
                return;
            }
            float time = sky.HasProperty("_WorldTime") ? sky.GetFloat("_WorldTime") : now.Hour * 3600f + now.Minute * 60f + now.Second;
            Vector3 m = Orbit(sky, "_Moon", time), s = Orbit(sky, "_Secunda", time);
            float a = Contribution(m, now.MassarLunarPhase);
            float b = 0.62f * Contribution(s, now.SecundaLunarPhase);
            float clear;
            switch (weather.PlayerWeather.WeatherType)
            {
                case WeatherType.Sunny: clear = 1f; break;
                case WeatherType.Cloudy: clear = 0.62f; break;
                case WeatherType.Overcast: clear = 0.23f; break;
                case WeatherType.Thunder: clear = 0.05f; break;
                default: clear = 0.14f; break;
            }
            float twilight = Mathf.SmoothStep(0f, 1f, (Mathf.Abs(time - 43200f) - 21600f) / 1800f);
            float power = (a + b) * clear * twilight * MoonStrength * 0.32f;
            if (MoonTest) power = MoonStrength * 0.48f;
            int state = (int)weather.PlayerWeather.WeatherType * 16 + (MoonTest ? 8 : 0) +
                (a > 0f ? 4 : 0) + (b > 0f ? 2 : 0) + (power >= 0.001f ? 1 : 0);
            if (state != lastMoonState)
            {
                Debug.LogFormat("[Iliac Bay Enhancements - Horizon] Moonlight test={0}, Masser={1} altitude={2:F1}, Secunda={3} altitude={4:F1}, weather={5}, power={6:F3}",
                    MoonTest, now.MassarLunarPhase, Mathf.Asin(Mathf.Clamp(m.y,-1f,1f)) * Mathf.Rad2Deg,
                    now.SecundaLunarPhase, Mathf.Asin(Mathf.Clamp(s.y,-1f,1f)) * Mathf.Rad2Deg, weather.PlayerWeather.WeatherType, power);
                lastMoonState = state;
            }
            if (power < 0.001f) { DisableMoon(); return; }
            Vector3 direction = MoonTest ? new Vector3(0.5f, 0.8f, 0.3f).normalized : (m * a + s * b).normalized;
            Color tint = Color.Lerp(new Color(1f, 0.81f, 0.74f), new Color(0.62f, 0.78f, 1f), MoonTest ? 0.7f : b / (a + b));
            scattered = tint * (0.32f * power);
            scattered.a = 0f;
            if (!moon)
            {
                // A directional light would move the skybox sun above the horizon.
                var obj = new GameObject("Iliac moonlight");
                obj.transform.SetParent(transform, false);
                moon = obj.AddComponent<Light>();
                moon.type = LightType.Point;
                moon.shadows = LightShadows.None;
                moon.range = 60000f;
                moon.renderMode = LightRenderMode.ForcePixel;
            }
            moon.transform.position = eye + direction * 20000f;
            moon.color = tint;
            moon.intensity = power * 3.8f;
            moon.enabled = true;
            // Match Unity's ForwardAdd light colour before distance falloff.
            Color direct=tint*moon.intensity;
            if(QualitySettings.activeColorSpace==ColorSpace.Linear)
                direct=UnityEngine.Rendering.GraphicsSettings.lightsUseLinearIntensity
                    ? tint.linear*moon.intensity : direct.linear;
            Shader.SetGlobalVector("_IliacTerrainMoon",direct);
            Shader.SetGlobalVector("_IliacMoonOffset",new Vector4(direction.x*20000f,
                direction.y*20000f,direction.z*20000f,1f/moon.range));
            float factor=MoonTest ? 0f : clear*twilight*MoonStrength*.32f;
            Shader.SetGlobalVector("_IliacMasser",MoonTest ? new Vector4(direction.x,direction.y,direction.z,power) : new Vector4(m.x,m.y,m.z,a*factor));
            Shader.SetGlobalVector("_IliacSecunda",new Vector4(s.x,s.y,s.z,b*factor));
            Shader.SetGlobalVector("_IliacMoonDirection", direction);
            Shader.SetGlobalColor("_IliacMoonColor", tint * power);
        }

        void DisableMoon()
        {
            if (!moon || !moon.enabled) return;
            moon.enabled = false;
            Shader.SetGlobalVector("_IliacTerrainMoon",Vector4.zero);
            Shader.SetGlobalColor("_IliacMoonColor", Color.black);
            Shader.SetGlobalVector("_IliacMasser",Vector4.zero);
            Shader.SetGlobalVector("_IliacSecunda",Vector4.zero);
        }

        void OnDestroy()
        {
            Release();
            if (stars != null) stars.Dispose();
            if (generator) Destroy(generator);
        }
    }
}

using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Utility;
using UnityEngine;

namespace IliacHorizon
{
    // Reproject only the star layer. Dynamic Skies still draws the atmosphere,
    // occludes stars with clouds and moons, and controls their twilight fade.
    internal sealed class StarRotation
    {
        const string Stars = "_StarTex";
        const string Mask = "_StarTwinkleTex";
        const string Noise = "_TwinkleTex";
        readonly Material projection;
        RenderTexture output;
        Texture source;
        Vector2 scale, offset;
        float bending, boost;
        bool applied;
        double lastTime = -1;
        int lastRow;

        internal StarRotation(Shader shader)
        {
            projection = new Material(shader);
        }

        static Vector4 Transform(Material sky, string key)
        {
            Vector2 s = sky.GetTextureScale(key), o = sky.GetTextureOffset(key);
            return new Vector4(s.x, s.y, o.x, o.y);
        }

        internal void Apply(Material sky, int row)
        {
            var now = DaggerfallUnity.Instance.WorldTime.Now;
            if ((now.Hour >= DaggerfallDateTime.DawnHour + 1 && now.Hour < DaggerfallDateTime.DuskHour - 1) ||
                !sky.HasProperty(Stars) || !sky.HasProperty("_StarBending") || !sky.HasProperty("_TwinkleBoost"))
            {
                Clear();
                return;
            }
            Texture current = sky.GetTexture(Stars);
            if (!current || current == output) return;
            double time = now.ToSeconds() + (double)(now.Second - (int)now.Second);
            scale = sky.GetTextureScale(Stars);
            offset = sky.GetTextureOffset(Stars);
            bending = sky.GetFloat("_StarBending");
            boost = sky.GetFloat("_TwinkleBoost");
            if (!output)
            {
                int size = Mathf.Min(2048, SystemInfo.maxTextureSize);
                output = new RenderTexture(size, size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                {
                    name = "Iliac night sky", wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear
                };
            }
            // Skip repeat renders while paused. At normal 12x speed this limits
            // the offscreen pass to 20 Hz, with no limit during time acceleration.
            if (source != current || !output.IsCreated() || row != lastRow ||
                time < lastTime || time - lastTime >= 0.6)
            {
                double day = time / DaggerfallDateTime.SecondsPerDay;
                double turns = day % 1.0 + (day % DaggerfallDateTime.DaysPerYear) / DaggerfallDateTime.DaysPerYear;
                float angle = (float)(turns * 2.0 * System.Math.PI);
                // DFU has no astronomical latitude. Approximate the bay's north-south
                // span using its map dimensions, with north along world +Z.
                float latitude = Mathf.Lerp(47f, 43f, row / (float)MapsFile.MaxMapPixelY) * Mathf.Deg2Rad;
                projection.SetVector("_Rotation", new Vector4(Mathf.Cos(angle), Mathf.Sin(angle),
                    Mathf.Cos(latitude), Mathf.Sin(latitude)));
                projection.SetVector("_StarsUV", Transform(sky, Stars));
                Texture mask = sky.HasProperty(Mask) ? sky.GetTexture(Mask) : null;
                Texture noise = sky.HasProperty(Noise) ? sky.GetTexture(Noise) : null;
                if (mask && noise && sky.HasProperty("_TwinkleSpeed"))
                {
                    projection.SetTexture("_Mask", mask);
                    projection.SetTexture("_Noise", noise);
                    projection.SetVector("_MaskUV", Transform(sky, Mask));
                    Vector4 noiseUV = Transform(sky, Noise);
                    noiseUV.z += (float)((time * sky.GetFloat("_TwinkleSpeed")) % 1.0);
                    projection.SetVector("_NoiseUV", noiseUV);
                    projection.SetFloat("_Boost", boost);
                }
                else projection.SetFloat("_Boost", 0f);
                var previous = RenderTexture.active;
                try { Graphics.Blit(current, output, projection); }
                finally { RenderTexture.active = previous; }
                lastTime = time;
                lastRow = row;
                source = current;
            }
            applied = true;
            sky.SetTexture(Stars, output);
            sky.SetTextureScale(Stars, Vector2.one * 0.5f);
            sky.SetTextureOffset(Stars, Vector2.one * 0.5f);
            sky.SetFloat("_StarBending", 1f);
            sky.SetFloat("_TwinkleBoost", 0f);
        }

        internal void Restore(Material sky)
        {
            if (!applied) return;
            applied = false;
            if (sky.GetTexture(Stars) != output) return;
            sky.SetTexture(Stars, source);
            sky.SetTextureScale(Stars, scale);
            sky.SetTextureOffset(Stars, offset);
            sky.SetFloat("_StarBending", bending);
            sky.SetFloat("_TwinkleBoost", boost);
        }

        internal void Clear()
        {
            if (!output) return;
            output.Release();
            Object.Destroy(output);
            output = null;
            source = null;
            lastTime = -1;
        }

        internal void Dispose()
        {
            Clear();
            Object.Destroy(projection);
        }
    }
}

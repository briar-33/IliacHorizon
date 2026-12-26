Shader "Hidden/IliacHorizon/CloudMask"
{
    Properties
    {
        _MainTex ("Lower clouds", 2D) = "white" {}
        _TopTex ("Upper clouds", 2D) = "black" {}
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            sampler2D _MainTex, _TopTex;
            float4 _Lower, _Upper, _LowerUV, _UpperUV, _Wind, _Blend;
            float3 _SunRay, _Right, _Up;
            float2 _Anchor;
            float _Fade;

            float coverage(sampler2D clouds, float4 layer, float4 st, float3 ray, float speed)
            {
                float2 uv = ray.xz * st.xy / max(0.01, ray.y + layer.z);
                float2 travel = _Wind.xy * speed;
                float primary = tex2D(clouds, uv + st.zw + travel * _Wind.z).r;
                float secondary = tex2D(clouds, uv * _Blend.z + st.zw - travel * _Wind.w + float2(.373,.47)).r;
                float fade = saturate((ray.y + 0.01) / max(0.01, _Fade + 0.01));
                float density = primary * fade - lerp(_Blend.x, _Blend.y, secondary * fade);
                return layer.w * smoothstep(layer.x, max(layer.x + 0.001, layer.y), density);
            }

            float shadeAt(float2 delta)
            {
                // Intersect a solar ray with horizontal cloud layers. A light-space
                // offset must be projected along sunlight before using sky XZ axes.
                float3 displacement = _Right * delta.x + _Up * delta.y;
                float elevation = max(0.08, _SunRay.y);
                displacement -= _SunRay * (displacement.y / elevation);
                float low = coverage(_MainTex, _Lower, _LowerUV,
                    normalize(_SunRay + displacement * (3.2 * elevation)), 1.0);
                float high = coverage(_TopTex, _Upper, _UpperUV,
                    normalize(_SunRay + displacement * (1.6 * elevation)), 0.75);
                return low + (1.0 - low) * high;
            }

            fixed4 frag(v2f_img i) : SV_Target
            {
                // Wrap the light cookie by cross-fading translated copies, never
                // reflecting the UV axes or switching to a second wind direction.
                float2 d = frac(i.uv - _Anchor) - 0.5;
                float2 other = d - sign(d);
                float2 w = 0.5 * smoothstep(0.32, 0.5, abs(d));
                float a = lerp(shadeAt(d), shadeAt(float2(other.x, d.y)), w.x);
                float b = lerp(shadeAt(float2(d.x, other.y)), shadeAt(other), w.x);
                return fixed4(1,1,1,saturate(lerp(a,b,w.y)));
            }
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            sampler2D _MainTex;
            float4 _Blend;
            fixed4 frag(v2f_img i) : SV_Target
            {
                // The last mip averages the projected cloud field entirely on the GPU.
                float mean = tex2Dlod(_MainTex, float4(0.5, 0.5, 0, 12)).a;
                float contrast = 1.0 - smoothstep(0.85, 0.98, mean);
                // Lift thin clouds without moving their edges or scaling the sky.
                // x + 4x(1-x)^6 is monotone, fixes 0 and 1 and leaves dense cover
                // nearly unchanged. Apply weather suppression and user strength last.
                float coverage = tex2D(_MainTex, i.uv).a;
                float clear = 1.0 - coverage;
                float clear2 = clear * clear;
                float shaped = coverage * (1.0 + 4.0 * clear2 * clear2 * clear2);
                float shade = shaped * contrast * _Blend.w;
                return fixed4(1,1,1,1.0 - shade);
            }
            ENDCG
        }
    }
}

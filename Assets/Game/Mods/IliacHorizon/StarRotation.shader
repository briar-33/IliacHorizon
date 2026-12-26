Shader "Hidden/IliacHorizon/StarRotation"
{
    Properties
    {
        _MainTex ("Stars", 2D) = "black" {}
        _Mask ("Twinkle mask", 2D) = "black" {}
        _Noise ("Twinkle noise", 2D) = "black" {}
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
            sampler2D _MainTex, _Mask, _Noise;
            float4 _Rotation, _StarsUV, _MaskUV, _NoiseUV;
            float _Boost;

            fixed4 frag(v2f_img i) : SV_Target
            {
                // Invert the skybox's stereographic projection at bending = 1.
                float2 p = i.uv * 2.0 - 1.0;
                float r2 = dot(p, p);
                float3 ray = float3(2.0*p.x, 1.0-r2, 2.0*p.y) / (1.0+r2);
                // Resolve the ray in east, equatorial up, celestial north axes.
                float north = dot(ray.yz, _Rotation.wz);
                float2 plane = float2(ray.x, ray.y*_Rotation.z - ray.z*_Rotation.w);
                // Inverse sidereal rotation. Eastern stars rise and western stars set.
                float2 uv = float2(dot(plane, _Rotation.xy),
                    plane.y*_Rotation.x - plane.x*_Rotation.y);
                // Equal-area polar chart keeps star density uniform across the dome.
                uv *= rsqrt(max(0.001, 2.0 * (1.0 + north)));
                half3 stars = tex2D(_MainTex, uv * _StarsUV.xy + _StarsUV.zw).rgb;
                half mask = tex2D(_Mask, uv * _MaskUV.xy + _MaskUV.zw).r;
                half noise = tex2D(_Noise, uv * _NoiseUV.xy + _NoiseUV.zw).r;
                return half4(saturate(stars - mask * noise * _Boost), 1.0);
            }
            ENDCG
        }
    }
}

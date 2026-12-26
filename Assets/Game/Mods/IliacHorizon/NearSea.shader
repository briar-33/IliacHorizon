Shader "IliacHorizon/NearSea"
{
    Properties
    {
        _SeaMask ("Water and shore distance", 2D) = "black" {}
        _HorizonFogColor ("Fog color", Color) = (0,0,0,1)
        _HorizonFogParameters ("Fog mode, start, end, density", Vector) = (0,0,0,0)
    }
    SubShader
    {
        Tags { "Queue" = "Geometry+5" "RenderType" = "Opaque" }
        Pass
        {
            Tags { "LightMode" = "ForwardBase" }
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            #include "Lighting.cginc"
            #include "SeaWaves.cginc"
            sampler2D _SeaMask;
            half4 _HorizonFogColor;
            float4 _HorizonFogParameters;
            struct Varyings
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float2 map : TEXCOORD1;
                float3 view : TEXCOORD2;
                half3 light : TEXCOORD3;
                half4 color : COLOR0;
                float2 cloud : TEXCOORD4;
            };
            Varyings vert(appdata_full v)
            {
                Varyings o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.texcoord.xy;
                o.map = v.texcoord1.xy;
                o.view = UnityObjectToViewPos(v.vertex);
                o.color = v.color;
                o.light = max(0.0, ShadeSH9(half4(0,1,0,1))) + _IliacMoonColor * saturate(_IliacMoonDirection.y);
                o.cloud = IliacCloudUV(mul(unity_ObjectToWorld, v.vertex).xyz);
                return o;
            }
            half4 frag(Varyings i) : SV_Target
            {
                float2 mask = tex2D(_SeaMask, i.uv).rg;
                clip(mask.r - 0.48);
                i.light += _LightColor0.rgb * saturate(normalize(_WorldSpaceLightPos0.xyz).y) * IliacSunlight(i.cloud);
                half3 color = IliacSea(i.color.rgb, i.map, length(i.view), mask.g * 52.0, i.light);
                color += IliacReflections(mul((float3x3)UNITY_MATRIX_I_V,-i.view), i.map, i.cloud, 0);
                float depth = length(i.view);
                float mode = _HorizonFogParameters.x;
                float visibility = 1.0;
                if (mode == 1.0)
                    visibility = saturate((_HorizonFogParameters.z - depth) /
                        max(0.001, _HorizonFogParameters.z - _HorizonFogParameters.y));
                else if (mode >= 2.0)
                {
                    float d = depth * _HorizonFogParameters.w;
                    visibility = exp(-(mode == 2.0 ? d : d * d));
                }
                return half4(lerp(_HorizonFogColor.rgb, color, visibility), 1.0);
            }
            ENDCG
        }
    }
}

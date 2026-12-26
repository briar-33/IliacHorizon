Shader "Hidden/IliacHorizon/SamplePalette"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            sampler2D _Atlas;
            float4 _Rects[4];
            float4 _GroundSample; // atlas dimension, last record, mip, enabled
            float4 frag(v2f_img i) : SV_Target
            {
                float x = i.uv.x * 4;
                if(_GroundSample.w>0)
                {
                    float2 grid=i.uv*float2(16,4);
                    float layer=floor(grid.x)+16*floor(grid.y);
                    float tile=min(layer,_GroundSample.y)*4;
                    float2 cell=float2(fmod(tile,_GroundSample.x),floor(tile/_GroundSample.x));
                    float2 p=(cell+.18+.64*frac(grid))/_GroundSample.x;
                    return tex2Dlod(_Atlas,float4(p,0,_GroundSample.z));
                }
                float4 rect = _Rects[(int)x];
                return tex2Dlod(_Atlas, float4(rect.xy + rect.zw * float2(frac(x), i.uv.y), 0, 0));
            }
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.5
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            UNITY_DECLARE_TEX2DARRAY(_Layers);
            float4 _GroundSample;
            float4 frag(v2f_img i) : SV_Target
            {
                float2 grid=i.uv*float2(16,4);
                float layer=floor(grid.x)+16*floor(grid.y);
                return UNITY_SAMPLE_TEX2DARRAY_LOD(_Layers,
                    float3(frac(grid),min(layer,_GroundSample.y)), _GroundSample.z);
            }
            ENDCG
        }
    }
}

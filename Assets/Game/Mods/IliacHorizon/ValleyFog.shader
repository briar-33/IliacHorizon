Shader "Hidden/IliacHorizon/ValleyFog"
{
    SubShader
    {
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            Blend SrcAlpha OneMinusSrcAlpha
            ColorMask RGB
            CGPROGRAM
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            sampler2D _MistField;
            float4 _MistOrigin, _MistParams;
            half3 _MistColor;
            float _MistCell;
            float3 fieldAt(float2 p)
            {
                float2 uv=p*_MistOrigin.w;
                return tex2Dlod(_MistField,float4(uv*(1-_MistParams.w)+.5*_MistParams.w,0,0)).xyz;
            }
            struct Varyings
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 ray : TEXCOORD1;
            };
            Varyings vert(uint id : SV_VertexID)
            {
                Varyings o;
                float2 clipXY=float2((id<<1)&2,id&2)*2-1;
                o.pos=float4(clipXY,0,1);
                float2 xy=clipXY*float2(1,_ProjectionParams.x);
                o.uv=xy*.5+.5;
                float3 ray=float3(xy.x/unity_CameraProjection._m00,xy.y/unity_CameraProjection._m11,-1);
                o.ray=mul((float3x3)UNITY_MATRIX_I_V,ray);
                return o;
            }
            half4 frag(Varyings i) : SV_Target
            {
                float depth=LinearEyeDepth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture,i.uv));
                float3 dir=normalize(i.ray);
                float3 eye=_WorldSpaceCameraPos-_MistOrigin.xyz;
                float extent=_MistParams.z/max(.1,length(dir.xz));
                float endDist=min(extent,depth*length(i.ray));
                float tau=0, prev=0;
                // Intersect fixed planes of the terrain grid. Both the field
                // and the integration boundaries stay put as the eye moves.
                float2 speed=abs(dir.xz);
                float2 stride=_MistCell/max(speed,1e-6);
                float2 phase=frac(eye.xz/_MistCell);
                float2 crossing=lerp(phase,1-phase,step(0,dir.xz))*stride;
                crossing=lerp(float2(1e8,1e8),crossing,step(1e-6,speed));
                float3 startField=fieldAt(eye.xz);
                // At most ceil(5.5*8*sqrt(2)) crossings and a partial cell.
                [loop] for(int k=0;k<64;k++)
                {
                    float edge=min(crossing.x,crossing.y);
                    float next=min(endDist,edge);
                    float stepLength=next-prev;
                    float mid=.5*(next+prev);
                    float3 endField=fieldAt(eye.xz+dir.xz*next);
                    float3 field=.5*(startField+endField);
                    float thickness=field.y*_MistParams.y;
                    float relativeRise=dir.y*stepLength-(endField.x-startField.x)
                        -.28*(endField.y-startField.y)*_MistParams.y;
                    startField=endField;
                    crossing+=stride*step(crossing,edge);
                    if(field.z<=0 || thickness<=0) { prev=next; if(next>=endDist) break; continue; }
                    // Average a bell profile (1-x^2)^2 over the ray segment.
                    float radius=max(1,.86*thickness);
                    float delta=(eye.y+dir.y*mid-field.x-.28*thickness)/radius;
                    float span=.5*abs(relativeRise)/radius;
                    float a=clamp(delta-span,-1,1), b=clamp(delta+span,-1,1);
                    float aa=a*a, ab=a*b, bb=b*b;
                    float mean=1-(2.0/3.0)*(aa+ab+bb)+.2*(aa*aa+aa*ab+aa*bb+ab*bb+bb*bb);
                    float average=mean*(b-a)/max(.0001,2*span);
                    float local=saturate(1-delta*delta);
                    float fraction=saturate(lerp(local*local,average,smoothstep(.001,.03,span)));
                    float fade=1-smoothstep(.66,1,mid/extent);
                    tau+=stepLength*fraction*field.z*fade*saturate(thickness*.22);
                    if(next>=endDist || tau*_MistParams.x>1300) break;
                    prev=next;
                }
                float opacity=1-exp(-tau*.0045*_MistParams.x);
                return half4(_MistColor,opacity*.85);
            }
            ENDCG
        }
    }
}

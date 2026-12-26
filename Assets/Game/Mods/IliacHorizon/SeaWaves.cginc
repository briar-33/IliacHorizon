#ifndef ILIAC_SEA_INCLUDED
#define ILIAC_SEA_INCLUDED

sampler2D _IliacCloudMask;
float4x4 _IliacCloudView;
float _IliacCloudScale;
float2 _IliacWind;
float4 _IliacWater;
float3 _IliacMoonDirection;
half3 _IliacMoonColor;

float2 IliacCloudUV(float3 world)
{
    return mul(_IliacCloudView, float4(world, 1)).xy * _IliacCloudScale + 0.5;
}

half IliacSunlight(float2 uv)
{
    if (_IliacCloudScale <= 0.0) return 1.0;
    return tex2D(_IliacCloudMask, uv).a;
}

float SeaNoise(float2 p)
{
    float2 cell = floor(p);
    float2 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    float4 h = frac(sin(dot(cell, float2(127.1, 311.7)) +
        float4(0.0, 127.1, 311.7, 438.8)) * 43758.5453);
    return lerp(lerp(h.x, h.y, f.x), lerp(h.z, h.w, f.x), f.y);
}

float4 _IliacMasser, _IliacSecunda;
float _IliacDirectSun;
float4 _IliacSunRay;
half3 _IliacSunTint;
float3 IliacSunDirection()
{
    return _IliacSunRay.w>0 ? _IliacSunRay.xyz : _WorldSpaceLightPos0.xyz*(1-_WorldSpaceLightPos0.w);
}
half3 IliacSunEnergy()
{
    return _IliacSunRay.w>0 ? _IliacSunTint*min(1.4,1.6*_IliacSunRay.w) : _LightColor0.rgb;
}

// A distribution of wave slopes broadens the reflection along the
// sightline at grazing angles. Small wavelets break up the bright path.
float IliacGlint(float3 eye,float3 source,float2 ripple,float roughness)
{
    float3 h=eye+source;
    float2 slope=h.xz/max(.06,h.y)-ripple;
    float d=dot(slope,slope)/(roughness*roughness);
    return smoothstep(.005,.09,source.y)*smoothstep(0,.035,eye.y)/((1+d)*(1+d));
}

half3 IliacReflections(float3 toEye,float2 map,float2 cloud,float river)
{
    float dist=max(.01,length(toEye));
    float3 eye=toEye/dist;
    float2 p=map*819.2;
    float t=(_Time.y+_IliacWind.x)*_IliacWater.y;
    float detail=1-smoothstep(80,2100,dist);
    float2 wave=float2(SeaNoise(p*.088+float2(-.18,.06)*t),
                       SeaNoise(p*.132+float2(.08,.14)*t))-.5;
    float rough=lerp(.128,.078,river)+.036*saturate(_IliacWind.y);
    wave*=rough*(.65+detail*2.7)*saturate(_IliacWater.x);
    float3 sun=IliacSunDirection();
    // A distant river occupies a fraction of a pixel. Integrate a wider
    // range of wave slopes as its fine ripples become unresolved.
    float distantRiver=river*smoothstep(800,4200,dist);
    half3 result=0;
    if(_IliacDirectSun>.5 && sun.y>0)
    {
        float core=IliacGlint(eye,sun,wave,rough+.034*distantRiver);
        // Long, broken path along the solar bearing at grazing angles.
        // A broad lobe covers unresolved waves well outside the mirror spot.
        float2 h=eye.xz+sun.xz;
        float along=dot(h,sun.xz)*rsqrt(max(.01,dot(sun.xz,sun.xz)));
        float across2=max(0,dot(h,h)-along*along);
        float spread=across2*36+along*along*5;
        float path=smoothstep(.002,.075,sun.y)*smoothstep(0,.009,eye.y)/
            ((1+spread)*(1+spread));
        float glitter=1+detail*.32*sin(dot(wave,float2(137,211)));
        result=IliacSunEnergy()*IliacSunlight(cloud)*
            (core*1.65+path*glitter*lerp(.83,1.58,river));
    }
    result+=half3(1,.79,.69)*(_IliacMasser.w*2.6*IliacGlint(eye,_IliacMasser.xyz,wave,rough));
    result+=half3(.66,.8,1)*(_IliacSecunda.w*2.6*IliacGlint(eye,_IliacSecunda.xyz,wave,rough));
    return result*lerp(1,.63,river);
}

half3 IliacSea(half3 tint, float2 map, float distanceToEye, float shoreDistance, half3 light)
{
    if (_IliacWater.x < 0.5) return tint * light;
    float2 p = map * 819.2;
    float t = (_Time.y + _IliacWind.x) * _IliacWater.y;
    float gust = SeaNoise(p * 0.013 + float2(t * 0.035, -t * 0.023));
    float phase = dot(p, float2(0.115, 0.061)) - t * 1.15 + gust * 5.2;
    // Distance decreases toward land. A positive time term moves crest lines shoreward.
    float incoming = sin(shoreDistance * 0.36 + t * 1.50 + gust * 1.25);
    float shoreWeight = 1.0 - smoothstep(13.0, 51.0, shoreDistance);
    float swell = lerp(sin(phase), incoming, shoreWeight);
    float ripple = sin(dot(p, float2(-0.49, 0.37)) - t * 2.2 + gust * 5.0);
    float detail = 1.0 - smoothstep(350.0, 2600.0, distanceToEye);
    float broad = sin(dot(p, float2(0.010, 0.009)) - t * 0.35 + gust * 2.6);
    float breakup = SeaNoise(p * 0.14 - float2(t * 0.13, t * 0.05));
    float whitecap = smoothstep(0.92 - 0.09 * _IliacWind.y, 1.0, swell) * smoothstep(0.67, 0.89, gust + 0.11 * _IliacWind.y) *
        smoothstep(0.38, 0.75, breakup) * detail;
    float shore = max(0.0, shoreDistance - 4.0);
    float breaker = incoming;
    float foam = smoothstep(0.70, 0.98, breaker) * smoothstep(0.27, 0.73, breakup) *
        (1.0 - smoothstep(5.0, 24.0, shore)) * detail;
    half3 base = tint * (1.0 + _IliacWater.y * (broad * 0.042 + detail * (swell * 0.06 + ripple * 0.04 * (1.0 - shoreWeight))));
    half3 lit = base * light;
    return lerp(lit, half3(0.56, 0.65, 0.67) * light,
        saturate(whitecap * 0.46 * _IliacWater.z + foam * 0.60 * _IliacWater.w));
}
// Both river renderers use the same horizontal lighting and linear palette.
// Keep the waves about a quarter of the size of ocean waves.
half3 IliacRiver(half3 tint, float2 map, float distanceToEye, float shoreDistance, float2 cloud)
{
    half3 light = max(0.0, ShadeSH9(half4(0,1,0,1))) + _IliacMoonColor * saturate(_IliacMoonDirection.y);
    light += _LightColor0.rgb * saturate(normalize(_WorldSpaceLightPos0.xyz).y) * IliacSunlight(cloud);
    half3 baseWater = half3(.21,.36,.48);
    #ifndef UNITY_COLORSPACE_GAMMA
        baseWater = GammaToLinearSpace(baseWater);
    #endif
    tint = lerp(baseWater, min(tint, baseWater*1.45), .32);
    half intensity = saturate(dot(light,half3(.25,.60,.15)));
    light = lerp(intensity.xxx, saturate(light), .28);
    return IliacSea(tint, map * 4.0, distanceToEye, shoreDistance * 4.0, light);
}
#endif

#ifndef ILIAC_CLIFF_STONE
#define ILIAC_CLIFF_STONE
// Continuous across terrain tiles and unaffected by floating origin shifts.
float CliffNoise(float2 p)
{
    float2 cell = floor(p);
    float2 t = frac(p);
    t = t*t*(3.0-2.0*t);
    float4 a = frac((cell.x + float4(0,1,0,1))*.1031);
    float4 b = frac((cell.y + float4(0,0,1,1))*.0973);
    float4 h = a*(b+33.33)+b*(a+19.19);
    float4 n = frac((a+h)*(b+h));
    return lerp(lerp(n.x,n.y,t.x),lerp(n.z,n.w,t.x),t.y);
}

half3 CliffStone(half3 rock, float2 map, float height, float fade)
{
    float2 q = float2(.8*map.x-.6*map.y,.6*map.x+.8*map.y);
    float mass = CliffNoise(q*5.0 + height*.002);
    float ledges = height*.042 + mass*2.7 + CliffNoise(q*18.0)*.62;
    float strata = CliffNoise(float2(ledges, q.y*7.0));
    float joints = abs(CliffNoise(q*31.0 + height*.004)-.5);
    float split = 1.0-smoothstep(.01,.105,joints);
    float tone = .86 + .47*(mass-.5) + fade*(.42*(strata-.5)-.24*split);
    return rock * tone * lerp(half3(.90,.95,1.02),half3(1.05,1.0,.95),mass);
}
#endif

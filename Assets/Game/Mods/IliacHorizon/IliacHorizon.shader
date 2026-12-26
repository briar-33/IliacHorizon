Shader "IliacHorizon/DistantTerrain"
{
    Properties
    {
        _HorizonCoastMask ("Coastline coverage", 2D) = "black" {}
        _HorizonSeaLevel ("Sea level relative to terrain origin", Float) = 0
        _HorizonCoastEnabled ("Use stock coastline", Float) = 0
        _HorizonCanopyMask ("Canopy and shadow coverage", 2D) = "black" {}
        _HorizonRoadMask ("Distant roads", 2D) = "black" {}
        _HorizonRoadBounds ("Road bounds", Vector) = (0,0,0,0)
        _HorizonSurfaceMask ("Ground coverage", 2D) = "black" {}
        _HorizonSurfaceBounds ("Coverage bounds", Vector) = (0, 0, 0, 0)
        _HorizonSeamBounds ("Native terrain bounds", Vector) = (0, 0, 0, 0)
        _HorizonHazeExtinction ("Clear air extinction", Float) = 0
        _HorizonFogColor ("Fog color", Color) = (0, 0, 0, 1)
        _HorizonFogParameters ("Fog mode, start, end, density", Vector) = (0, 0, 0, 0)
    }
    SubShader
    {
        Tags { "RenderType" = "Opaque" }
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

            sampler2D _HorizonCoastMask;
            float4 _HorizonCoastMask_TexelSize;
            float _HorizonCoastEnabled;
            float _HorizonSeaLevel;
            sampler2D _HorizonCanopyMask;
            sampler2D _HorizonRoadMask;
            half3 _HorizonPaving;
            float4 _HorizonRoadBounds;
            sampler2D _HorizonSurfaceMask;
            sampler2D _HorizonEdgeAlbedo;
            float4 _HorizonSurfaceBounds;
            float4 _HorizonSeamBounds;
            float _HorizonHazeExtinction;
            half4 _HorizonFogColor;
            float4 _IliacMoonOffset;
            half3 _IliacTerrainMoon;
            float4 _HorizonFogParameters;

            struct Varyings
            {
                float4 position : SV_POSITION;
                float2 mapPosition : TEXCOORD0;
                half4 grass : TEXCOORD1;
                half4 soil : TEXCOORD2;
                half4 rock : TEXCOORD3;
                float4 viewPosition : TEXCOORD4;
                half3 light : TEXCOORD5;
                float4 waterAndHeight : TEXCOORD6;
                float3 cloud : TEXCOORD7;
                half4 tree : TEXCOORD8;
                half4 tracks : TEXCOORD9;
            };

            Varyings vert(appdata_full v, float4 tracks : TEXCOORD4)
            {
                Varyings o;
                if (v.texcoord1.w < 0.0)
                {
                    float3 right = UNITY_MATRIX_V[0].xyz;
                    v.vertex.xyz += (right - float3(1,0,0)) * v.texcoord1.x;
                    v.normal = float3(0,1,0);
                }
                o.position = UnityObjectToClipPos(v.vertex);
                // Compress only the distant part of the depth range. Retain
                // real world positions for fog, lighting and texture sampling.
                float startDepth = _ProjectionParams.z * 0.8;
                if (o.position.w > startDepth)
                {
                    float d = o.position.w;
                    float ratio = saturate(log2(d / startDepth) / 12.0);
                    float depth = startDepth + (0.199 * _ProjectionParams.z) * ratio;
                    o.position.z = mul(UNITY_MATRIX_P, float4(0,0,-depth,1)).z * (d / depth);
                }
                o.mapPosition = v.texcoord.xy;
                o.grass = v.color;
                o.tree = half4(v.tangent.rgb, step(4.0, v.tangent.w));
                o.soil = v.texcoord1;
                o.tracks = tracks;
                o.rock = v.texcoord2;
                o.waterAndHeight = float4(v.texcoord3.rgb, v.vertex.y);
                float3 normal = normalize(lerp(UnityObjectToWorldNormal(v.normal), float3(0, 1, 0), v.color.a));
                float3 worldPosition = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.viewPosition = float4(worldPosition - _WorldSpaceCameraPos, -UnityObjectToViewPos(v.vertex).z);
                half diffuse = saturate(dot(normal, normalize(UnityWorldSpaceLightDir(worldPosition))));
                // Match the native point light at the seam. Beyond the near
                // tiles limit its apparent approach to avoid a remote hotspot.
                float3 offset = o.viewPosition.xyz;
                offset *= min(1.0, 4000.0 / max(1.0,length(offset)));
                float3 moon = (_IliacMoonOffset.xyz-offset)*_IliacMoonOffset.w;
                float r2 = max(.0001,dot(moon,moon));
                half3 landMoon = _IliacTerrainMoon*saturate(dot(normal,moon)*rsqrt(r2))/(1+25*r2);
                half3 waterMoon = _IliacMoonColor*saturate(dot(normal,_IliacMoonDirection));
                o.light = max(0.0, ShadeSH9(half4(normal, 1.0))) + lerp(landMoon,waterMoon,v.color.a);
                o.cloud = float3(IliacCloudUV(worldPosition), diffuse);
                return o;
            }

            #include "CliffStone.cginc"

            float GroundNoise(float2 p)
            {
                float2 cell = floor(p);
                float2 f = frac(p);
                f = f * f * (3.0 - 2.0 * f);
                // Mix both axes independently. A scalar cell index repeats along (31,-1).
                float4 x = frac((cell.x + float4(0,1,0,1)) * 0.1031);
                float4 y = frac((cell.y + float4(0,0,1,1)) * 0.0973);
                float4 mixXY = x * (y + 33.33) + y * (x + 19.19);
                float4 corners = frac((x + mixXY) * (y + mixXY));
                return lerp(lerp(corners.x, corners.y, f.x), lerp(corners.z, corners.w, f.x), f.y);
            }

            fixed4 frag(Varyings i) : SV_Target
            {
                i.light += _LightColor0.rgb * i.cloud.z * IliacSunlight(i.cloud.xy);
                float2 maskUv = (i.mapPosition - _HorizonSurfaceBounds.xy) * _HorizonSurfaceBounds.zw;
                float2 maskEdge = min(maskUv, 1.0 - maskUv);
                float maskBlend = smoothstep(0.0, 0.12, min(maskEdge.x, maskEdge.y));
                float2 p = i.mapPosition;
                float2 rotated = float2(0.8*p.x - 0.6*p.y, 0.6*p.x + 0.8*p.y);
                float farWeight = 0.90 * GroundNoise(rotated * 6.4) +
                    0.36 * GroundNoise(p * 13.17) + 0.144 * GroundNoise(rotated.yx * 26.53);
                // Fade subpixel patches toward their average coverage at grazing angles.
                float footprint = max(length(ddx(p)), length(ddy(p)));
                float filtered = smoothstep(0.035, 0.22, footprint);
                float3 measuredCover = tex2D(_HorizonSurfaceMask, maskUv).rgb;
                float2 coverage = measuredCover.rg;
                float farRock = smoothstep(0.86, 0.98, farWeight);
                float farGrass = smoothstep(0.46, 0.54, farWeight) * (1.0 - farRock);
                float2 farCover = lerp(float2(farGrass, farRock), float2(0.65, 0.22), filtered);
                float2 cover = lerp(farCover, coverage, maskBlend) * i.soil.a;
                float3 face = abs(cross(ddx(i.viewPosition.xyz), ddy(i.viewPosition.xyz)));
                float cliff = 1.0 - smoothstep(.47, .77, face.y / max(length(face), 1e-12));
                cover = lerp(cover, float2(0,1), cliff * saturate(i.soil.a));
                float grass = cover.x;
                float rock = cover.y;

                half3 surface = i.soil.rgb * saturate(1.0 - grass - rock) + i.grass.rgb * grass + i.rock.rgb * rock;
                float2 outside = max(_HorizonSeamBounds.xy - i.mapPosition, i.mapPosition - _HorizonSeamBounds.zw);
                // Project the live outer rows of ground tiles across the join.
                // Premultiplied samples keep missing tiles neutral. At corners
                // blend by distance to each side rather than selecting a diagonal.
                float2 edgeUV=saturate((p-_HorizonSeamBounds.xy)/(_HorizonSeamBounds.zw-_HorizonSeamBounds.xy));
                float4 westEast=tex2D(_HorizonEdgeAlbedo,float2(edgeUV.y,edgeUV.x<.5 ? .125 : .375));
                float4 northSouth=tex2D(_HorizonEdgeAlbedo,float2(edgeUV.x,edgeUV.y<.5 ? .625 : .875));
                float alongX=smoothstep(-.10,.10,outside.x-outside.y);
                float4 nativeGround=lerp(northSouth,westEast,alongX);
                float edgeWeight=(1-smoothstep(0,.52,max(outside.x,outside.y)))*saturate(i.soil.a);
                surface+=(nativeGround.rgb-nativeGround.a*surface)*edgeWeight;
                float exposed = cliff * saturate(i.soil.a);
                UNITY_BRANCH if (exposed > 0)
                    surface = lerp(surface, CliffStone(surface,p,i.waterAndHeight.w,
                        1.0-smoothstep(.009,.045,footprint)), exposed);
                // Nature is denser on grass than on dirt or stone, as in DFU's stock layout.
                float canopy = (0.20 + grass * 0.70 - rock * 0.15) * i.rock.a * i.soil.a;
                canopy *= 1.0 - exposed;
                float fromSeam = max(outside.x, outside.y);
                float dense=saturate(i.tracks.w);
                // Native placement favours grass. Keep the soil clearings
                // and rock outcrops visible through the dense forest layer.
                float closed=(.26+.65*grass-.20*rock)*(1-exposed)*i.soil.a;
                canopy=lerp(canopy*smoothstep(0,3.8,fromSeam),closed,dense);
                // The first rings also draw individual trees. Only fill the gaps
                // with a continuous canopy as those silhouettes fade out.
                float join = 1.0-smoothstep(0.0,3.0,fromSeam);
                float overhead = saturate(abs(i.viewPosition.y)/max(1.0,length(i.viewPosition.xyz)));
                float edgeCover = min(canopy,measuredCover.b*(.48+.38*grass)*(1-.55*overhead));
                canopy = lerp(canopy,edgeCover,join);
                float detail = (1.0 - smoothstep(0.5, 6.0, fromSeam)) *
                    (1.0 - smoothstep(8000.0, 18000.0, i.viewPosition.w));
                float4 layers=tex2D(_HorizonCanopyMask,rotated*2.4+.085*sin(p.yx*3.17));
                float2 crowns=lerp(layers.rg,layers.ba,dense);
                float stands = smoothstep(0.25, 0.75, GroundNoise(i.mapPosition * 1.7));
                half3 distantCover = surface * (1.0 - canopy * lerp(0.10, 0.45, stands));
                half3 shadowedSurface = surface * (1.0 - crowns.g * canopy * 0.65);
                half3 foliage = i.grass.rgb * lerp(0.40, 0.72, crowns.r);
                foliage = lerp(foliage, i.tree.rgb * lerp(0.55, 1.0, crowns.r), i.tree.a);
                // Keep foliage colour as the crowns merge into a single
                // silhouette instead of exposing bare ground at the next LOD.
                float fill=dense*(.18+.20*stands);
                // Preserve local grass hue when the average sprite colour
                // includes dark trunks. Retain the sampled canopy luminance.
                float3 luma=float3(.2126,.7152,.0722);
                float grassLight=dot(i.grass.rgb,luma);
                half3 leafHue=i.grass.rgb*min(2.0,dot(foliage,luma)/max(.001,grassLight));
                foliage=lerp(foliage,leafHue,.32*dense*grass);
                half3 detailedCover=lerp(shadowedSurface,foliage,lerp(crowns.r,1,fill)*canopy);
                distantCover=lerp(distantCover,foliage,canopy*dense*(.50+.32*stands));
                float2 coastUv = (i.mapPosition + float2(0.5, 1.5)) * _HorizonCoastMask_TexelSize.xy;
                float coast = tex2D(_HorizonCoastMask, coastUv).r;
                float coastEdge = clamp(fwidth(coast), 0.008, 0.055);
                float ocean = 1.0 - smoothstep(0.46 - coastEdge, 0.46 + coastEdge, coast);
                float coastBlend = _HorizonCoastEnabled * smoothstep(0.0, 2.0, fromSeam);
                // The coastline mask smooths the shape in plan view. Height still decides
                // whether the current fragment can be water, including within triangles.
                float aboveSea = i.waterAndHeight.w - _HorizonSeaLevel;
                float lowEnough = 1.0 - smoothstep(0.35, 1.8, aboveSea);
                float nativeSea = 1.0-smoothstep(.04,.24,aboveSea);
                float water = max(nativeSea,lerp(i.grass.a, ocean, coastBlend) * lowEnough);
                float crownDetail = max(detail, 0.68 * (1.0 - smoothstep(25000.0, 105000.0, i.viewPosition.w)));
                half3 albedo=lerp(distantCover,detailedCover,crownDetail);
                // Mip filtering mixes grass with brown soil at oblique angles.
                // Restore chroma before lighting, never on roads, water or fog.
                float retain=(1-join)*(1-smoothstep(2,15,fromSeam));
                float grey=dot(albedo,luma);
                float low=min(albedo.r,min(albedo.g,albedo.b));
                float recover=min((.10+.26*dense)*saturate(i.soil.a),.55*low/max(.001,grey-low));
                albedo+=(albedo-grey)*retain*recover;
                half3 ground = albedo * i.light;
                // Replace the shade lost when the native tree billboards end.
                float forestEdge = 1.0 - smoothstep(0.0, 12.0, fromSeam);
                ground *= 1.0 - saturate(i.rock.a * i.soil.a) * forestEdge * smoothstep(0,4,fromSeam) * (.04+.035*grass);
                float2 roadUV = (p - _HorizonRoadBounds.xy) * _HorizonRoadBounds.zw;
                float2 margin = min(roadUV, 1.0 - roadUV);
                float3 road = tex2D(_HorizonRoadMask, roadUV).rgb *
                    smoothstep(0.0, 0.105, min(margin.x, margin.y));

                // Match Lands' soil verge and record 54 wheel tracks. Preserve
                // fractional coverage once the road is smaller than a pixel.
                float verge=lerp(smoothstep(.08,.53,road.r),road.r,filtered);
                float rut=lerp(smoothstep(.32,.72,road.r),1,filtered);
                half3 lane=lerp(i.soil.rgb,i.tracks.rgb,.67*rut);
                ground = lerp(ground, lane * i.light, verge);
                half3 paving = _HorizonPaving * .84;
                ground = lerp(ground, paving * i.light, road.g * saturate(i.soil.a));
                float river = smoothstep(.04,.48,road.b)*(1-water);
                water = max(water, river);
                // WoD scenery is solid rock. Don't project roads or water onto its sides.
                float stoneFootprint = max(fwidth(i.rock.x), max(fwidth(i.rock.y), fwidth(i.rock.z)));
                UNITY_BRANCH if (i.soil.a > 1.5)
                {
                    // Relative coordinates give even distant peaks readable strata.
                    // Filter the narrow fissures before they become subpixel.
                    float3 local = i.rock.xyz;
                    float2 uv = local.xz + i.rock.w;
                    float grain = 1-smoothstep(.012,.065,stoneFootprint);
                    float warp = CliffNoise(uv*3.1 + local.y);
                    float fault = CliffNoise(uv*8 + float2(local.y,warp)*2);
                    float seam = abs(fault-.5);
                    float fissure = 1-smoothstep(.012,.11,seam);
                    float strata = CliffNoise(float2(local.y*18+warp*3+fault,uv.x*4+uv.y*3));
                    half3 stone = CliffStone(i.grass.rgb,uv*.62,local.y*860,grain);
                    float relief = 1.13 + .63*(warp-.5) + .43*(fault-.5)
                        + grain*(.45*(strata-.5)-.38*fissure);
                    ground=stone*relief*i.light;
                    water=0;
                    river=0;
                }
                if (i.soil.a < 0.0)
                {
                    // Negative soil alpha marks a tree. Keep a short trunk under the crown.
                    float x = abs(i.soil.y);
                    float y = i.soil.z;
                    float fullness=saturate(-i.soil.a-1);
                    float branch=sin(y*47);
                    float radius=y<.22 ? .095 : .71+.09*branch;
                    float oval=.45*sqrt(saturate(1-pow(abs((y-.61)/.39),2)));
                    radius=lerp(radius,y<.22 ? .055 : oval*(1+.085*branch),fullness);
                    clip(1-y);
                    clip(radius - x);
                    // The sampled crown is sunlit. Seen from above the native sprites
                    // expose more dark branches and gaps between leaves.
                    float shade = 1-join*fullness*(.16+.32*overhead);
                    ground = i.grass.rgb * i.light * (0.65 + y * 0.65 - x * 0.22)*shade;
                    water = 0.0;
                }
                if (water > 0.001)
                {
                    float shoreDistance = lerp(52.0, 0.0, smoothstep(0.18, 0.62, coast));
                    half3 sea;
                    // The near sea is horizontal even along a steep shore.
                    // Do not light offshore water with the terrain normals.
                    half3 seaLight=max(0.0,ShadeSH9(half4(0,1,0,1)))+_IliacMoonColor*saturate(_IliacMoonDirection.y);
                    seaLight+=_LightColor0.rgb*saturate(normalize(_WorldSpaceLightPos0.xyz).y)*IliacSunlight(i.cloud.xy);
                    if (river > .001)
                        sea = IliacRiver(i.waterAndHeight.rgb, i.mapPosition, length(i.viewPosition.xyz), road.b*13, i.cloud.xy);
                    else
                        sea = IliacSea(i.waterAndHeight.rgb, i.mapPosition, length(i.viewPosition.xyz), shoreDistance, seaLight);
                    sea += IliacReflections(-i.viewPosition.xyz,i.mapPosition,i.cloud.xy,river);
                    ground = lerp(ground, sea, water);
                }

                float distanceToCamera = length(i.viewPosition.xyz);
                float mode = _HorizonFogParameters.x;
                float visibility = 1.0;
                if (mode == 1.0)
                {
                    float start = _HorizonFogParameters.y;
                    float end = _HorizonFogParameters.z;
                    visibility = saturate((end - distanceToCamera) / max(end - start, 0.001));
                }
                else if (mode >= 2.0)
                {
                    float opticalDepth = distanceToCamera * _HorizonFogParameters.w;
                    visibility = exp(-(mode == 2.0 ? opticalDepth : opticalDepth * opticalDepth));
                }

                if (_HorizonHazeExtinction > 0.0)
                {
                    // Accumulate clear-air haze from the boundary of the
                    // native grid. A high camera must not add its entire
                    // altitude over the first few distant tiles.
                    float beyond=length(max(outside,0))*819.2;
                    float hazePath=lerp(beyond,distanceToCamera,smoothstep(4,32,fromSeam));
                    visibility*=exp(-hazePath*_HorizonHazeExtinction);
                }

                visibility *= 1.0 + .45 * river * (1.0 - visibility);
                return half4(lerp(_HorizonFogColor.rgb,ground,visibility),1.0);
            }
            ENDCG
        }
    }
}

using System.Collections.Generic;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using UnityEngine;

namespace IliacHorizon
{
    internal sealed class NearSea
    {
        const int TileDimension = MapsFile.WorldMapTileDim;
        const float TileSize = MapsFile.WorldMapTerrainDim * MeshReader.GlobalScale;
        const int ShoreSteps = 8;
        readonly Mesh mesh;
        readonly MeshRenderer renderer;
        readonly Material material;
        Texture2D mask;
        byte[] distance;
        Color32[] pixels;
        readonly List<Vector3> vertices=new List<Vector3>();
        readonly List<Vector2> uv=new List<Vector2>(),maps=new List<Vector2>();
        readonly List<Color> colors=new List<Color>();
        readonly List<int> indices=new List<int>();

        // DFU allocates a fresh sample array when promoting a terrain tile.
        // Weak keys let unloaded tiles and their masks expire together.
        sealed class Coverage
        {
            public float Scale,Sea;
            public byte[] Wet;
        }
        System.Runtime.CompilerServices.ConditionalWeakTable<float[,],Coverage> coverageCache =
            new System.Runtime.CompilerServices.ConditionalWeakTable<float[,],Coverage>();
        internal void Invalidate()
        {
            coverageCache=new System.Runtime.CompilerServices.ConditionalWeakTable<float[,],Coverage>();
        }

        internal NearSea(Transform parent, Shader shader)
        {
            var host = new GameObject("Near sea");
            host.transform.SetParent(parent, false);
            mesh = new Mesh { name = "Iliac Bay Enhancements - Horizon near sea" };
            mesh.MarkDynamic();
            host.AddComponent<MeshFilter>().sharedMesh = mesh;
            renderer = host.AddComponent<MeshRenderer>();
            material = new Material(shader);
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.enabled = false;
        }

        internal void Rebuild(StreamingWorld world, List<float> columns, List<float> rows, List<Vector3> waterColors)
        {
            int radius = world.TerrainDistance;
            int side = 2 * radius + 1;
            int size = side * TileDimension;
            mesh.Clear();
            if (size > SystemInfo.maxTextureSize)
                return;

            vertices.Clear();
            uv.Clear();
            maps.Clear();
            colors.Clear();
            indices.Clear();
            if(distance==null || distance.Length!=size*size) distance=new byte[size*size];
            else System.Array.Clear(distance,0,distance.Length);
            float sea = DaggerfallUnity.Instance.TerrainSampler.OceanElevation * world.TerrainScale + 0.18f;

            for (int z = 0; z < side; z++)
            for (int x = 0; x < side; x++)
            {
                int mx = world.MapPixelX + x - radius;
                int my = world.MapPixelY - z + radius;
                var tile = world.GetTerrainFromPixel(mx, my);
                var terrain = tile && tile.activeInHierarchy ? tile.GetComponent<DaggerfallTerrain>() : null;
                if (!terrain || terrain.TileMap == null || terrain.TileMap.Length != TileDimension * TileDimension)
                    continue;

                var heights=terrain.MapData.heightmapSamples;
                int last=heights==null ? 0 : heights.GetLength(0)-1;
                float vertical=DaggerfallUnity.Instance.TerrainSampler.MaxTerrainHeight*world.TerrainScale;
                Coverage tileMask;
                if(last<TileDimension || !coverageCache.TryGetValue(heights,out tileMask) ||
                    tileMask.Scale!=vertical || tileMask.Sea!=sea)
                {
                    tileMask=new Coverage { Scale=vertical,Sea=sea };
                    for(int j=0;j<TileDimension;j++)
                    for(int i=0;i<TileDimension;i++)
                    {
                        if(last>=TileDimension)
                        {
                            int a=i*last/TileDimension,b=j*last/TileDimension;
                            int c=(i+1)*last/TileDimension,d=(j+1)*last/TileDimension;
                            float value=(heights[b,a]+heights[d,a]+heights[b,c]+heights[d,c])*.25f;
                            if(value*vertical>sea+.015f) continue;
                        }
                        else if(terrain.TileMap[j*TileDimension+i].a>>2!=0) continue;
                        if(tileMask.Wet==null) tileMask.Wet=new byte[TileDimension*TileDimension];
                        tileMask.Wet[j*TileDimension+i]=ShoreSteps;
                    }
                    if(last>=TileDimension)
                    {
                        coverageCache.Remove(heights);
                        coverageCache.Add(heights,tileMask);
                    }
                }
                if(tileMask.Wet==null) continue;
                for(int j=0;j<TileDimension;j++)
                    System.Buffer.BlockCopy(tileMask.Wet,j*TileDimension,distance,
                        (z*TileDimension+j)*size+x*TileDimension,TileDimension);

                // Reuse the exact climate samples on both sides of each tile
                // and on the outer seam. Map Y runs opposite to local Z.
                int left=columns.BinarySearch(mx),right=columns.BinarySearch(mx+1);
                int top=rows.BinarySearch(my),bottom=rows.BinarySearch(my-1);
                if(left<0 || right<0 || top<0 || bottom<0) continue;
                int stride=right-left+1;
                for(int row=top;row>=bottom;row--)
                for(int col=left;col<=right;col++)
                {
                    float u=x+(columns[col]-mx),v=z+(my-rows[row]);
                    int first=vertices.Count;
                    vertices.Add(new Vector3((u-radius)*TileSize,sea,(v-radius)*TileSize));
                    uv.Add(new Vector2(u/side,v/side));
                    maps.Add(new Vector2(columns[col],rows[row]));
                    Vector3 tint=waterColors[row*columns.Count+col];
                    colors.Add(new Color(tint.x,tint.y,tint.z,1));
                    if(row==bottom || col==right) continue;
                    // Same diagonal as the corresponding distant terrain cell.
                    indices.Add(first); indices.Add(first+stride); indices.Add(first+stride+1);
                    indices.Add(first); indices.Add(first+stride+1); indices.Add(first+1);
                }
            }

            if (vertices.Count == 0)
                return;

            // Distance transform over the whole streamed area keeps the surf continuous across tile edges.
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int i = y * size + x;
                if(distance[i]==0) continue;
                if (x > 0) Reduce(distance, i, i - 1);
                if (y > 0) Reduce(distance, i, i - size);
            }
            for (int y = size - 1; y >= 0; y--)
            for (int x = size - 1; x >= 0; x--)
            {
                int i = y * size + x;
                if(distance[i]==0) continue;
                if (x + 1 < size) Reduce(distance, i, i + 1);
                if (y + 1 < size) Reduce(distance, i, i + size);
            }

            if(pixels==null || pixels.Length!=distance.Length) pixels=new Color32[distance.Length];
            for (int i=0;i<pixels.Length;i++)
            {
                int coverage=distance[i]>0 ? 255 : 0;
                if(distance[i]<=1 && i>=size && i<pixels.Length-size && i%size!=0 && i%size!=size-1)
                {
                    // Antialias the land boundary without filling islands.
                    int sum=coverage*4;
                    for(int row=-size;row<=size;row+=size)
                    for(int col=-1;col<=1;col++)
                        if((row!=0 || col!=0) && distance[i+row+col]>0)
                            sum+=row==0 || col==0 ? 510 : 255;
                    coverage=sum/16;
                }
                pixels[i]=new Color32((byte)coverage,(byte)(distance[i]*255/ShoreSteps),0,255);
            }

            if (!mask || mask.width != size)
            {
                Object.Destroy(mask);
                mask = new Texture2D(size, size, TextureFormat.RGBA32, false, true)
                {
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                };
            }
            mask.SetPixels32(pixels);
            mask.Apply(false);
            material.SetTexture("_SeaMask", mask);
            if(vertices.Count>65534) mesh.indexFormat=UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uv);
            mesh.SetUVs(1, maps);
            mesh.SetColors(colors);
            mesh.SetTriangles(indices, 0);
        }

        static void Reduce(byte[] distance, int target, int neighbor)
        {
            if (distance[target] > distance[neighbor] + 1)
                distance[target] = (byte)(distance[neighbor] + 1);
        }

        internal void SetOptions(Vector4 water) { material.SetVector("_IliacWater", water); }

        internal void SetVisible(bool visible, Vector3 origin)
        {
            renderer.transform.position = origin;
            renderer.enabled = visible && mesh.vertexCount > 0;
        }

        internal void SetFog(int colorId, Color color, int parametersId, Vector4 parameters)
        {
            material.SetColor(colorId, color);
            material.SetVector(parametersId, parameters);
        }

        internal void Dispose()
        {
            Object.Destroy(mask);
            Object.Destroy(mesh);
            Object.Destroy(material);
        }
    }
}

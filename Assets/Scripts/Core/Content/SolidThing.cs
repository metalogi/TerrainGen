using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;

namespace Sonoma.Core.Content
{
    // A trunk or a rock that can be walked into (Docs/M7_Content_Plan.md, M7g, H6): one of the shapes, and how it
    // stands on the ground its own chunk draws. Its third axis is X cross Up.
    public struct SolidThing
    {
        public float3 At;            // chunk-local
        public float  Size;
        public float3 X;
        public int    Shape;         // SolidShapes
        public float3 Up;

        public float3 Place(float3 p) => At + (X * p.x + Up * p.y + math.cross(X, Up) * p.z) * Size;

        // A rock as SonomaScatter.shader's Stand puts it, unmorphed. up is the surface's there.
        public static SolidThing Rock(in ScatterInstance i, in ScatterLayer layer, float3 up, int shape)
        {
            float3 ground = math.normalize(ScatterPlacement.UnpackNormal(i.FineNormal));
            float3 y      = math.normalize(math.lerp(up, ground, layer.Align));
            float3 east   = math.normalize(math.cross(math.abs(y.y) < 0.9f ? new float3(0f, 1f, 0f) : new float3(1f, 0f, 0f), y));
            math.sincos(i.Turn * 2f * math.PI, out float s, out float c);
            float  lean   = math.dot(y, ground);
            lean = math.sqrt(math.saturate(1f - lean * lean));
            return new SolidThing
            {
                At = i.Fine - ground * (i.Size * (layer.Sink + 0.4f * lean)), Size = i.Size, Up = y, X = east * c + math.cross(east, y) * s, Shape = shape,
            };
        }

        // A tree as SonomaPlaceTree puts it, unmorphed and in still air, which does not move its foot.
        public static SolidThing Tree(in ForestTile tile, in ForestTree tree, int shape)
        {
            math.sincos(tree.Turn * 2f * math.PI, out float s, out float c);
            return new SolidThing { At = tile.Local(tree.At), Size = tree.Size, Up = tile.Up, X = tile.East * c + tile.North * s, Shape = shape };
        }
    }

    // What a placement job found solid on its chunk.
    public struct SolidPlaced
    {
        public int    Count;
        public float3 Centre;        // of a chunk-local sphere round all of it
        public float  Radius;
    }

    // One mesh, among all of them in two arrays.
    public struct SolidShape
    {
        public int   FirstVertex, Vertices, FirstIndex, Indices;
        public float Reach;          // of its furthest corner from its foot
    }

    // What a ray hit, for a game to ask: which tree, or which rock.
    public struct SolidHit
    {
        public bool    IsTree;
        public int     Layer;        // a rock's, in ScatterSettings; -1 for a tree
        public int     Variant;      // the rock's mesh, or the tree's number in the tile, 0..63
        public double3 Position;     // of its foot, absolute
        public float3  Up;
        public float   Size;         // a rock's metres across, or how many times a tree is its mesh's size
    }

    // The jobs' share of it: which layers are solid, and from which depth. default is nothing solid.
    public struct SolidParams
    {
        public int   MinDepth;
        public float From;           // metres: nothing smaller is solid
        public bool  Enabled;
        public int   FirstTrunk;     // the shape of the tile's first tree, or -1
        int4 _rocksA, _rocksB;       // the shape of each layer's first variant, and one more: 0 for none

        public int  RocksOf(int layer) => (layer < 4 ? _rocksA[layer] : _rocksB[layer - 4]) - 1;
        public void SetRocks(int layer, int shape) { if (layer < 4) _rocksA[layer] = shape + 1; else _rocksB[layer - 4] = shape + 1; }
        public bool Carries(int depth) => Enabled && depth >= MinDepth;
    }

    // The meshes solid things are made of: each rock's simpler level, its corners joined up again, and each of the
    // tile's trunks as an eight-sided cone.
    public static class SolidShapes
    {
        public const int   Sides = 8;
        public const float BoulderFrom = 2f;       // metres: layers with larger rocks than this take a finer level
        public const float Buried = 0.5f;          // how far down a trunk goes, as it is drawn

        public static SolidParams Build(ScatterSettings settings, ForestTrunk[] trunks, int minDepth,
                                        List<float3> vertices, List<ushort> indices, List<SolidShape> shapes)
        {
            var p = new SolidParams { MinDepth = minDepth, From = settings.SolidFrom, FirstTrunk = -1 };
            for (int l = 0; l < settings.Layers.Length; l++)
            {
                var layer = settings.Layers[l];
                // A layer whose largest only just reaches the limit is stones.
                if (!(layer.SizeMax > settings.SolidFrom)) continue;
                p.SetRocks(l, shapes.Count);
                foreach (var v in layer.Variants)
                    Add(Rock(v.Lods[math.min(layer.SizeMax > BoulderFrom ? 1 : 2, v.Lods.Length - 1)], out var order), order, vertices, indices, shapes);
            }
            if (trunks != null)
            {
                p.FirstTrunk = shapes.Count;
                foreach (var t in trunks) Add(Trunk(t, out var order), order, vertices, indices, shapes);
            }
            p.Enabled = shapes.Count > 0;
            return p;
        }

        static void Add(List<float3> corners, List<ushort> order, List<float3> vertices, List<ushort> indices, List<SolidShape> shapes)
        {
            float reach = 0f;
            foreach (var c in corners) reach = math.max(reach, math.length(c));
            shapes.Add(new SolidShape { FirstVertex = vertices.Count, Vertices = corners.Count, FirstIndex = indices.Count, Indices = order.Count, Reach = reach });
            vertices.AddRange(corners);
            indices.AddRange(order);
        }

        // A drawn mesh has a corner for each normal; a solid one needs one for each place.
        static List<float3> Rock(Mesh mesh, out List<ushort> order)
        {
            var corners = new List<float3>();
            var known   = new Dictionary<Vector3, ushort>();
            var v       = mesh.vertices;
            order = new List<ushort>();
            foreach (int i in mesh.triangles)
            {
                if (!known.TryGetValue(v[i], out ushort at)) { known[v[i]] = at = (ushort)corners.Count; corners.Add(v[i]); }
                order.Add(at);
            }
            return corners;
        }

        static List<float3> Trunk(in ForestTrunk t, out List<ushort> order)
        {
            // As wide as the round trunk in the mean, which its corners stand a little outside.
            float round = math.PI / Sides / math.sin(math.PI / Sides), below = -Buried / t.Height;
            var corners = new List<float3>();
            var faces = new List<ushort>();
            for (int end = 0; end < 2; end++)
                for (int k = 0; k < Sides; k++)
                {
                    float at = end == 0 ? below : 1f;
                    math.sincos(2f * math.PI * k / Sides, out float s, out float c);
                    float2 p = math.lerp((float2)t.FootAt, (float2)t.TopAt, at) + new float2(c, s) * (round * math.lerp(t.Foot, t.Top, at));
                    corners.Add(new float3(p.x, at * t.Height, p.y));
                }
            void Triangle(int a, int b, int c) { faces.Add((ushort)a); faces.Add((ushort)b); faces.Add((ushort)c); }
            for (int k = 0; k < Sides; k++)
            {
                int next = (k + 1) % Sides;
                Triangle(k, k + Sides, next);
                Triangle(next, k + Sides, next + Sides);
                if (k > 0 && k < Sides - 1) Triangle(Sides, Sides + k + 1, Sides + k);     // the top; the foot is in the ground
            }
            order = faces;
            return corners;
        }

        // Everything solid on a chunk, from what its placement job put there.
        public static SolidPlaced Collect(in SolidParams p, in SurfaceDef surface, double3 anchor, NativeArray<SolidShape> shapes, NativeArray<ScatterLayer> layers,
                                          NativeArray<ScatterInstance> rocks, NativeArray<ScatterCullInstance> cull, int rockCount,
                                          NativeArray<ForestTile> tiles, NativeArray<ForestTree> trees, int tileCount, NativeArray<SolidThing> things)
        {
            int    n  = 0;
            float3 lo = float.MaxValue, hi = float.MinValue;
            for (int i = 0; i < rockCount; i++)
            {
                if (rocks[i].Size < p.From) continue;
                int layer = cull[i].LayerVariant >> 8, first = p.RocksOf(layer);
                if (first < 0) continue;
                float3 up = (float3)SurfaceCoordinates.Up(surface, anchor + (double3)rocks[i].Fine);
                things[n++] = SolidThing.Rock(rocks[i], layers[layer], up, first + (cull[i].LayerVariant & 255));
            }
            if (p.FirstTrunk >= 0)
                for (int t = 0; t < tileCount; t++)
                    for (int k = 0; k < ForestTile.Trees; k++)
                    {
                        var tree = trees[t * ForestTile.Trees + k];
                        if (tree.Stands) things[n++] = SolidThing.Tree(tiles[t], tree, p.FirstTrunk + k);
                    }
            for (int i = 0; i < n; i++)
            {
                float reach = shapes[things[i].Shape].Reach * things[i].Size;
                lo = math.min(lo, things[i].At - reach);
                hi = math.max(hi, things[i].At + reach);
            }
            return new SolidPlaced { Count = n, Centre = n > 0 ? 0.5f * (lo + hi) : 0f, Radius = n > 0 ? 0.5f * math.distance(lo, hi) : 0f };
        }
    }
}

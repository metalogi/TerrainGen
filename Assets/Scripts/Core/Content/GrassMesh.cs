using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Sonoma.Systems.Configuration;

namespace Sonoma.Core.Content
{
    // The tufts' meshes as GrassMaker writes them. A vertex's position is on the middle of its blade; its normal is the way
    // the blade faces, its first UV how far up the blade it is and which blade, and its second what is from the
    // middle to the blade's edge there, which the shader widens.
    public static class GrassMesh
    {
        public const int   Levels   = 3;
        public const float SwapFrom = 0.8f;     // a tuft changes level from this share of LodDistances on (SonomaGrassPlace.compute)

        // Throws, naming the settings, what cannot be drawn.
        public static void Check(GrassSettings s)
        {
            foreach (var kind in new[] { s.Grass, s.Undergrowth })
            {
                if (kind == null || kind.Length != Levels) throw new ArgumentException($"GrassSettings '{s.name}' needs {Levels} levels of grass and of undergrowth.");
                foreach (var m in kind)
                    if (m == null || !m.isReadable || !m.HasVertexAttribute(VertexAttribute.Normal) || !m.HasVertexAttribute(VertexAttribute.TexCoord1))
                        throw new ArgumentException($"GrassSettings '{s.name}': a mesh is missing, unreadable or not a tuft's (Tools > Sonoma > Make Grass).");
            }
            if (s.Cover == null || !s.Cover.IsWhole) throw new ArgumentException($"GrassSettings '{s.name}' has no cover table (Tools > Sonoma > Make Grass).");
            if (s.Material == null || s.Placer == null) throw new ArgumentException($"GrassSettings '{s.name}' has no material or no compute shader.");
            if (!(s.LodDistances.x > 0f && s.LodDistances.x < s.LodDistances.y)) throw new ArgumentException($"GrassSettings '{s.name}': the levels' distances must be positive and grow.");
            if (!(s.ThinFrom.x > 0f && s.ThinFrom.y > 0f) || !(s.Roots.x >= 0f && s.Roots.x <= 1f && s.Roots.y >= 0f && s.Roots.y <= 1f))
                throw new ArgumentException($"GrassSettings '{s.name}': blades must thin from past 0, and their feet be 0 to 1 as light as their tips.");
        }

        public static GrassCorner[] Corners(Mesh m)
        {
            Vector3[] p = m.vertices;
            var along = new List<Vector2>();
            var edge  = new List<Vector3>();
            m.GetUVs(0, along);
            m.GetUVs(1, edge);
            return Array.ConvertAll(m.triangles, i => new GrassCorner { Spine = p[i], Along = along[i].x, Edge = edge[i], Blade = along[i].y });
        }

        // How much further from its foot the wind can lay a corner: one that leans into it is swung over.
        public const float BendRoom = 1.25f;

        // The furthest a corner is from its tuft's foot, with blades as wide as they get at the end of the reach.
        public static float Tall(GrassSettings s)
        {
            float most = 0f;
            for (int kind = 0; kind < 2; kind++)
            {
                float widest = 1f / GrassPlacement.Kept(GrassPlacement.Share(s.Reach, s.ThinFrom[kind]));
                foreach (var m in kind == 0 ? s.Grass : s.Undergrowth)
                    foreach (var c in Corners(m)) most = math.max(most, math.length(c.Spine) + widest * math.length(c.Edge));
            }
            return most;
        }

        // How many of a tuft's blades are ever drawn at a level. Those left with distance are the first (GrassPlacement.Keep), and
        // by where a level starts the last may all have gone.
        public static int BladesAt(GrassSettings s, int kind, int level)
        {
            if (level == 0) return GrassPlacement.Blades;
            float share = GrassPlacement.Share(SwapFrom * s.LodDistances[level - 1], s.ThinFrom[kind]);
            return math.clamp((int)math.ceil(GrassPlacement.Blades * share * (1f + GrassPlacement.ThinBand)), 1, GrassPlacement.Blades);
        }

        // Every level of grass and then of undergrowth in one mesh, and a command for each. Without the blades that never show
        // there, which cost as much as those that do: corners are most of what grass costs.
        public static Mesh Combine(GrassSettings s, out GraphicsBuffer.IndirectDrawIndexedArgs[] args)
        {
            var spine = new List<Vector3>(); var side = new List<Vector3>(); var blade = new List<Vector2>(); var edge = new List<Vector3>();
            var uv0   = new List<Vector2>(); var uv1  = new List<Vector3>(); var indices = new List<int>();
            var commands = new List<GraphicsBuffer.IndirectDrawIndexedArgs>();
            for (int kind = 0; kind < 2; kind++)
                for (int level = 0; level < Levels; level++)
                {
                    var m = (kind == 0 ? s.Grass : s.Undergrowth)[level];
                    int first = spine.Count, from = indices.Count, blades = BladesAt(s, kind, level);
                    spine.AddRange(m.vertices);
                    side.AddRange(m.normals);
                    m.GetUVs(0, uv0);
                    m.GetUVs(1, uv1);
                    blade.AddRange(uv0);
                    edge.AddRange(uv1);
                    foreach (int i in m.triangles) if (uv0[i].y < blades - 0.5f) indices.Add(first + i);
                    commands.Add(new GraphicsBuffer.IndirectDrawIndexedArgs { indexCountPerInstance = (uint)(indices.Count - from), startIndex = (uint)from });
                }
            args = commands.ToArray();
            var mesh = new Mesh { name = "Grass", hideFlags = HideFlags.HideAndDontSave };
            mesh.SetVertices(spine);
            mesh.SetNormals(side);
            mesh.SetUVs(0, blade);
            mesh.SetUVs(1, edge);
            mesh.SetIndices(indices, MeshTopology.Triangles, 0, false);
            mesh.UploadMeshData(false);
            return mesh;
        }
    }
}

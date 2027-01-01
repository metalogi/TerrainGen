using System.IO;
using UnityEditor;
using UnityEngine;
using Sonoma.Core.Content;
using Sonoma.Systems.Configuration;

namespace Sonoma.Editor
{
    // Tools > Sonoma > Bake Forest Canopy: the canopy table of every ForestSettings, and its trunks (ForestCanopy, ForestTrunk,
    // Docs/M7_Content_Plan.md, M7e, F5), written beside its tile. Bake again after changing the tile, the
    // sizes or how trees are placed; ForestTests fails until it is.
    public static class ForestCanopyBaker
    {
        [MenuItem("Tools/Sonoma/Bake Forest Canopy")]
        public static void Bake()
        {
            foreach (string guid in AssetDatabase.FindAssets("t:ForestSettings"))
            {
                var s = AssetDatabase.LoadAssetAtPath<ForestSettings>(AssetDatabase.GUIDToAssetPath(guid));
                if (s.Levels == null || s.Levels.Length == 0) { Debug.LogError($"[ForestCanopyBaker] '{s.name}' has no tile.", s); continue; }
                var watch = System.Diagnostics.Stopwatch.StartNew();
                int last  = s.Levels.Length - 1;
                ForestMesh.Corners(s.Levels, out var corners, out var first);
                var widen  = ForestCanopy.Widening(corners, first, s.SizeMin, s.SizeMax);
                var values = ForestCanopy.Bake(corners[0], first[0], corners[last], first[last], s.SizeMin, s.SizeMax, widen[last]);

                var  table = s.Canopy;
                bool made  = table == null;
                if (made) table = ScriptableObject.CreateInstance<ForestCanopyTable>();
                table.Values = System.Array.ConvertAll(values, v => (Vector3)v);
                table.Widen  = widen;
                table.Trunks = ForestTrunk.Measure(corners[0], first[0]);
                table.Baked  = ForestCanopy.Hash(corners, first, s.SizeMin, s.SizeMax);
                if (made)
                {
                    AssetDatabase.CreateAsset(table, Path.ChangeExtension(AssetDatabase.GetAssetPath(s.Levels[last]), null) + "Canopy.asset");
                    s.Canopy = table;
                    EditorUtility.SetDirty(s);
                }
                EditorUtility.SetDirty(table);
                AssetDatabase.SaveAssetIfDirty(table);
                AssetDatabase.SaveAssetIfDirty(s);
                Debug.Log($"[ForestCanopyBaker] {AssetDatabase.GetAssetPath(table)}: a full forest hides {ForestCanopyAt(table, 1f, 1f):P0} of its ground " +
                          $"from overhead, the levels widened by {string.Join(", ", System.Array.ConvertAll(widen, w => w.ToString("P1")))}, " +
                          $"its trunks {System.Linq.Enumerable.Min(table.Trunks, t => t.Foot):F2}-{System.Linq.Enumerable.Max(table.Trunks, t => t.Foot):F2} m in radius, " +
                          $"{watch.ElapsedMilliseconds} ms.", table);
            }
        }

        static float ForestCanopyAt(ForestCanopyTable table, float density, float sine)
        {
            using var t = table.ToNative(Unity.Collections.Allocator.Temp);
            return ForestCanopy.Look(t, density, sine).x;
        }
    }
}

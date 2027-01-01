using UnityEditor;
using UnityEngine;
using Unity.Collections;
using Unity.Mathematics;
using Sonoma.Core.Content;
using Sonoma.Core.Generation;
using Sonoma.Systems.Configuration;

// The grass's inspector: its fields, and under them the soil that each biome gets between its plants, which nobody sets
// (Docs/M7_Content_Plan.md, M7g, H4). A plant colour that no soil makes up for is refused, here and by the terrain.
[CustomEditor(typeof(GrassSettings))]
class GrassSettingsEditor : Editor
{
    public override void OnInspectorGUI()
    {
        DrawDefaultInspector();
        var s = (GrassSettings)target;
        if (s.Cover == null || !s.Cover.IsWhole)
        {
            EditorGUILayout.HelpBox("There is no cover table yet: Tools > Sonoma > Make Grass.", MessageType.Warning);
            return;
        }
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("The biome's colour, its plants, and the soil between them", EditorStyles.boldLabel);
        using var table = s.Cover.ToNative(Allocator.Temp);
        // The cover's part in it is the shade that forest is to grass: the scenes' own.
        var p = new GrassParams { ShoreClear = 0f, ShoreFull = 1f, SlopeStart = 1f, SlopeEnd = 2f, CliffStart = 1f, CliffEnd = 2f, UnderOpen = s.UndergrowthInTheOpen, UnderWet = s.UndergrowthInTheWet };
        var cover = AssetDatabase.LoadAssetAtPath<CoverSettings>("Assets/Settings/Cover.asset");
        if (cover != null) p.ForestShade = cover.ForestShade;
        foreach (var plants in s.Biomes)
        {
            if (plants == null || plants.Biome == null) continue;
            var    biome = GrassSettings.ToBiome(plants);
            float3 color = GrassSettings.Linear(plants.Biome.Color);
            bool   there = TerrainGrass.SoilExists(table, biome, plants.Biome.Grass, color, s.Roots, p, out float3 worst);
            float4 seen  = GrassCover.Seen(table, TerrainGrass.MeadowOf(biome, plants.Biome.Grass, 0f, 0f, p), 1f, s.Roots);
            float3 soil  = GrassCover.Soil(table, TerrainGrass.MeadowOf(biome, plants.Biome.Grass, 0f, 0f, p), color, s.Roots);
            var row = EditorGUILayout.GetControlRect();
            row = EditorGUI.PrefixLabel(row, new GUIContent($"{plants.Biome.name}, {seen.w:P0} hidden"));
            row.width /= 3f;
            foreach (float3 c in new[] { color, seen.xyz, soil })
            {
                EditorGUI.DrawRect(new Rect(row.x + 1f, row.y + 1f, row.width - 2f, row.height - 2f), Shown(c));
                row.x += row.width;
            }
            if (!there)
                EditorGUILayout.HelpBox($"{plants.Biome.name}: with these plants the soil would have to be ({worst.x:F2}, {worst.y:F2}, {worst.z:F2}), linear, somewhere in it. " +
                                        "Bring the plants' colours nearer the biome's.", MessageType.Error);
        }
    }

    static Color Shown(float3 c)
    {
        var o = new Color(math.saturate(c.x), math.saturate(c.y), math.saturate(c.z), 1f);
        return QualitySettings.activeColorSpace == ColorSpace.Linear ? o.gamma : o;
    }
}

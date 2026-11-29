using UnityEngine;
using Sonoma.Core.Surface;

/// Draws TerrainDebugOverlay, and is enabled only while it is shown (M6b, step 2), so a hidden
/// overlay runs no IMGUI pass. The text is the overlay's, rebuilt a few times a second; the
/// controls call back into it.
public class TerrainDebugOverlayGui : MonoBehaviour
{
    public TerrainDebugOverlay Overlay;

    const float Width = 360f;
    GUIStyle _text;

    void OnGUI()
    {
        if (Overlay == null) return;
        if (_text == null)
            _text = new GUIStyle(GUI.skin.label)
            {
                font = Font.CreateDynamicFontFromOSFont(new[] { "Consolas", "Courier New" }, 13),
                fontSize = 13,
                normal = { textColor = Color.white },
            };

        float x = Screen.width - Width - 10f;
        float textHeight = 8f + Overlay.Lines * 17f;
        GUI.Box(new Rect(x, 10f, Width, textHeight + 150f), GUIContent.none);
        GUI.Label(new Rect(x + 8f, 14f, Width - 16f, textHeight), Overlay.Text, _text);

        GUILayout.BeginArea(new Rect(x + 8f, 14f + textHeight, Width - 16f, 140f));
        GUILayout.BeginHorizontal();
        var terrain = Overlay.Terrain;
        bool frozen = terrain != null && terrain.FreezeLod;
        if (GUILayout.Button(frozen ? "Thaw LOD (F5)" : "Freeze LOD (F5)")) Overlay.ToggleFreeze();
        if (GUILayout.Button("Rebuild chunks")) Overlay.Rebuild(false);
        if (GUILayout.Button("Rebuild all"))    Overlay.Rebuild(true);
        GUILayout.EndHorizontal();

        var type = terrain != null && terrain.IsBuilt ? terrain.Surface.Type : SurfaceType.CubeSphere;
        GUILayout.BeginHorizontal();
        GUILayout.Label(SurfaceCoordinates.FirstName(type), GUILayout.Width(70f));
        Overlay.JumpA = GUILayout.TextField(Overlay.JumpA, GUILayout.Width(90f));
        GUILayout.Label(SurfaceCoordinates.SecondName(type), GUILayout.Width(70f));
        Overlay.JumpB = GUILayout.TextField(Overlay.JumpB, GUILayout.Width(90f));
        GUILayout.EndHorizontal();
        GUILayout.BeginHorizontal();
        GUILayout.Label("Height", GUILayout.Width(70f));
        Overlay.JumpHeight = GUILayout.TextField(Overlay.JumpHeight, GUILayout.Width(90f));
        if (GUILayout.Button("Jump")) Overlay.Jump();
        if (GUILayout.Button("Here")) Overlay.TakeCameraCoordinates();
        GUILayout.EndHorizontal();
        if (Overlay.JumpError.Length > 0) GUILayout.Label(Overlay.JumpError);
        GUILayout.EndArea();
    }
}

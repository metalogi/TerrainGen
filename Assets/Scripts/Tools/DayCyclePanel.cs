using System.Globalization;
using UnityEngine;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Rendering;

/// The time of day, bottom centre, with its controls: rewind, pause, play, fast forward, and how
/// long a day lasts. TopologyFlyCamera adds it at Start and enables it only while it is shown (F7) in
/// a world that has days, because Unity runs an IMGUI pass a frame for every enabled component with
/// an OnGUI.
///
/// A period set here lasts for the session: the scene's own is its TerrainSettings' DayLengthMinutes.
public class DayCyclePanel : MonoBehaviour
{
    public TerrainRoot Terrain;

    const float  Width = 400f, Height = 66f;
    const string Field = "DayCyclePeriod";

    GUIStyle _time;
    string   _clock = "", _typed = "";
    int      _minute = -1;

    // A text field left focused would keep the fly camera from moving.
    void OnDisable() => GUIUtility.keyboardControl = 0;

    void OnGUI()
    {
        DayCycle day = Terrain != null ? Terrain.Day : null;
        if (day == null) return;
        if (_time == null) _time = new GUIStyle(GUI.skin.label) { fontSize = 16, fontStyle = FontStyle.Bold };
        if (day.MinuteOfDay != _minute)
        {
            _minute = day.MinuteOfDay;
            _clock  = DayCycle.Clock(_minute);
        }

        var  box     = new Rect((Screen.width - Width) * 0.5f, Screen.height - Height - 10f, Width, Height);
        var  e       = Event.current;
        bool editing = GUI.GetNameOfFocusedControl() == Field;
        bool enter   = editing && e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter);
        // Escape, or a click anywhere else, gives the keyboard back to the fly camera.
        if (editing && ((e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) ||
                        (e.type == EventType.MouseDown && !box.Contains(e.mousePosition))))
            GUIUtility.keyboardControl = 0;
        else if (!editing)
            _typed = (day.Period / 60.0).ToString("0.###", CultureInfo.InvariantCulture);

        GUI.Box(box, GUIContent.none);
        GUILayout.BeginArea(new Rect(box.x + 8f, box.y + 6f, box.width - 16f, box.height - 10f));
        GUILayout.BeginHorizontal();
        GUILayout.Label(_clock, _time, GUILayout.Width(100f));
        GUILayout.Label(day.Paused ? "Paused" : "Speed x" + day.Speed.ToString("0.#", CultureInfo.InvariantCulture));
        GUILayout.FlexibleSpace();
        GUILayout.Label("F7 hides");
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        if (GUILayout.Button("<<",    GUILayout.Width(40f))) day.Rewind();
        if (GUILayout.Button("Pause", GUILayout.Width(55f))) day.Pause();
        if (GUILayout.Button("Play",  GUILayout.Width(55f))) day.Play();
        if (GUILayout.Button(">>",    GUILayout.Width(40f))) day.FastForward();
        GUILayout.FlexibleSpace();
        GUILayout.Label("Day");
        GUI.SetNextControlName(Field);
        _typed = GUILayout.TextField(_typed, 8, GUILayout.Width(55f));
        GUILayout.Label("min");
        if (GUILayout.Button("Set") || enter)
        {
            // What is not a period is dropped, and the field shows the day's again.
            if (double.TryParse(_typed, NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes))
                day.TrySetPeriod(minutes * 60.0);
            GUIUtility.keyboardControl = 0;
        }
        GUILayout.EndHorizontal();
        GUILayout.EndArea();
    }
}

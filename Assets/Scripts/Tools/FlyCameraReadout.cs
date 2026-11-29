using UnityEngine;

/// Draws TopologyFlyCamera's height readout, and nothing else (M6b, step 2). The fly camera adds
/// it at Start and enables it only while the readout is shown, because Unity runs an IMGUI pass a
/// frame for every enabled component that has an OnGUI, drawing or not, and that pass allocates.
/// A hidden readout is then a disabled component, which costs nothing.
public class FlyCameraReadout : MonoBehaviour
{
    public TopologyFlyCamera Source;

    void Awake() => useGUILayout = false;

    void OnGUI()
    {
        if (Source != null) Source.DrawReadout();
    }
}

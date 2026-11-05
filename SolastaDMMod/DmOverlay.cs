using UnityEngine;

namespace SolastaDMMod;

// Watches the DM hotkey and shows a short message at the top of the screen.
internal sealed class DmOverlay : MonoBehaviour
{
    private const float ShowSeconds = 8f;

    private static string _message;
    private static float _hideAt;
    private GUIStyle _style;

    internal static void Show(string message)
    {
        _message = message;
        _hideAt = Time.realtimeSinceStartup + ShowSeconds;
    }

    private void Update()
    {
        var ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        var shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

        if (!ctrl || !shift)
        {
            return;
        }

        // Ctrl + Shift + Y: change how the next spawned monster starts a fight
        // (no surprise -> party surprised -> monsters surprised). Was the network ping test.
        if (Input.GetKeyDown(KeyCode.Y))
        {
            DmSpawn.CycleSurpriseMode();
        }

        // Ctrl + Shift + U: spawn one test monster where the camera is looking (host only)
        // using the current surprise choice
        if (Input.GetKeyDown(KeyCode.U))
        {
            DmSpawn.RequestSpawn(DmSpawn.TestMonster);
        }
    }

    private void OnGUI()
    {
        if (string.IsNullOrEmpty(_message) || Time.realtimeSinceStartup > _hideAt)
        {
            return;
        }

        _style ??= new GUIStyle(GUI.skin.box)
        {
            fontSize = 22,
            alignment = TextAnchor.MiddleCenter,
            wordWrap = true
        };

        var width = Mathf.Min(900f, Screen.width - 40f);
        GUI.Box(new Rect((Screen.width - width) / 2f, 40f, width, 70f), _message, _style);
    }
}

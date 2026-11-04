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
        // DM ping hotkey: Ctrl + Shift + D
        var ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        var shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

        if (ctrl && shift && Input.GetKeyDown(KeyCode.D))
        {
            DmNetwork.SendPing();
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

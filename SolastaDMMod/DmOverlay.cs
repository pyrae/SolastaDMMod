using UnityEngine;

namespace SolastaDMMod;

// Watches the DM hotkey and shows a short message at the top of the screen.
internal sealed class DmOverlay : MonoBehaviour
{
    private const float ShowSeconds = 8f;

    private static string _message;
    private static float _hideAt;
    private GUIStyle _style;
    private GUIStyle _bannerStyle;

    internal static void Show(string message)
    {
        _message = message;
        _hideAt = Time.realtimeSinceStartup + ShowSeconds;
    }

    private void Update()
    {
        DmPause.UpdateCursorReset();

        // Leaving a map clears any pause (held commands belong to the old map).
        if (Gui.GameLocation == null)
        {
            DmPause.ResetLocal();
            DmSpawnMenu.ResetLocal();
            DmWipe.ResetLocal();
        }

        DmSpawnMenu.Update();
        DmToolbar.Update();
        DmSpellTool.Update();
        DmDiagnostics.Update();
        DmCamera.Update();

        // Esc cancels placing monsters (the menu itself handles Esc while open).
        if (DmSpawnMenu.IsPlacing && Input.GetKeyDown(KeyCode.Escape))
        {
            DmSpawnMenu.HandleRightClick();
        }

        var ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        var shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

        if (!ctrl || !shift)
        {
            return;
        }

        // Ctrl + Shift + L: diagnostic screen report into the mod log (any PC)
        if (Input.GetKeyDown(KeyCode.L))
        {
            DmDiagnostics.Report("Ctrl+Shift+L");
        }

        // Ctrl + Shift + H: DM pause / unpause (host only)
        if (Input.GetKeyDown(KeyCode.H))
        {
            DmPause.RequestToggle();
        }

        // Ctrl + Shift + U: open / close the DM spawn menu (host only)
        if (Input.GetKeyDown(KeyCode.U))
        {
            DmSpawnMenu.Toggle();
        }
    }

    private void OnGUI()
    {
        DmSpawnMenu.OnGUI();
        DmToolbar.OnGUI();
        DmSpellTool.OnGUI();

        if (DmPause.IsPaused)
        {
            _bannerStyle ??= new GUIStyle(GUI.skin.box)
            {
                fontSize = 30,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };

            var bannerWidth = Mathf.Min(520f, Screen.width - 40f);
            GUI.Box(new Rect((Screen.width - bannerWidth) / 2f, 120f, bannerWidth, 56f),
                DmWipe.Pending ? "PARTY WIPE - DM DECIDING" : "PAUSED BY DM", _bannerStyle);
        }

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

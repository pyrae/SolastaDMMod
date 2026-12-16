using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace SolastaDMMod;

// v0.26.5: Shift, Ctrl or Alt "stuck" in the game (Pyrae, 2026-12-16, laptop after accepting a Steam invite).
// Shift+Tab opens the Steam overlay, and the overlay takes the key's release. Closing the overlay with
// its X or Esc leaves the game believing Shift is still held (closing it with Shift+Tab clears it). Then:
//   * Ctrl+F10 doesn't open the mod menu (Unity Mod Manager wants Ctrl without Shift or Alt);
//   * doors don't light up under the mouse: left Shift is the game's planar targeting key, and in that
//     mode the map cursor skips doors and objects (CursorLocation.RefreshHover);
//   * holding Alt doesn't light them up either (InputManager.IsCommandActive drops a command while a
//     modifier that isn't part of it is held).
// Here: when the game says such a key is held but Windows says it is up, clear the game's key state.
internal static class DmStuckKeys
{
    private const float StuckSeconds = 0.5f;   // the two normally differ for a frame at most
    private const int MaxFailures = 3;

    private static readonly (KeyCode Game, int Windows, string Name)[] Keys =
    {
        (KeyCode.LeftShift, 0xA0, "left Shift"),
        (KeyCode.RightShift, 0xA1, "right Shift"),
        (KeyCode.LeftControl, 0xA2, "left Ctrl"),
        (KeyCode.RightControl, 0xA3, "right Ctrl"),
        (KeyCode.LeftAlt, 0xA4, "left Alt"),
        (KeyCode.RightAlt, 0xA5, "right Alt")
    };

    private static readonly float[] Since = new float[6];   // when the two started to differ (0 = they agree)
    private static int _clearedKey = -1;
    private static float _checkAt;
    private static int _failures;
    private static bool _off;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    internal static void Update()
    {
        // Only while the game has the keyboard.
        if (_off || !Application.isFocused)
        {
            Array.Clear(Since, 0, Since.Length);
            return;
        }

        try
        {
            CheckResult();

            for (var i = 0; i < Keys.Length; i++)
            {
                if (!Stuck(i))
                {
                    Since[i] = 0f;
                }
                else if (Since[i] <= 0f)
                {
                    Since[i] = Time.realtimeSinceStartup;
                }
                else if (Time.realtimeSinceStartup - Since[i] >= StuckSeconds)
                {
                    Array.Clear(Since, 0, Since.Length);
                    Input.ResetInputAxes();
                    _clearedKey = i;
                    _checkAt = Time.realtimeSinceStartup + 0.1f;
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _off = true;   // not Windows, or the call is blocked
            Main.Log("Stuck keys: check switched off: " + ex.Message);
        }
    }

    private static bool Stuck(int i) => Input.GetKey(Keys[i].Game) && (GetAsyncKeyState(Keys[i].Windows) & 0x8000) == 0;

    // Shortly after clearing: did it work? Logged either way; gives up after a few failures.
    private static void CheckResult()
    {
        if (_clearedKey < 0 || Time.realtimeSinceStartup < _checkAt)
        {
            return;
        }

        var worked = !Stuck(_clearedKey);
        Main.Log($"Stuck keys: the game thought {Keys[_clearedKey].Name} was held, Windows said it was up - {(worked ? "released it" : "could NOT release it")}.");
        _clearedKey = -1;
        _failures = worked ? 0 : _failures + 1;

        if (_failures >= MaxFailures)
        {
            _off = true;
            Main.Log("Stuck keys: check switched off after repeated failures.");
        }
    }
}

using UnityEngine;

namespace SolastaDMMod;

// v0.25.0 (Pyrae 12-07): bigger resize corners - 48 pixels on every DM mod window (was 16-20). The corner
// is checked BEFORE the window's own buttons, so it always wins in its 48x48 square; windows keep their
// bottom-right content out of it.
internal static class DmGrip
{
    internal const float Size = 48f;
    private static GUIStyle _style;

    internal static Rect For(Rect window) => new(window.xMax - Size - 2f, window.yMax - Size - 2f, Size, Size);

    // Call at the start of the window's drawing: true = a resize starts now.
    internal static bool Pressed(Event e, Rect window)
    {
        if (e.type == EventType.MouseDown && e.button == 0 && For(window).Contains(e.mousePosition))
        {
            e.Use();
            return true;
        }

        return false;
    }

    // Call after the window's content: the visible corner mark.
    internal static void Draw(Rect window)
    {
        _style ??= new GUIStyle(GUI.skin.label) { fontSize = 40, alignment = TextAnchor.LowerRight };
        GUI.Label(For(window), "\u25E2", _style);
    }
}

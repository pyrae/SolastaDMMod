using UnityEngine;

namespace SolastaDMMod;

// Hover descriptions for the DM menu lists (spells, monsters). A list sets the text for the row
// under the mouse while drawing; DmOverlay draws the box last, on top of everything, next to the
// mouse. Only during the Repaint pass, so it is rebuilt every frame.
internal static class DmTooltip
{
    private static string _text;
    private static GUIStyle _style;

    // Start of DmOverlay.OnGUI.
    internal static void Begin()
    {
        if (Event.current.type == EventType.Repaint)
        {
            _text = null;
        }
    }

    private static string _pending;

    // A list row inside a scroll view: call right after drawing the row (GUILayout).
    internal static void ForLastRow(string text)
    {
        var e = Event.current;

        if (e.type == EventType.Repaint && !DmMonitor.HoverOff && !string.IsNullOrEmpty(text) && GUILayoutUtility.GetLastRect().Contains(e.mousePosition))
        {
            _pending = text;
        }
    }

    // Right after the list's EndScrollView: keep the row's text only if the mouse is inside the
    // visible list (a row scrolled out of view can still "contain" the mouse).
    internal static void EndList()
    {
        var e = Event.current;

        if (e.type == EventType.Repaint && !DmMonitor.HoverOff && _pending != null && GUILayoutUtility.GetLastRect().Contains(e.mousePosition))
        {
            _text = _pending;
        }

        _pending = null;
    }

    // A row / fragment drawn with GUI (not GUILayout) that already knows it is under the mouse.
    internal static void Set(string text)
    {
        // v0.21.10: no hover text on monitor 2 while the mouse is on the game screen (ghost hover).
        if (Event.current.type == EventType.Repaint && !DmMonitor.HoverOff && !string.IsNullOrEmpty(text))
        {
            _text = text;
        }
    }

    // End of DmOverlay.OnGUI.
    internal static void Draw()
    {
        if (Event.current.type != EventType.Repaint || string.IsNullOrEmpty(_text) || DmMonitor.HoverOff)
        {
            return;
        }

        _style ??= new GUIStyle(GUI.skin.box)
        {
            fontSize = 15,
            alignment = TextAnchor.UpperLeft,
            wordWrap = true,
            richText = true,
            padding = new RectOffset(10, 10, 8, 8)
        };

        _style.normal.textColor = Color.white;

        const float width = 460f;
        var height = _style.CalcHeight(new GUIContent(_text), width);
        var mouse = Event.current.mousePosition;
        var x = mouse.x + 24f;
        var y = mouse.y + 18f;

        if (x + width > DmMonitor.UiWidth - 8f)
        {
            x = mouse.x - width - 16f;
        }

        if (y + height > DmMonitor.UiHeight - 8f)
        {
            y = Mathf.Max(8f, DmMonitor.UiHeight - height - 8f);
        }

        var rect = new Rect(x, y, width, height);
        var old = GUI.color;
        GUI.color = new Color(0.07f, 0.07f, 0.09f, 0.97f);
        GUI.DrawTexture(rect, Texture2D.whiteTexture);
        GUI.color = old;
        GUI.Box(rect, _text, _style);
    }

    // --- Shared text helpers -----------------------------------------------------------------------

    internal static string Source(GamingPlatformDefinitions.ContentPack pack, bool campaign = false) =>
        campaign ? "Your campaign"
        : (int)pack == 9999 ? "Finishing Business (mod)"
        : pack == GamingPlatformDefinitions.ContentPack.BaseGame ? "Solasta (base game)"
        : "Solasta DLC: " + pack;

    internal static string Description(GuiPresentation gui, int max = 600)
    {
        try
        {
            if (gui == null || string.IsNullOrEmpty(gui.Description))
            {
                return string.Empty;
            }

            var text = Gui.Localize(gui.Description);

            // Some entries have the placeholder "None" (or nothing useful) as their description.
            if (text.Contains("/&") || text.Trim().Equals("None", System.StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            text = text.Replace("\r", string.Empty).Trim();
            return text.Length > max ? text.Substring(0, max).TrimEnd() + "…" : text;
        }
        catch (System.Exception ex)
        {
            DmErrors.Report("Hover text", "a description", ex);
            return string.Empty;
        }
    }
}

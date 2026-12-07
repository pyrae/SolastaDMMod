using UnityEngine;

namespace SolastaDMMod;

// Small always-visible DM toolbar (host only, on a map): "DM menu", "Control" (take over monsters by
// clicking them), "Fog" (DM fog view on/off, this screen only) and "Pause" / "Resume" buttons. In combat a second row appears under it:
// "End turn" (the current character's) and "Skip turn" (click a character: its next turn is skipped).
// Drag the top strip to move it; drag the corner grip to resize it (the buttons grow with it).
// Campaign map (v0.21.0): the toolbar shows there too (DM menu = Travel tab; Control, Fog and Pause
// are greyed - they work on a map only) with a travel row under it: the random-encounter roll switch
// (the game's own "Disable random encounters" setting) and "Fight now" (DmTravel).
// Position and size are remembered between sessions (Unity PlayerPrefs on this PC).
// Ctrl+Shift+U (DM menu) and Ctrl+Shift+H (pause) still work as a backup.
internal static class DmToolbar
{
    private const float TitleHeight = 20f;
    private static string PrefKey => "SolastaDMMod.Toolbar." + DmMonitor.PrefSuffix;   // main screen / second monitor
    private static readonly Vector2 MinSize = new(400f, 70f);

    private static Rect _rect = new(-1f, -1f, 520f, 90f);   // x < 0 = not placed yet
    private static string _loadedFor;
    private static bool _dragging, _resizing;
    private static Vector2 _dragOffset;
    private static GUIStyle _titleStyle, _buttonStyle, _gripStyle;

    private static bool Visible =>
        DmNetwork.IsMultiplayer && DmNetwork.IsHost && (Gui.GameLocation != null || DmTravel.OnCampaignMap);

    // True while the mouse is over the toolbar (or dragging it): map clicks and zoom are ignored.
    internal static bool IsMouseOver()
    {
        // The DM's rest-vote panel (DmVote) counts as DM controls too: clicks there stay off the game.
        if (DmVote.IsMouseOverPanel())
        {
            return true;
        }

        // Map note boxes (v0.24.0, every PC): clicking a box shows its text, not a move.
        if (DmNotes.IsMouseOver())
        {
            return true;
        }

        // Players' PC Menu (v0.22.0, players' PCs only): clicks there stay off the game too.
        if (DmPlayerMenu.IsMouseOver())
        {
            return true;
        }

        if (_dragging || _resizing)
        {
            return true;
        }

        if (!Visible)
        {
            return false;
        }

        var point = DmMonitor.UiMouse;
        return _rect.Contains(point) || ((DmTurns.InBattle || DmTravel.OnCampaignMap) && CombatRow.Contains(point));
    }

    // In combat: a row under the toolbar, as tall as its buttons.
    private static Rect CombatRow => new(_rect.x, _rect.yMax + 2, _rect.width, Mathf.Max(40f, _rect.height - TitleHeight));

    // Called every frame (from DmOverlay.Update): moving and resizing follow the mouse.
    internal static void Update()
    {
        if (!_dragging && !_resizing)
        {
            return;
        }

        if (!Input.GetMouseButton(0))
        {
            _dragging = false;
            _resizing = false;
            Save();
            return;
        }

        var mouse = DmMonitor.UiMouse;

        if (_dragging)
        {
            _rect.position = mouse - _dragOffset;
        }
        else
        {
            // Stops at the screen edge (the window never slides the other way; Pyrae, 2026-11-08).
            _rect.size = new Vector2(
                Mathf.Clamp(mouse.x - _rect.x + 6, MinSize.x, Mathf.Max(MinSize.x, DmMonitor.UiWidth - _rect.x)),
                Mathf.Clamp(mouse.y - _rect.y + 6, MinSize.y, Mathf.Max(MinSize.y, DmMonitor.UiHeight - _rect.y)));
        }

        KeepOnScreen();
    }

    internal static void OnGUI()
    {
        if (!Visible)
        {
            return;
        }

        Load();
        EnsureStyles();
        KeepOnScreen();

        var e = Event.current;

        GUI.Box(_rect, string.Empty);
        GUI.Box(_rect, string.Empty);

        // Title strip: drag to move.
        var title = new Rect(_rect.x, _rect.y, _rect.width, TitleHeight);
        GUI.Label(title, "DM  (drag to move)", _titleStyle);

        if (e.type == EventType.MouseDown && e.button == 0 && title.Contains(e.mousePosition))
        {
            _dragging = true;
            _dragOffset = e.mousePosition - _rect.position;
            e.Use();
        }

        // Four buttons side by side (three on the second monitor, where the DM menu is always
        // open); text size follows the button height.
        var area = new Rect(_rect.x + 6, _rect.y + TitleHeight + 2, _rect.width - 12, _rect.height - TitleHeight - 8);
        var count = DmMonitor.UiOnMonitor ? 3 : 4;
        var third = (area.width - 6f * (count - 1)) / count;
        var first = 4 - count;   // slot 0 = DM menu, skipped on the second monitor
        Rect Slot(int i) => new(area.x + (i - first) * (third + 6), area.y, third, area.height);
        _buttonStyle.fontSize = Mathf.Clamp((int)(area.height * 0.35f), 14, 40);

        if (count == 4 && GUI.Button(Slot(0), "DM menu", _buttonStyle))
        {
            DmSpawnMenu.Toggle();
        }

        // Campaign map: the map tools can't work there.
        var mapTools = Gui.GameLocation != null && !DmTravel.OnCampaignMap;
        GUI.enabled = mapTools;

        var controlText = !mapTools ? "Control\n(maps only)" : DmControl.IsPicking ? $"Done ({DmControl.PickedCount})" : "Control";

        if (GUI.Button(Slot(1), controlText, _buttonStyle))
        {
            if (DmControl.IsPicking)
            {
                DmControl.FinishPicking();
            }
            else
            {
                DmControl.StartPicking();
            }
        }

        if (GUI.Button(Slot(2), !mapTools ? "Fog\n(maps only)" : DmFog.On ? "DM Fog" : "Fog\nnormal", _buttonStyle))
        {
            DmFog.Toggle();
        }

        var pauseText = !mapTools ? "Pause\n(maps only)"
            : !DmPause.IsPaused ? "Pause"
            : DmWipe.Pending ? "Resume\n= Game over"
            : DmSurprise.Pending ? "Resume\n= game decides"
            : "Resume";

        if (GUI.Button(Slot(3), pauseText, _buttonStyle))
        {
            DmPause.RequestToggle();
        }

        GUI.enabled = true;

        if (DmTurns.InBattle)
        {
            DrawCombatRow();
        }
        else if (DmTravel.OnCampaignMap)
        {
            DrawTravelRow();
        }

        // Resize grip, bottom-right corner.
        var grip = new Rect(_rect.xMax - 18, _rect.yMax - 18, 16, 16);
        GUI.Label(grip, "◢", _gripStyle);

        if (e.type == EventType.MouseDown && e.button == 0 && grip.Contains(e.mousePosition))
        {
            _resizing = true;
            e.Use();
        }
    }

    private static void DrawCombatRow()
    {
        var row = CombatRow;

        GUI.Box(row, string.Empty);
        GUI.Box(row, string.Empty);

        var area = new Rect(row.x + 6, row.y + 4, row.width - 12, row.height - 8);
        var half = (area.width - 6) / 2f;
        var active = DmTurns.ActiveContender;

        GUI.enabled = active != null;

        if (GUI.Button(new Rect(area.x, area.y, half, area.height), active != null ? "End turn\n" + active.Name : "End turn", _buttonStyle))
        {
            DmTurns.RequestEndTurn();
        }

        GUI.enabled = true;

        if (GUI.Button(new Rect(area.x + half + 6, area.y, half, area.height), DmTurns.IsPicking ? "Skip turn\n(click someone)" : "Skip turn...", _buttonStyle))
        {
            if (DmTurns.IsPicking)
            {
                DmTurns.Cancel("Skip turn cancelled.");
            }
            else
            {
                DmTurns.StartPicking();
            }
        }
    }

    // Campaign map: random-encounter roll switch + Fight now (DmTravel).
    private static void DrawTravelRow()
    {
        var row = CombatRow;

        GUI.Box(row, string.Empty);
        GUI.Box(row, string.Empty);

        var area = new Rect(row.x + 6, row.y + 4, row.width - 12, row.height - 8);
        var half = (area.width - 6) / 2f;

        if (GUI.Button(new Rect(area.x, area.y, half, area.height), DmTravel.RollsOff ? "Random encounters\nOFF" : "Random encounters\nrolling", _buttonStyle))
        {
            DmTravel.ToggleRolls();
        }

        GUI.enabled = DmTravel.CanFightNow;

        if (GUI.Button(new Rect(area.x + half + 6, area.y, half, area.height), DmTravel.Pending ? "Encounter\nwaiting" : "Fight now", _buttonStyle))
        {
            DmTravel.RequestFightNow();
        }

        GUI.enabled = true;
    }

    private static void KeepOnScreen()
    {
        if (_rect.x < 0)
        {
            // First time: main screen top-right, under the game's own top bar; second monitor
            // top-left (the DM menu goes under it, the combat log on the right).
            _rect = DmMonitor.UiOnMonitor
                ? new Rect(20f, 20f, 700f, 100f)
                : new Rect(DmMonitor.UiWidth - _rect.width - 20f, 80f, _rect.width, _rect.height);
        }

        _rect.width = Mathf.Clamp(_rect.width, MinSize.x, DmMonitor.UiWidth);
        _rect.height = Mathf.Clamp(_rect.height, MinSize.y, DmMonitor.UiHeight);
        _rect.x = Mathf.Clamp(_rect.x, 0f, DmMonitor.UiWidth - _rect.width);
        _rect.y = Mathf.Clamp(_rect.y, 0f, DmMonitor.UiHeight - _rect.height);
    }

    private static void Load()
    {
        if (_loadedFor == PrefKey)
        {
            return;
        }

        _loadedFor = PrefKey;
        _rect = PlayerPrefs.HasKey(PrefKey + "w")
            ? new Rect(PlayerPrefs.GetFloat(PrefKey + "x"), PlayerPrefs.GetFloat(PrefKey + "y"), PlayerPrefs.GetFloat(PrefKey + "w"), PlayerPrefs.GetFloat(PrefKey + "h"))
            : new Rect(-1f, -1f, 520f, 90f);
    }

    private static void Save()
    {
        PlayerPrefs.SetFloat(PrefKey + "x", _rect.x);
        PlayerPrefs.SetFloat(PrefKey + "y", _rect.y);
        PlayerPrefs.SetFloat(PrefKey + "w", _rect.width);
        PlayerPrefs.SetFloat(PrefKey + "h", _rect.height);
        PlayerPrefs.Save();
    }

    private static void EnsureStyles()
    {
        if (_titleStyle != null)
        {
            return;
        }

        _titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 13, alignment = TextAnchor.MiddleCenter };
        _buttonStyle = new GUIStyle(GUI.skin.button) { fontStyle = FontStyle.Bold, wordWrap = true };
        _gripStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, alignment = TextAnchor.LowerRight };
    }
}

using UnityEngine;

namespace SolastaDMMod;

// Small always-visible DM toolbar (host only, on a map): "DM menu", "Control" (take over monsters by
// clicking them), "Fog" (DM fog view on/off, this screen only) and "Pause" / "Resume" buttons. In combat a second row appears under it:
// "End turn" (the current character's) and "Skip turn" (click a character: its next turn is skipped).
// Drag the top strip to move it; drag the corner grip to resize it (the buttons grow with it).
// Position and size are remembered between sessions (Unity PlayerPrefs on this PC).
// The Ctrl+Shift hotkeys still work as a backup.
internal static class DmToolbar
{
    private const float TitleHeight = 20f;
    private const string PrefKey = "SolastaDMMod.Toolbar.";
    private static readonly Vector2 MinSize = new(400f, 70f);

    private static Rect _rect = new(-1f, -1f, 520f, 90f);   // x < 0 = not placed yet
    private static bool _loaded;
    private static bool _dragging, _resizing;
    private static Vector2 _dragOffset;
    private static GUIStyle _titleStyle, _buttonStyle, _gripStyle;

    private static bool Visible =>
        DmNetwork.IsMultiplayer && DmNetwork.IsHost && Gui.GameLocation != null;

    // True while the mouse is over the toolbar (or dragging it): map clicks and zoom are ignored.
    internal static bool IsMouseOver()
    {
        if (_dragging || _resizing)
        {
            return true;
        }

        if (!Visible)
        {
            return false;
        }

        var mouse = Input.mousePosition;
        var point = new Vector2(mouse.x, Screen.height - mouse.y);
        return _rect.Contains(point) || (DmTurns.InBattle && CombatRow.Contains(point));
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

        var mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);

        if (_dragging)
        {
            _rect.position = mouse - _dragOffset;
        }
        else
        {
            _rect.size = new Vector2(Mathf.Max(MinSize.x, mouse.x - _rect.x + 6), Mathf.Max(MinSize.y, mouse.y - _rect.y + 6));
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

        // Four buttons side by side; text size follows the button height.
        var area = new Rect(_rect.x + 6, _rect.y + TitleHeight + 2, _rect.width - 12, _rect.height - TitleHeight - 8);
        var third = (area.width - 18) / 4f;
        _buttonStyle.fontSize = Mathf.Clamp((int)(area.height * 0.35f), 14, 40);

        if (GUI.Button(new Rect(area.x, area.y, third, area.height), "DM menu", _buttonStyle))
        {
            DmSpawnMenu.Toggle();
        }

        var controlText = DmControl.IsPicking ? $"Done ({DmControl.PickedCount})" : "Control";

        if (GUI.Button(new Rect(area.x + third + 6, area.y, third, area.height), controlText, _buttonStyle))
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

        if (GUI.Button(new Rect(area.x + 2 * (third + 6), area.y, third, area.height), DmFog.On ? "Fog\nsee-through" : "Fog\nnormal", _buttonStyle))
        {
            DmFog.Toggle();
        }

        var pauseText = !DmPause.IsPaused ? "Pause"
            : DmWipe.Pending ? "Resume\n= Game over"
            : DmSurprise.Pending ? "Resume\n= game decides"
            : "Resume";

        if (GUI.Button(new Rect(area.x + 3 * (third + 6), area.y, third, area.height), pauseText, _buttonStyle))
        {
            DmPause.RequestToggle();
        }

        if (DmTurns.InBattle)
        {
            DrawCombatRow();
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

    private static void KeepOnScreen()
    {
        if (_rect.x < 0)
        {
            // First time: top-right, under the game's own top bar.
            _rect.position = new Vector2(Screen.width - _rect.width - 20f, 80f);
        }

        _rect.width = Mathf.Clamp(_rect.width, MinSize.x, Screen.width);
        _rect.height = Mathf.Clamp(_rect.height, MinSize.y, Screen.height);
        _rect.x = Mathf.Clamp(_rect.x, 0f, Screen.width - _rect.width);
        _rect.y = Mathf.Clamp(_rect.y, 0f, Screen.height - _rect.height);
    }

    private static void Load()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;

        if (PlayerPrefs.HasKey(PrefKey + "w"))
        {
            _rect = new Rect(PlayerPrefs.GetFloat(PrefKey + "x"), PlayerPrefs.GetFloat(PrefKey + "y"),
                PlayerPrefs.GetFloat(PrefKey + "w"), PlayerPrefs.GetFloat(PrefKey + "h"));
        }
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

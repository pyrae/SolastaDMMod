using System;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// Players' own menu (v0.22.0, Pyrae 2026-11-26; rebuilt v0.22.1 11-27): a small "PC Menu" box on
// every player's screen (not the DM's) that opens and closes the menu. Built like the DM menu:
//   * the box: click = open / close, press and drag = move;
//   * the menu: drag its title strip to move it, drag the corner grip to resize; spots remembered;
//   * the DM menu's fonts and styles; tabs:
//       - Rolls: the DM's request (e.g. "Dexterity save DC 15") with a Roll button for each of the
//         player's own heroes, and the player's Dice roller (everyone sees it; advantage applies to every die);
//       - Settings: how the messages at the top of his screen look (was the DM's "Players' PCs").
//   * When a DM roll comes in the menu opens on the Rolls tab.
//   * The game's cursor treats the menu as covering the map (no move preview / red X under it -
//     DmCoveredMousePatch).
internal static class DmPlayerMenu
{
    private const string PosKey = "SolastaDMMod.PcMenu.Pos";
    private const string WinKey = "SolastaDMMod.PcMenu.Window";
    private const float TitleHeight = 30f;
    private static readonly Vector2 MinSize = new(560f, 360f);

    private static bool _open;
    private static int _tab;
    private static Vector2 _pos = new(-1f, -1f);
    private static Rect _box, _window = new(-1f, -1f, 780f, 560f);
    private static bool _boxPressed, _boxDragging, _winDragging, _resizing, _layoutLoaded;
    private static Vector2 _pressAt, _dragOffset;
    private static Vector2 _scroll;
    private static readonly int[] Dice = new int[7];
    private static int _mod, _adv;
    private static GUIStyle _boxStyle, _label, _head, _bigButton, _title, _grip;

    private static float Scale => Mathf.Max(0.75f, Screen.height / 1080f);

    internal static bool IsOpen => _open && Visible;

    internal static bool Visible =>
        DmNetwork.IsMultiplayer && !DmNetwork.IsHost && (Gui.GameLocation != null || DmTravel.OnCampaignMap);

    internal static void OnRequest()
    {
        _open = true;
        _tab = 0;
        _scroll = Vector2.zero;   // the DM roll is at the top of the Rolls tab
    }

    private static Vector2 Mouse => new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y) / Scale;

    internal static bool IsMouseOver()
    {
        if (!Visible)
        {
            return false;
        }

        var point = Mouse;
        return _boxDragging || _winDragging || _resizing || _box.Contains(point) || (_open && _window.Contains(point));
    }

    internal static void OnGUI()
    {
        if (!Visible)
        {
            _open = false;
            return;
        }

        var oldMatrix = GUI.matrix;
        GUI.matrix = Matrix4x4.Scale(new Vector3(Scale, Scale, 1f));

        try
        {
            Draw();
        }
        finally
        {
            GUI.matrix = oldMatrix;
        }
    }

    private static void InitStyles()
    {
        // The DM menu's styles (DmSpawnMenu.InitStyles / SmallButtonStyle).
        _label ??= new GUIStyle(GUI.skin.label) { fontSize = 18, alignment = TextAnchor.MiddleLeft, wordWrap = false };
        _head ??= new GUIStyle(_label) { fontStyle = FontStyle.Bold };
        _bigButton ??= new GUIStyle(GUI.skin.button) { fontSize = 18, padding = new RectOffset(6, 6, 4, 4) };
        _title ??= new GUIStyle(GUI.skin.box) { fontSize = 15, alignment = TextAnchor.MiddleCenter };
        _grip ??= new GUIStyle(GUI.skin.label) { fontSize = 18, alignment = TextAnchor.LowerRight };
        _boxStyle ??= new GUIStyle(GUI.skin.button) { fontSize = 15, fontStyle = FontStyle.Bold, padding = new RectOffset(8, 8, 4, 4) };
    }

    private static void LoadLayout(float screenW, float screenH)
    {
        if (_layoutLoaded)
        {
            return;
        }

        _layoutLoaded = true;
        var saved = PlayerPrefs.GetString(PosKey, string.Empty).Split(',');
        _pos = saved.Length == 2
               && float.TryParse(saved[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
               && float.TryParse(saved[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
            ? new Vector2(x, y)
            : new Vector2(20f, 260f);

        var win = PlayerPrefs.GetString(WinKey, string.Empty).Split(',');

        if (win.Length == 4
            && float.TryParse(win[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var wx)
            && float.TryParse(win[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var wy)
            && float.TryParse(win[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ww)
            && float.TryParse(win[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var wh))
        {
            _window = new Rect(wx, wy, ww, wh);
        }
        else
        {
            _window = new Rect(_pos.x, _pos.y + 44f, 780f, 560f);
        }
    }

    private static void SaveLayout()
    {
        string F(float v) => v.ToString(CultureInfo.InvariantCulture);
        PlayerPrefs.SetString(PosKey, F(_pos.x) + "," + F(_pos.y));
        PlayerPrefs.SetString(WinKey, F(_window.x) + "," + F(_window.y) + "," + F(_window.width) + "," + F(_window.height));
        PlayerPrefs.Save();
    }

    private static void Draw()
    {
        InitStyles();

        var screenW = Screen.width / Scale;
        var screenH = Screen.height / Scale;
        LoadLayout(screenW, screenH);

        var e = Event.current;

        // --- The box: click = open / close, press and drag = move. Sized to fit "PC Menu ▲". ---
        // v0.23.0 (Pyrae 11-27): the day and time to the right of "PC Menu", in the box (view only).
        var clock = DmTime.Now();
        var label = (_open ? "PC Menu ▲" : "PC Menu") + (clock.Length > 0 ? "   |   " + clock : string.Empty);
        var boxSize = _boxStyle.CalcSize(new GUIContent((_open ? label : label.Replace("PC Menu", "PC Menu ▲"))));
        var boxW = Mathf.Max(110f, boxSize.x + 6f);
        _pos = new Vector2(Mathf.Clamp(_pos.x, 0f, screenW - boxW), Mathf.Clamp(_pos.y, 0f, screenH - 34f));
        _box = new Rect(_pos.x, _pos.y, boxW, 34f);

        if (e.type == EventType.MouseDown && e.button == 0 && _box.Contains(e.mousePosition))
        {
            _boxPressed = true;
            _pressAt = e.mousePosition;
            _dragOffset = e.mousePosition - _pos;
            e.Use();
        }
        else if (_boxPressed && e.type == EventType.MouseDrag)
        {
            if (!_boxDragging && (e.mousePosition - _pressAt).magnitude > 6f)
            {
                _boxDragging = true;
            }

            if (_boxDragging)
            {
                _pos = e.mousePosition - _dragOffset;
            }

            e.Use();
        }
        else if (_boxPressed && e.rawType == EventType.MouseUp)
        {
            if (_boxDragging)
            {
                SaveLayout();
            }
            else
            {
                _open = !_open;
            }

            _boxPressed = false;
            _boxDragging = false;
            e.Use();
        }

        GUI.Box(_box, label, _boxStyle);

        if (!_open)
        {
            return;
        }

        // --- The menu: title strip moves it, corner grip resizes it (like the DM menu). ---
        if (_winDragging)
        {
            if (e.type == EventType.MouseDrag)
            {
                _window.position = e.mousePosition - _dragOffset;
                e.Use();
            }
            else if (e.rawType == EventType.MouseUp)
            {
                _winDragging = false;
                SaveLayout();
                e.Use();
            }
        }

        if (_resizing)
        {
            if (e.type == EventType.MouseDrag)
            {
                _window.width = Mathf.Clamp(e.mousePosition.x - _window.x + 6f, MinSize.x, Mathf.Max(MinSize.x, screenW - _window.x));
                _window.height = Mathf.Clamp(e.mousePosition.y - _window.y + 6f, MinSize.y, Mathf.Max(MinSize.y, screenH - _window.y));
                e.Use();
            }
            else if (e.rawType == EventType.MouseUp)
            {
                _resizing = false;
                SaveLayout();
                e.Use();
            }
        }

        _window.width = Mathf.Max(MinSize.x, _window.width);
        _window.height = Mathf.Max(MinSize.y, _window.height);
        _window.x = Mathf.Clamp(_window.x, 0f, Mathf.Max(0f, screenW - _window.width));
        _window.y = Mathf.Clamp(_window.y, 0f, Mathf.Max(0f, screenH - _window.height));

        GUI.Box(_window, string.Empty);
        GUI.Box(_window, string.Empty);

        var titleRect = new Rect(_window.x, _window.y, _window.width, TitleHeight);
        GUI.Box(titleRect, "PC Menu  (drag here to move, corner to resize)", _title);

        if (e.type == EventType.MouseDown && e.button == 0 && titleRect.Contains(e.mousePosition))
        {
            _winDragging = true;
            _dragOffset = e.mousePosition - _window.position;
            e.Use();
        }

        var grip = new Rect(_window.xMax - 22f, _window.yMax - 22f, 20f, 20f);

        if (e.type == EventType.MouseDown && e.button == 0 && grip.Contains(e.mousePosition))
        {
            _resizing = true;
            e.Use();
        }

        GUILayout.BeginArea(new Rect(_window.x + 12f, _window.y + TitleHeight + 8f, _window.width - 24f, _window.height - TitleHeight - 18f));

        _tab = GUILayout.Toolbar(_tab, new[] { "Rolls", "Notes", "Settings" }, _bigButton, GUILayout.Width(450), GUILayout.Height(36));
        GUILayout.Space(8);

        _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));

        if (_tab == 0)
        {
            DrawDmRoll();
            GUILayout.Space(14);
            GUILayout.Label("Dice roller", _head);
            DrawDice();
        }
        else if (_tab == 1)
        {
            DmNotes.DrawPanel(_label, _bigButton);   // v0.24.0 map notes
        }
        else
        {
            DmSettings.DrawPlayerPanel(_label, _bigButton);
        }

        GUILayout.EndScrollView();
        GUILayout.Space(18);   // keep clear of the resize grip
        GUILayout.EndArea();

        GUI.Label(grip, "◢", _grip);

        // Clicks inside the menu stay in the menu.
        if (e.isMouse && _window.Contains(e.mousePosition))
        {
            e.Use();
        }
    }

    private static void DrawDmRoll()
    {
        GUILayout.Label("DM roll", _head);
        var request = DmRolls.Current;

        if (request == null || request.RollNow || request.Spec.Vis == DmRolls.VisDm)
        {
            GUILayout.Label("No roll requested.", _label);
            return;
        }

        GUILayout.Label("DM asks: " + request.Title, _label);

        foreach (var entry in request.Entries.ToList())
        {
            var c = DmRolls.Find(entry.Guid);
            var mine = DmRolls.PlayerRollsHere(c);

            if (!mine && request.Spec.Vis != DmRolls.VisAll)
            {
                continue;   // other players' rolls: only when everyone may see them
            }

            GUILayout.BeginHorizontal();

            var status = entry.State switch
            {
                1 => $"{entry.Total} - {(entry.Pass ? "pass" : "fail")}",
                2 => "skipped",
                _ => mine ? string.Empty : "waiting"
            };

            GUILayout.Label(entry.Name + (status.Length > 0 ? " - " + status : string.Empty), mine ? _head : _label, GUILayout.Width(360));

            if (mine && entry.State == 0 && DmRolls.GoButton("Roll", _bigButton, 100))
            {
                DmRolls.SendRoll(entry);
            }

            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }
    }

    private static void DrawDice()
    {
        DmRolls.DrawDicePool(Dice, ref _mod, _label, indent: 0f);

        GUILayout.BeginHorizontal();
        DmRolls.DrawDiceAdvantage(ref _adv);
        GUILayout.Space(20);

        if (DmRolls.GoButton("Roll dice", _bigButton, 150))
        {
            var who = Photon.Pun.PhotonNetwork.LocalPlayer?.NickName ?? "Player";
            DmRolls.SendDice(who, (int[])Dice.Clone(), _mod, DmRolls.VisAll, _adv);   // players' rolls: everyone sees them
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
    }
}

// The game's cursor only treats the mouse as "over a screen element" for its own UI or when its
// debug overlay says the mouse is covered (Cursor.RefreshHoverBase -> IDebugOverlayService.IsMouseCovered).
// Our IMGUI menus are invisible to it, so the move preview (and the red X over walls) kept showing
// under them. v0.22.1: report the mouse as covered over the PC Menu, the DM toolbar and the DM menu.
[HarmonyPatch(typeof(DebugOverlayManager), nameof(DebugOverlayManager.IsMouseCovered))]
internal static class DmCoveredMousePatch
{
    private static void Postfix(ref bool __result)
    {
        if (__result)
        {
            return;
        }

        try
        {
            __result = DmToolbar.IsMouseOver() || DmSpawnMenu.IsMouseOverMenu();
        }
        catch (Exception)
        {
            // never break the game's cursor
        }
    }
}

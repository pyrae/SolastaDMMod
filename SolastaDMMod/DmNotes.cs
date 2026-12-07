using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using UnityEngine;

namespace SolastaDMMod;

// Map notes (v0.24.0, work list item 7 phase A - Pyrae 2026-12-06): the DM and the players mark spots
// with numbered notes, seen on the ground and on the location map.
//   * DM: DM menu -> Notes tab. Type the note, pick "DM only" or "Players", click "Place note", click a
//     spot (in the normal view or on the open location map). The tab lists this place's notes: show /
//     hide the text, edit, delete (the DM can delete any note).
//   * Players: PC Menu -> Notes tab, the same with "Just me" / "All players". The note belongs to the
//     player's hero (the selected one he controls); only a player controlling that hero can edit or
//     delete it. The DM always sees every note.
//   * Each note is a numbered box over its spot; click it to show / hide its text. "Notes on / off"
//     hides all the boxes on this PC (both menus).
//
// Saving (Pyrae: "match the save"): all notes live in one Campaign-scope string variable of the game's
// own variable system (GameVariableManager, a Game submanager saved inside every save file). So every
// save carries its notes, loading an earlier save brings back that save's notes, and players receive
// them with the game state when they join. Loading a save without the mod just leaves an unused variable.
// Changes are DM commands sent to every PC (applied on arrival, in the same order everywhere - Photon
// relays them through its server), so every PC's copy of the variable stays the same; the DM's is saved.
// Phase B (shaded areas) and C (campaign map) come later - `claude/map-notes-research-1206.md`.
internal static class DmNotes
{
    internal const string VariableName = "DmMod_Notes";

    // Visibility
    internal const int VisDmOnly = 0, VisPlayers = 1, VisJustMe = 2, VisAllPlayers = 3;

    internal sealed class Note
    {
        public string Id = string.Empty;
        public string Location = string.Empty;
        public int X, Y, Z;
        public long Owner;                 // 0 = the DM, else the hero's Guid
        public string OwnerName = string.Empty;
        public int Vis;
        public int Num;
        public string Text = string.Empty;
    }

    private static string _cachedRaw;
    private static List<Note> _cache = new();

    internal static bool Shown = true;               // this PC: draw the boxes
    private static readonly HashSet<string> Open = new();   // this PC: notes whose text is shown

    // --- storage ------------------------------------------------------------------

    private static GameVariable Variable(bool create)
    {
        var service = ServiceRepository.GetService<IGameVariableService>();

        if (service == null)
        {
            return null;
        }

        if (service.TryFindVariable(VariableName, out var variable))
        {
            return variable;
        }

        return create ? service.RegisterVariable(VariableName, GameVariableDefinitions.Scope.Campaign, string.Empty) : null;
    }

    internal static List<Note> All
    {
        get
        {
            string raw;

            try
            {
                raw = Variable(false)?.StringValue ?? string.Empty;
            }
            catch
            {
                raw = string.Empty;
            }

            if (!ReferenceEquals(raw, _cachedRaw) && raw != _cachedRaw)
            {
                _cachedRaw = raw;
                _cache = Decode(raw);
            }

            return _cache;
        }
    }

    private static void Store(List<Note> notes)
    {
        var variable = Variable(true);

        if (variable == null)
        {
            Main.Log("Notes: the game's variable store isn't available - note not saved.");
            return;
        }

        var raw = Encode(notes);
        variable.StringValue = raw;
        _cachedRaw = raw;
        _cache = notes;
    }

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? string.Empty));
    private static string UnB64(string s)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch { return string.Empty; }
    }

    private static string Encode(List<Note> notes) =>
        string.Join("\n", notes.Select(n => string.Join("\t",
            n.Id, B64(n.Location), n.X.ToString(CultureInfo.InvariantCulture), n.Y.ToString(CultureInfo.InvariantCulture),
            n.Z.ToString(CultureInfo.InvariantCulture), n.Owner.ToString(CultureInfo.InvariantCulture), B64(n.OwnerName),
            n.Vis.ToString(CultureInfo.InvariantCulture), n.Num.ToString(CultureInfo.InvariantCulture), B64(n.Text))));

    private static List<Note> Decode(string raw)
    {
        var list = new List<Note>();

        if (string.IsNullOrEmpty(raw))
        {
            return list;
        }

        foreach (var line in raw.Split('\n'))
        {
            var f = line.Split('\t');

            if (f.Length < 10)
            {
                continue;
            }

            try
            {
                list.Add(new Note
                {
                    Id = f[0], Location = UnB64(f[1]),
                    X = int.Parse(f[2], CultureInfo.InvariantCulture), Y = int.Parse(f[3], CultureInfo.InvariantCulture),
                    Z = int.Parse(f[4], CultureInfo.InvariantCulture), Owner = long.Parse(f[5], CultureInfo.InvariantCulture),
                    OwnerName = UnB64(f[6]), Vis = int.Parse(f[7], CultureInfo.InvariantCulture),
                    Num = int.Parse(f[8], CultureInfo.InvariantCulture), Text = UnB64(f[9])
                });
            }
            catch
            {
                // skip a damaged line
            }
        }

        return list;
    }

    // --- where we are, who controls what -------------------------------------------------

    internal static string CurrentLocation
    {
        get
        {
            try
            {
                var service = ServiceRepository.GetService<IGameLocationService>();

                if (service == null || Gui.GameLocation == null)
                {
                    return string.Empty;
                }

                return !string.IsNullOrEmpty(service.UserLocationName) ? service.UserLocationName : service.LocationDefinitionName ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    private static GameLocationCharacter HeroByGuid(long guid)
    {
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();
        return service?.PartyCharacters?.FirstOrDefault(c => c?.RulesetCharacter != null && (long)c.RulesetCharacter.Guid == guid);
    }

    private static bool ControlsHero(long guid) => guid != 0 && DmRolls.LocalControls(HeroByGuid(guid));

    internal static bool CanSee(Note n) =>
        DmNetwork.IsHost || n.Vis == VisPlayers || n.Vis == VisAllPlayers || (n.Vis == VisJustMe && ControlsHero(n.Owner));

    internal static bool CanChange(Note n) => DmNetwork.IsHost ? true : n.Owner != 0 && ControlsHero(n.Owner);

    internal static IEnumerable<Note> HereVisible()
    {
        var here = CurrentLocation;
        return here.Length == 0 ? Enumerable.Empty<Note>() : All.Where(n => n.Location == here && CanSee(n)).OrderBy(n => n.Num);
    }

    // The player's own hero for a new note: the selected hero he controls, else his first one.
    private static GameLocationCharacter MyHero()
    {
        var selection = ServiceRepository.GetService<IGameLocationSelectionService>();
        var selected = selection?.SelectedCharacters?.FirstOrDefault(c => DmRolls.LocalControls(c) && c.RulesetCharacter is RulesetCharacterHero);

        if (selected != null)
        {
            return selected;
        }

        var service = ServiceRepository.GetService<IGameLocationCharacterService>();
        return service?.PartyCharacters?.FirstOrDefault(c => DmRolls.LocalControls(c) && c.RulesetCharacter is RulesetCharacterHero);
    }

    internal static string VisName(int vis) => vis switch
    {
        VisDmOnly => "DM only",
        VisPlayers => "Players",
        VisJustMe => "Just me",
        _ => "All players"
    };

    // --- network: received on every PC ---------------------------------------------------

    internal static void OnAdd(string sender, string id, string location, int[] xyz, long owner, string ownerName, int vis, string text)
    {
        var notes = new List<Note>(All);

        if (notes.Any(n => n.Id == id))
        {
            return;
        }

        var num = notes.Where(n => n.Location == location).Select(n => n.Num).DefaultIfEmpty(0).Max() + 1;
        notes.Add(new Note
        {
            Id = id, Location = location, X = xyz[0], Y = xyz[1], Z = xyz[2], Owner = owner, OwnerName = ownerName,
            Vis = vis, Num = num, Text = text
        });
        Store(notes);
        Main.Log($"Notes: #{num} added by {sender} ({ownerName}, {VisName(vis)}) at {location} {xyz[0]},{xyz[1]},{xyz[2]}: {text}");
    }

    internal static void OnEdit(string sender, string id, string text, int vis)
    {
        var notes = new List<Note>(All);
        var note = notes.FirstOrDefault(n => n.Id == id);

        if (note == null)
        {
            return;
        }

        var copy = new Note
        {
            Id = note.Id, Location = note.Location, X = note.X, Y = note.Y, Z = note.Z, Owner = note.Owner,
            OwnerName = note.OwnerName, Vis = vis, Num = note.Num, Text = text
        };
        notes[notes.IndexOf(note)] = copy;
        Store(notes);
        Main.Log($"Notes: #{note.Num} at {note.Location} edited by {sender} ({VisName(vis)}): {text}");
    }

    internal static void OnDelete(string sender, string id)
    {
        var notes = new List<Note>(All);
        var note = notes.FirstOrDefault(n => n.Id == id);

        if (note == null)
        {
            return;
        }

        notes.Remove(note);
        Store(notes);
        Open.Remove(id);
        Main.Log($"Notes: #{note.Num} at {note.Location} deleted by {sender}.");
    }

    // --- placing ---------------------------------------------------------------------------

    private static bool _placing;
    private static bool _clickReady;
    private static bool _reopenMenu;   // v0.24.1: the DM menu was closed for the click (main screen) - reopen it after
    private static string _placeText = string.Empty;
    private static int _placeVis;

    internal static bool IsTargeting => _placing;

    private static void StartPlacing(string text, int vis)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            DmOverlay.Show("Type the note first.");
            return;
        }

        if (CurrentLocation.Length == 0)
        {
            DmOverlay.Show("Notes can only be placed on a map for now.");
            return;
        }

        _placing = true;
        _clickReady = false;
        _placeText = text.Trim();
        _placeVis = vis;

        // v0.24.1 (Pyrae 12-06 test: no box appeared): on the main screen the open DM menu swallows
        // every map click (DmSpawnMenu.CoversMap) - get it out of the way like the other map tools do.
        _reopenMenu = DmNetwork.IsHost && DmSpawnMenu.CoversMap;
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show("Click a spot for the note (also works on the open map). Right-click or Esc cancels.");
        Main.Log($"Notes: waiting for a click to place a {VisName(vis)} note.");
    }

    internal static void Update()
    {
        if (!_placing)
        {
            return;
        }

        if (!Input.GetMouseButton(0))
        {
            _clickReady = true;
        }

        if (Input.GetKeyDown(KeyCode.Escape))
        {
            _placing = false;
            DmOverlay.Show("Note cancelled.");
            ReopenMenu();
        }
    }

    internal static bool HandleMapClick(Cursor cursor, bool isMainClick)
    {
        if (!_placing)
        {
            return false;
        }

        if (!isMainClick || !_clickReady)
        {
            return true;
        }

        if (cursor is not CursorLocation location || !location.HoveredLocationSectorID.IsValid)
        {
            Main.Log($"Notes: click with no floor under it (cursor {cursor?.GetType().Name}).");
            DmOverlay.Show("No floor under the mouse - pick another spot.");
            return true;
        }

        var cell = location.HoveredLocation;
        _placing = false;

        long owner = 0;
        var ownerName = "DM";

        if (!DmNetwork.IsHost)
        {
            var hero = MyHero();

            if (hero == null)
            {
                DmOverlay.Show("You need a hero of your own on the map to place a note.");
                return true;
            }

            owner = (long)hero.RulesetCharacter.Guid;
            ownerName = hero.Name;
        }

        DmNetwork.Send(DmNetwork.DmCommand.NoteAdd, Guid.NewGuid().ToString("N"), CurrentLocation,
            new[] { cell.x, cell.y, cell.z }, owner, ownerName, _placeVis, _placeText);
        Main.Log($"Notes: placing at {cell.x},{cell.y},{cell.z} sent ({VisName(_placeVis)}).");
        ReopenMenu();
        return true;
    }

    internal static bool HandleRightClick()
    {
        if (!_placing)
        {
            return false;
        }

        _placing = false;
        DmOverlay.Show("Note cancelled.");
        ReopenMenu();
        return true;
    }

    private static void ReopenMenu()
    {
        if (_reopenMenu)
        {
            _reopenMenu = false;
            DmSpawnMenu.OpenOnTab(DmSpawnMenu.NotesTab);
        }
    }

    // --- the boxes on screen (every PC, main screen) ---------------------------------------------

    private static readonly List<Rect> HitRects = new();
    private static GUIStyle _boxDm, _boxShared, _boxPlayer, _textStyle;

    internal static bool IsMouseOver()
    {
        if (!Shown || HitRects.Count == 0)
        {
            return false;
        }

        var mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
        return HitRects.Any(r => r.Contains(mouse));
    }

    private static GUIStyle BoxStyle(Color color)
    {
        // v0.24.2 (Pyrae 12-06: numbers showed but no colored boxes): textures made in code are thrown
        // away when the game unloads unused assets on a map load - keep this one.
        var tex = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
        tex.SetPixel(0, 0, color);
        tex.Apply();
        var style = new GUIStyle(GUI.skin.box)
        {
            fontSize = 20,
            fontStyle = FontStyle.Bold,
            alignment = TextAnchor.MiddleCenter
        };
        style.normal.background = tex;
        style.hover.background = tex;
        style.active.background = tex;
        style.normal.textColor = Color.white;
        style.hover.textColor = Color.yellow;
        style.active.textColor = Color.yellow;
        return style;
    }

    internal static void OnGUI()
    {
        if (Event.current.type == EventType.Layout)
        {
            return;
        }

        if (Event.current.type == EventType.Repaint)
        {
            HitRects.Clear();
        }

        if (!Shown)
        {
            return;
        }

        var camera = Camera.main;

        if (camera == null)
        {
            return;
        }

        if (_boxDm != null && _boxDm.normal.background == null)
        {
            _boxDm = _boxShared = _boxPlayer = null;   // the textures were destroyed: make them again
        }

        _boxDm ??= BoxStyle(new Color(0.75f, 0.45f, 0.05f, 0.9f));
        _boxShared ??= BoxStyle(new Color(0.15f, 0.35f, 0.75f, 0.9f));
        _boxPlayer ??= BoxStyle(new Color(0.15f, 0.55f, 0.25f, 0.9f));
        _textStyle ??= new GUIStyle(GUI.skin.box)
        {
            fontSize = 18,
            alignment = TextAnchor.UpperLeft,
            wordWrap = true,
            padding = new RectOffset(8, 8, 6, 6)
        };

        List<Note> notes;

        try
        {
            notes = HereVisible().ToList();
        }
        catch
        {
            return;
        }

        foreach (var n in notes)
        {
            var screen = camera.WorldToScreenPoint(new Vector3(n.X + 0.5f, n.Y + 0.15f, n.Z + 0.5f));

            if (screen.z <= 0)
            {
                continue;   // behind the camera
            }

            var rect = new Rect(screen.x - 17, Screen.height - screen.y - 17, 34, 34);
            HitRects.Add(rect);
            var style = n.Owner != 0 ? _boxPlayer : n.Vis == VisDmOnly ? _boxDm : _boxShared;

            if (GUI.Button(rect, n.Num.ToString(CultureInfo.InvariantCulture), style))
            {
                if (!Open.Remove(n.Id))
                {
                    Open.Add(n.Id);
                }
            }

            if (Open.Contains(n.Id))
            {
                var head = $"#{n.Num}  {n.OwnerName} · {VisName(n.Vis)}\n";
                var content = new GUIContent(head + n.Text);
                var height = _textStyle.CalcHeight(content, 320f);
                var textRect = new Rect(rect.xMax + 6, rect.y, 320f, height);
                HitRects.Add(textRect);
                GUI.Box(textRect, content, _textStyle);
            }
        }
    }

    // --- the panels (DM menu Notes tab and PC Menu Notes tab) ---------------------------------------

    private static string _text = string.Empty;
    private static int _visChoice;              // index into the two choices of this PC
    private static string _editing;            // note id being edited
    private static Vector2 _listScroll;

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        var dm = DmNetwork.IsHost;
        var choices = dm ? new[] { "DM only", "Players" } : new[] { "Just me", "All players" };
        var visValues = dm ? new[] { VisDmOnly, VisPlayers } : new[] { VisJustMe, VisAllPlayers };

        GUILayout.Label(dm
                ? "Mark a spot with a numbered note. You see every note, yours and the players'. Notes are saved in the save file."
                : "Mark a spot with a numbered note. Your note belongs to your selected hero. The DM sees every note.",
            labelStyle);
        GUILayout.Space(6);

        GUILayout.BeginHorizontal();
        if (GUILayout.Button(Shown ? "Notes on screen: ON" : "Notes on screen: OFF", buttonStyle, GUILayout.Width(260), GUILayout.Height(34)))
        {
            Shown = !Shown;
        }
        GUILayout.EndHorizontal();
        GUILayout.Space(8);

        if (CurrentLocation.Length == 0)
        {
            GUILayout.Label("Notes work on a map (the campaign map comes later).", labelStyle);
            return;
        }

        GUILayout.Label(_editing == null ? "New note:" : "Edit note:", labelStyle);
        _text = GUILayout.TextArea(_text ?? string.Empty, 500, GUILayout.Height(70));

        GUILayout.BeginHorizontal();
        _visChoice = GUILayout.Toolbar(Mathf.Clamp(_visChoice, 0, 1), choices, buttonStyle, GUILayout.Width(300), GUILayout.Height(34));
        GUILayout.Space(16);

        if (_editing == null)
        {
            if (GUILayout.Button(_placing ? "Click a spot... (Esc cancels)" : "Place note", buttonStyle, GUILayout.Width(300), GUILayout.Height(34)))
            {
                if (!_placing)
                {
                    StartPlacing(_text, visValues[_visChoice]);

                    if (_placing)
                    {
                        _text = string.Empty;
                        GUIUtility.keyboardControl = 0;
                    }
                }
            }
        }
        else
        {
            if (GUILayout.Button("Save changes", buttonStyle, GUILayout.Width(180), GUILayout.Height(34)))
            {
                if (!string.IsNullOrWhiteSpace(_text))
                {
                    DmNetwork.Send(DmNetwork.DmCommand.NoteEdit, _editing, _text.Trim(), visValues[_visChoice]);
                }

                _editing = null;
                _text = string.Empty;
                GUIUtility.keyboardControl = 0;
            }

            if (GUILayout.Button("Cancel", buttonStyle, GUILayout.Width(110), GUILayout.Height(34)))
            {
                _editing = null;
                _text = string.Empty;
                GUIUtility.keyboardControl = 0;
            }
        }

        GUILayout.EndHorizontal();
        GUILayout.Space(10);

        var notes = HereVisible().ToList();
        GUILayout.Label(notes.Count == 0 ? "No notes in this place yet." : $"Notes in this place ({notes.Count}):", labelStyle);

        _listScroll = GUILayout.BeginScrollView(_listScroll, GUILayout.MinHeight(120));

        foreach (var n in notes)
        {
            GUILayout.BeginHorizontal();
            var line = $"#{n.Num}  [{VisName(n.Vis)}]  {n.OwnerName}:  {n.Text.Replace('\n', ' ')}";
            GUILayout.Label(line.Length > 110 ? line.Substring(0, 107) + "..." : line, labelStyle, GUILayout.ExpandWidth(true));

            if (GUILayout.Button(Open.Contains(n.Id) ? "Hide text" : "Show text", buttonStyle, GUILayout.Width(120), GUILayout.Height(30)))
            {
                if (!Open.Remove(n.Id))
                {
                    Open.Add(n.Id);
                }
            }

            if (CanChange(n))
            {
                if (GUILayout.Button("Edit", buttonStyle, GUILayout.Width(70), GUILayout.Height(30)))
                {
                    _editing = n.Id;
                    _text = n.Text;
                    var index = Array.IndexOf(visValues, n.Vis);
                    _visChoice = index < 0 ? 0 : index;
                }

                if (GUILayout.Button("Delete", buttonStyle, GUILayout.Width(90), GUILayout.Height(30)))
                {
                    DmNetwork.Send(DmNetwork.DmCommand.NoteDelete, n.Id);

                    if (_editing == n.Id)
                    {
                        _editing = null;
                        _text = string.Empty;
                    }
                }
            }

            GUILayout.EndHorizontal();
        }

        GUILayout.EndScrollView();
    }
}

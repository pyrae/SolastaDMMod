using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using TA;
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
// v0.25.0 (Pyrae 12-07): phase B - every note is an AREA: a click = one square, click-and-drag = a
// rectangle of squares; the numbered box sits in its middle; the area is shaded only while the note's
// text is open. Colors: DM only yellow, DM shared blue, player green.
// Phase C - notes (and areas) anywhere on the campaign map too: the point under the mouse on the map's
// flat ground (the game's own campaign cursor finds its point the same way, CursorCampaignDefault).
// Research: `claude/map-notes-research-1206.md`.
internal static class DmNotes
{
    internal const string VariableName = "DmMod_Notes";

    // Visibility
    internal const int VisDmOnly = 0, VisPlayers = 1, VisJustMe = 2, VisAllPlayers = 3;

    // v0.25.2 marks (Pyrae 12-07): a colored rectangle on the map that everyone sees, a visual marker
    // for the party, no text. Stored as a note whose Vis is VisMark + the color's index (so saves,
    // commands and deleting work exactly like notes). The DM and the players can draw them; the X in the
    // top-right corner deletes (DM: any mark, a player: his own hero's).
    internal const int VisMark = 10;
    internal static readonly string[] MarkColorNames = { "red", "orange", "yellow", "green", "blue", "purple" };
    private static readonly Color[] MarkColors =
    {
        new(0.85f, 0.1f, 0.1f), new(0.95f, 0.5f, 0.05f), new(0.95f, 0.85f, 0.1f),
        new(0.15f, 0.7f, 0.2f), new(0.15f, 0.4f, 0.9f), new(0.6f, 0.2f, 0.8f)
    };
    internal static bool IsMark(Note n) => n.Vis >= VisMark;
    private static Color MarkColor(int vis) => MarkColors[Mathf.Clamp(vis - VisMark, 0, MarkColors.Length - 1)];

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
        public int X2 = int.MinValue, Z2 = int.MinValue;   // v0.25.0: the area's far corner square (location maps)
        public float FX, FY, FZ, FX2, FZ2;                 // v0.25.0: campaign-map area (world units)

        public bool OnCampaign => Location == CampaignKey;
        public int MinX => Math.Min(X, X2 == int.MinValue ? X : X2);
        public int MaxX => Math.Max(X, X2 == int.MinValue ? X : X2);
        public int MinZ => Math.Min(Z, Z2 == int.MinValue ? Z : Z2);
        public int MaxZ => Math.Max(Z, Z2 == int.MinValue ? Z : Z2);
    }

    internal const string CampaignKey = "@campaign-map";

    private static string _cachedRaw;
    private static List<Note> _cache = new();

    internal static bool Shown = true;               // this PC: draw the boxes
    internal static bool MarksShown = true;          // v0.25.2: this PC: draw the marks (Pyrae: separate switch)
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
            catch (Exception ex)
            {
                DmErrors.Report("Notes", "reading notes", ex);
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
        catch (Exception ex)
        {
            DmErrors.Report("Notes", "a damaged note text", ex);
            return string.Empty;
        }
    }

    private static string Encode(List<Note> notes) =>
        string.Join("\n", notes.Select(n => string.Join("\t",
            n.Id, B64(n.Location), n.X.ToString(CultureInfo.InvariantCulture), n.Y.ToString(CultureInfo.InvariantCulture),
            n.Z.ToString(CultureInfo.InvariantCulture), n.Owner.ToString(CultureInfo.InvariantCulture), B64(n.OwnerName),
            n.Vis.ToString(CultureInfo.InvariantCulture), n.Num.ToString(CultureInfo.InvariantCulture), B64(n.Text),
            (n.X2 == int.MinValue ? n.X : n.X2).ToString(CultureInfo.InvariantCulture), (n.Z2 == int.MinValue ? n.Z : n.Z2).ToString(CultureInfo.InvariantCulture),
            F(n.FX), F(n.FY), F(n.FZ), F(n.FX2), F(n.FZ2))));

    private static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static float PF(string[] f, int i) =>
        i < f.Length && float.TryParse(f[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0f;

    private static int PI(string[] f, int i, int fallback) =>
        i < f.Length && int.TryParse(f[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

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
                    Num = int.Parse(f[8], CultureInfo.InvariantCulture), Text = UnB64(f[9]),
                    X2 = PI(f, 10, int.Parse(f[2], CultureInfo.InvariantCulture)), Z2 = PI(f, 11, int.Parse(f[4], CultureInfo.InvariantCulture)),
                    FX = PF(f, 12), FY = PF(f, 13), FZ = PF(f, 14), FX2 = PF(f, 15), FZ2 = PF(f, 16)
                });
            }
            catch (Exception ex)
            {
                DmErrors.Report("Notes", "a damaged note was skipped", ex);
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
            catch (Exception ex)
            {
                DmErrors.Report("Notes", "finding the current map", ex);
                return string.Empty;
            }
        }
    }

    // v0.25.0: where notes are placed / listed right now - this location, or the campaign map.
    internal static string PlaceKey => DmTravel.OnCampaignMap ? CampaignKey : CurrentLocation;

    private static GameLocationCharacter HeroByGuid(long guid)
    {
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();
        return service?.PartyCharacters?.FirstOrDefault(c => c?.RulesetCharacter != null && (long)c.RulesetCharacter.Guid == guid);
    }

    private static bool ControlsHero(long guid)
    {
        if (guid == 0)
        {
            return false;
        }

        var onMap = HeroByGuid(guid);

        if (onMap != null)
        {
            return DmRolls.LocalControls(onMap);
        }

        // v0.25.0: on the campaign map heroes aren't map characters - the campaign party says who controls whom.
        try
        {
            var me = ServiceRepository.GetService<IPlayerControllerService>()?.ActivePlayerController;
            var party = Gui.GameCampaign?.Party;
            return me != null && party != null
                   && party.CharactersList.Any(c => c?.RulesetCharacter != null && (long)c.RulesetCharacter.Guid == guid && c.ControllerId == me.ControllerId);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Notes", "finding who controls a hero", ex);
            return false;
        }
    }

    internal static bool CanSee(Note n) =>
        DmNetwork.IsHost || n.Vis >= VisMark || n.Vis == VisPlayers || n.Vis == VisAllPlayers || (n.Vis == VisJustMe && ControlsHero(n.Owner));

    internal static bool CanChange(Note n) => DmNetwork.IsHost ? true : n.Owner != 0 && ControlsHero(n.Owner);

    internal static IEnumerable<Note> HereVisible()
    {
        var here = PlaceKey;
        return here.Length == 0 ? Enumerable.Empty<Note>() : All.Where(n => n.Location == here && !IsMark(n) && CanSee(n)).OrderBy(n => n.Num);
    }

    internal static IEnumerable<Note> HereMarks()
    {
        var here = PlaceKey;
        return here.Length == 0 ? Enumerable.Empty<Note>() : All.Where(n => n.Location == here && IsMark(n)).OrderBy(n => n.Num);
    }

    // The player's own hero for a new note: the selected hero he controls, else his first one; on the
    // campaign map, his first hero in the campaign party. (guid, name); guid 0 = none.
    private static (long, string) MyHero()
    {
        if (DmTravel.OnCampaignMap)
        {
            try
            {
                var me = ServiceRepository.GetService<IPlayerControllerService>()?.ActivePlayerController;
                var mine = Gui.GameCampaign?.Party?.CharactersList?.FirstOrDefault(c =>
                    me != null && c?.RulesetCharacter is RulesetCharacterHero && c.ControllerId == me.ControllerId);
                return mine == null ? (0, string.Empty) : ((long)mine.RulesetCharacter.Guid, mine.RulesetCharacter.Name);
            }
            catch (Exception ex)
            {
                DmErrors.Report("Notes", "finding the player's hero", ex);
                return (0, string.Empty);
            }
        }

        var selection = ServiceRepository.GetService<IGameLocationSelectionService>();
        var selected = selection?.SelectedCharacters?.FirstOrDefault(c => DmRolls.LocalControls(c) && c.RulesetCharacter is RulesetCharacterHero);
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();
        var hero = selected ?? service?.PartyCharacters?.FirstOrDefault(c => DmRolls.LocalControls(c) && c.RulesetCharacter is RulesetCharacterHero);
        return hero == null ? (0, string.Empty) : ((long)hero.RulesetCharacter.Guid, hero.Name);
    }

    internal static string VisName(int vis) => vis switch
    {
        VisDmOnly => "DM only",
        VisPlayers => "Players",
        VisJustMe => "Just me",
        >= VisMark => "mark " + MarkColorNames[Mathf.Clamp(vis - VisMark, 0, MarkColorNames.Length - 1)],
        _ => "All players"
    };

    // --- network: received on every PC ---------------------------------------------------

    internal static void OnAdd(string sender, string id, string location, int[] xyz, long owner, string ownerName, int vis, string text,
        int[] far = null, float[] world = null)
    {
        var notes = new List<Note>(All);

        if (notes.Any(n => n.Id == id))
        {
            return;
        }

        var num = notes.Where(n => n.Location == location && IsMark(n) == (vis >= VisMark)).Select(n => n.Num).DefaultIfEmpty(0).Max() + 1;
        notes.Add(new Note
        {
            Id = id, Location = location, X = xyz[0], Y = xyz[1], Z = xyz[2], Owner = owner, OwnerName = ownerName,
            Vis = vis, Num = num, Text = text,
            X2 = far != null && far.Length >= 2 ? far[0] : xyz[0], Z2 = far != null && far.Length >= 2 ? far[1] : xyz[2],
            FX = W(world, 0), FY = W(world, 1), FZ = W(world, 2), FX2 = W(world, 3), FZ2 = W(world, 4)
        });
        Store(notes);
        Main.Log($"{(vis >= VisMark ? "Marks" : "Notes")}: #{num} added by {sender} ({ownerName}, {VisName(vis)}) at {location} {xyz[0]},{xyz[1]},{xyz[2]}"
                 + (location == CampaignKey ? $" (campaign map {W(world, 0):0.#},{W(world, 2):0.#} to {W(world, 3):0.#},{W(world, 4):0.#})" : far != null ? $" to {far[0]},{far[1]}" : string.Empty)
                 + $": {text}");
    }

    private static float W(float[] world, int i) => world != null && i < world.Length ? world[i] : 0f;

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
            OwnerName = note.OwnerName, Vis = vis, Num = note.Num, Text = text, X2 = note.X2, Z2 = note.Z2,
            FX = note.FX, FY = note.FY, FZ = note.FZ, FX2 = note.FX2, FZ2 = note.FZ2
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
        Main.Log($"{(IsMark(note) ? "Marks" : "Notes")}: #{note.Num} ({VisName(note.Vis)}) at {note.Location} deleted by {sender}.");
    }

    // --- placing ---------------------------------------------------------------------------

    private static bool _placing;
    private static bool _clickReady;
    private static bool _reopenMenu;   // v0.24.1: the DM menu was closed for the click (main screen) - reopen it after
    private static string _placeText = string.Empty;
    private static int _placeVis;

    // v0.25.0 drag: press = first corner, release = far corner (a plain click = one square).
    private static bool _dragging;
    private static int3 _startCell, _curCell;
    private static Vector3 _startPoint, _curPoint;
    private static bool _hoverValid;

    internal static bool IsTargeting => _placing;

    private static void StartPlacing(string text, int vis)
    {
        var mark = vis >= VisMark;

        if (!mark && string.IsNullOrWhiteSpace(text))
        {
            DmOverlay.Show("Type the note first.");
            return;
        }

        if (PlaceKey.Length == 0)
        {
            DmOverlay.Show("Notes can be placed on a map or on the campaign map.");
            return;
        }

        _placing = true;
        _clickReady = false;
        _dragging = false;
        _placeText = mark ? string.Empty : text.Trim();
        _placeVis = vis;

        // v0.24.1 (Pyrae 12-06 test: no box appeared): on the main screen the open DM menu swallows
        // every map click (DmSpawnMenu.CoversMap) - get it out of the way like the other map tools do.
        _reopenMenu = DmNetwork.IsHost && DmSpawnMenu.CoversMap;
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show(mark
            ? $"Click and drag a rectangle for the {MarkColorNames[vis - VisMark]} mark (a click = one square). Right-click or Esc cancels."
            : DmTravel.OnCampaignMap
            ? "Click a spot on the campaign map for the note, or click and drag an area. Right-click or Esc cancels."
            : "Click a square for the note, or click and drag an area (also works on the open map). Right-click or Esc cancels.");
        Main.Log($"{(mark ? "Marks" : "Notes")}: waiting for a click or drag to place a {VisName(vis)} note on {(DmTravel.OnCampaignMap ? "the campaign map" : PlaceKey)}.");
    }

    private static Camera MainCamera()
    {
        try
        {
            return ServiceRepository.GetService<ICameraService>()?.MainCamera ?? Camera.main;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Notes", "finding the camera", ex);
            return Camera.main;
        }
    }

    // What is under the mouse right now: a map square, or a point on the campaign map's flat ground.
    private static bool Hovered(out int3 cell, out Vector3 point)
    {
        cell = default;
        point = default;

        if (DmTravel.OnCampaignMap)
        {
            var map = Gui.Game?.WorldCampaign?.WorldMap;
            var camera = MainCamera();

            if (map == null || camera == null)
            {
                return false;
            }

            var plane = new Plane(Vector3.up, map.transform.position);
            var ray = camera.ScreenPointToRay(Input.mousePosition);

            if (!plane.Raycast(ray, out var distance))
            {
                return false;
            }

            point = ray.GetPoint(distance);
            return true;
        }

        if (ServiceRepository.GetService<ICursorService>()?.CurrentCursor is CursorLocation location && location.HoveredLocationSectorID.IsValid)
        {
            cell = location.HoveredLocation;
            return true;
        }

        return false;
    }

    internal static void Update()
    {
        if (!_placing)
        {
            return;
        }

        if (Input.GetKeyDown(KeyCode.Escape))
        {
            Cancel();
            return;
        }

        if (!Input.GetMouseButton(0) && !_dragging)
        {
            _clickReady = true;
        }

        _hoverValid = Hovered(out var cell, out var point);
        var overUi = DmMonitor.MouseOnMonitor || DmToolbar.IsMouseOver() || IsMouseOver() || DmPlayerMenu.IsMouseOver()
                     || DmSpawnMenu.IsMouseOverMenu() || DmLog.IsMouseOver();

        if (!_dragging)
        {
            if (_clickReady && Input.GetMouseButtonDown(0) && !overUi)
            {
                if (!_hoverValid)
                {
                    DmOverlay.Show(DmTravel.OnCampaignMap ? "Click on the map." : "No floor under the mouse - pick another spot.");
                    return;
                }

                _dragging = true;
                _startCell = _curCell = cell;
                _startPoint = _curPoint = point;
            }

            return;
        }

        if (_hoverValid)
        {
            _curCell = cell;
            _curPoint = point;
        }

        if (!Input.GetMouseButton(0))
        {
            Finish();
        }
    }

    private static void Finish()
    {
        _dragging = false;
        _placing = false;
        var (owner, ownerName) = DmNetwork.IsHost ? (0L, "DM") : MyHero();

        if (!DmNetwork.IsHost && owner == 0)
        {
            DmOverlay.Show(_placeVis >= VisMark ? "You need a hero of your own to draw a mark." : "You need a hero of your own to place a note.");
            ReopenMenu();
            return;
        }

        var id = Guid.NewGuid().ToString("N");

        if (DmTravel.OnCampaignMap)
        {
            DmNetwork.Send(DmNetwork.DmCommand.NoteAdd, id, CampaignKey, new[] { 0, 0, 0 }, owner, ownerName, _placeVis, _placeText,
                new[] { 0, 0 }, new[] { _startPoint.x, _startPoint.y, _startPoint.z, _curPoint.x, _curPoint.z });
            Main.Log($"Notes: campaign-map note sent ({VisName(_placeVis)}) {_startPoint.x:0.#},{_startPoint.z:0.#} to {_curPoint.x:0.#},{_curPoint.z:0.#}.");
        }
        else
        {
            DmNetwork.Send(DmNetwork.DmCommand.NoteAdd, id, CurrentLocation, new[] { _startCell.x, _startCell.y, _startCell.z }, owner, ownerName,
                _placeVis, _placeText, new[] { _curCell.x, _curCell.z }, new float[5]);
            Main.Log($"Notes: note sent ({VisName(_placeVis)}) squares {_startCell.x},{_startCell.z} to {_curCell.x},{_curCell.z} (floor {_startCell.y}).");
        }

        ReopenMenu();
    }

    private static void Cancel()
    {
        _placing = false;
        _dragging = false;
        DmOverlay.Show(_placeVis >= VisMark ? "Mark cancelled." : "Note cancelled.");
        ReopenMenu();
    }

    // The game's own click handling is held back while placing (the press, drag and release are
    // read in Update), so the party doesn't walk there and no selection box starts.
    internal static bool HandleMapClick(Cursor cursor, bool isMainClick) => _placing;

    internal static bool HandleRightClick()
    {
        if (!_placing)
        {
            return false;
        }

        Cancel();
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
        if (HitRects.Count == 0)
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

    // v0.25.0 colors (Pyrae 12-07): DM only yellow, DM shared blue, player green.
    private static readonly Color DmOnlyColor = new(0.95f, 0.8f, 0.05f, 0.92f);
    private static readonly Color SharedColor = new(0.15f, 0.35f, 0.75f, 0.92f);
    private static readonly Color PlayerColor = new(0.15f, 0.55f, 0.25f, 0.92f);

    private static Color ColorOf(Note n) => n.Vis >= VisMark ? MarkColor(n.Vis) : n.Owner != 0 ? PlayerColor : n.Vis == VisDmOnly ? DmOnlyColor : SharedColor;

    private static Material _shadeMaterial;

    // The area's four ground corners in the world (location squares, or campaign-map points).
    private static Vector3[] Corners(Note n)
    {
        if (n.OnCampaign)
        {
            float x0 = Math.Min(n.FX, n.FX2), x1 = Math.Max(n.FX, n.FX2), z0 = Math.Min(n.FZ, n.FZ2), z1 = Math.Max(n.FZ, n.FZ2);
            const float minSize = 0.6f;   // a plain click still gets a small square

            if (x1 - x0 < minSize)
            {
                var c = (x0 + x1) / 2f;
                x0 = c - minSize / 2f;
                x1 = c + minSize / 2f;
            }

            if (z1 - z0 < minSize)
            {
                var c = (z0 + z1) / 2f;
                z0 = c - minSize / 2f;
                z1 = c + minSize / 2f;
            }

            var y = n.FY + 0.05f;
            return new[] { new Vector3(x0, y, z0), new Vector3(x1, y, z0), new Vector3(x1, y, z1), new Vector3(x0, y, z1) };
        }

        var fy = n.Y + 0.06f;
        return new[]
        {
            new Vector3(n.MinX, fy, n.MinZ), new Vector3(n.MaxX + 1, fy, n.MinZ),
            new Vector3(n.MaxX + 1, fy, n.MaxZ + 1), new Vector3(n.MinX, fy, n.MaxZ + 1)
        };
    }

    private static Vector3 Center(Vector3[] corners) => (corners[0] + corners[2]) / 2f + new Vector3(0f, 0.1f, 0f);

    // A lightly shaded area on the ground, drawn on top of the screen like the boxes (so it also shows
    // on the location map, which is the same scene seen from above).
    private static void Shade(Camera camera, Vector3[] corners, Color color, float fill = 0.28f)
    {
        if (Event.current.type != EventType.Repaint)
        {
            return;
        }

        var screen = new Vector3[4];

        for (var i = 0; i < 4; i++)
        {
            screen[i] = camera.WorldToScreenPoint(corners[i]);

            if (screen[i].z <= 0)
            {
                return;   // part of it behind the camera
            }
        }

        if (_shadeMaterial == null)
        {
            _shadeMaterial = new Material(Shader.Find("Hidden/Internal-Colored")) { hideFlags = HideFlags.HideAndDontSave };
            _shadeMaterial.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
            _shadeMaterial.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            _shadeMaterial.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
            _shadeMaterial.SetInt("_ZWrite", 0);
            _shadeMaterial.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
        }

        _shadeMaterial.SetPass(0);
        GL.PushMatrix();
        GL.LoadPixelMatrix();
        GL.Begin(GL.QUADS);
        GL.Color(new Color(color.r, color.g, color.b, fill));

        foreach (var p in screen)
        {
            GL.Vertex3(p.x, p.y, 0f);
        }

        GL.End();

        // Outline.
        GL.Begin(GL.LINES);
        GL.Color(new Color(color.r, color.g, color.b, 0.9f));

        for (var i = 0; i < 4; i++)
        {
            var a = screen[i];
            var b = screen[(i + 1) % 4];
            GL.Vertex3(a.x, a.y, 0f);
            GL.Vertex3(b.x, b.y, 0f);
        }

        GL.End();
        GL.PopMatrix();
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

        var camera = MainCamera();

        if (camera == null)
        {
            return;
        }

        // The area being dragged right now (this PC), shown even with notes switched off.
        if (_placing && _dragging)
        {
            var preview = new Note
            {
                Location = DmTravel.OnCampaignMap ? CampaignKey : CurrentLocation,
                X = _startCell.x, Y = _startCell.y, Z = _startCell.z, X2 = _curCell.x, Z2 = _curCell.z,
                FX = _startPoint.x, FY = _startPoint.y, FZ = _startPoint.z, FX2 = _curPoint.x, FZ2 = _curPoint.z,
                Owner = DmNetwork.IsHost ? 0 : 1, Vis = _placeVis
            };
            Shade(camera, Corners(preview), ColorOf(preview));
        }

        if (MarksShown)
        {
            DrawMarks(camera);
        }

        if (!Shown)
        {
            return;
        }

        if (_boxDm != null && _boxDm.normal.background == null)
        {
            _boxDm = _boxShared = _boxPlayer = null;   // the textures were destroyed: make them again
        }

        if (_boxDm == null)
        {
            _boxDm = BoxStyle(DmOnlyColor);
            _boxDm.normal.textColor = Color.black;   // black on yellow reads better
            _boxDm.hover.textColor = new Color(0.45f, 0f, 0.45f);
            _boxDm.active.textColor = _boxDm.hover.textColor;
        }

        _boxShared ??= BoxStyle(SharedColor);
        _boxPlayer ??= BoxStyle(PlayerColor);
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
        catch (Exception ex)
        {
            DmErrors.Report("Notes", "listing notes", ex);
            return;
        }

        // Shading first (under the boxes), only for notes whose text is open.
        foreach (var n in notes)
        {
            if (Open.Contains(n.Id))
            {
                Shade(camera, Corners(n), ColorOf(n));
            }
        }

        foreach (var n in notes)
        {
            var screen = camera.WorldToScreenPoint(Center(Corners(n)));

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

    // Marks: shown to everyone (each PC can switch them off with "Marks on screen"). The X in the
    // top-right corner (on screen) deletes; only shown to whoever may delete it.
    private static GUIStyle _xStyle;

    private static void DrawMarks(Camera camera)
    {
        List<Note> marks;

        try
        {
            marks = HereMarks().ToList();
        }
        catch (Exception ex)
        {
            DmErrors.Report("Notes", "listing marks", ex);
            return;
        }

        if (marks.Count == 0)
        {
            return;
        }

        if (_xStyle != null && _xStyle.normal.background == null)
        {
            _xStyle = null;   // textures destroyed on a map load
        }

        _xStyle ??= BoxStyle(new Color(0.1f, 0.1f, 0.1f, 0.9f));

        foreach (var n in marks)
        {
            var corners = Corners(n);
            Shade(camera, corners, MarkColor(n.Vis));

            if (!CanChange(n))
            {
                continue;
            }

            var screen = corners.Select(c => camera.WorldToScreenPoint(c)).ToArray();

            if (screen.Any(p => p.z <= 0))
            {
                continue;
            }

            // Top-right on screen: the corner furthest up-and-right.
            var tr = screen.OrderByDescending(p => p.x + p.y).First();
            var rect = new Rect(tr.x - 30, Screen.height - tr.y + 2, 28, 28);
            HitRects.Add(rect);

            if (GUI.Button(rect, "X", _xStyle))
            {
                DmNetwork.Send(DmNetwork.DmCommand.NoteDelete, n.Id);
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

        GUILayout.Space(12);

        if (GUILayout.Button(MarksShown ? "Marks on screen: ON" : "Marks on screen: OFF", buttonStyle, GUILayout.Width(260), GUILayout.Height(34)))
        {
            MarksShown = !MarksShown;
        }
        GUILayout.EndHorizontal();
        GUILayout.Space(8);

        if (PlaceKey.Length == 0)
        {
            GUILayout.Label("Notes work on a map or on the campaign map.", labelStyle);
            return;
        }

        GUILayout.Label(_editing == null ? "New note:" : "Edit note:", labelStyle);
        _text = GUILayout.TextArea(_text ?? string.Empty, 500, GUILayout.Height(70));

        GUILayout.BeginHorizontal();
        _visChoice = GUILayout.Toolbar(Mathf.Clamp(_visChoice, 0, 1), choices, buttonStyle, GUILayout.Width(300), GUILayout.Height(34));
        GUILayout.Space(16);

        if (_editing == null)
        {
            if (GUILayout.Button(_placing ? "Click or drag on the map... (Esc cancels)" : "Place note", buttonStyle, GUILayout.Width(300), GUILayout.Height(34)))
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
        GUILayout.Label(notes.Count == 0
            ? (DmTravel.OnCampaignMap ? "No notes on the campaign map yet." : "No notes in this place yet.")
            : (DmTravel.OnCampaignMap ? $"Notes on the campaign map ({notes.Count}):" : $"Notes in this place ({notes.Count}):"), labelStyle);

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
        DrawMarksPanel(labelStyle, buttonStyle);
    }

    private static int _markColor;

    private static void DrawMarksPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        GUILayout.Space(14);
        GUILayout.Label("MARKS  - a colored rectangle everyone sees, to point things out to the party. Click the X on a mark to delete it.", labelStyle);

        GUILayout.BeginHorizontal();
        GUILayout.Label("Color", labelStyle, GUILayout.Width(70));
        var old = GUI.backgroundColor;

        for (var i = 0; i < MarkColorNames.Length; i++)
        {
            GUI.backgroundColor = MarkColors[i];
            var on = _markColor == i;

            if (GUILayout.Button(on ? "► " + MarkColorNames[i] : MarkColorNames[i], buttonStyle, GUILayout.Width(120), GUILayout.Height(32)))
            {
                _markColor = i;
            }
        }

        GUI.backgroundColor = old;
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();

        if (GUILayout.Button(_placing && _placeVis >= VisMark ? "Click and drag on the map... (Esc cancels)" : "Draw mark", buttonStyle, GUILayout.Width(360), GUILayout.Height(34)))
        {
            if (!_placing)
            {
                StartPlacing(string.Empty, VisMark + _markColor);
                GUIUtility.keyboardControl = 0;
            }
        }

        var marks = HereMarks().ToList();
        GUILayout.Label(marks.Count == 0 ? "  No marks here." : $"  Marks here: {marks.Count}", labelStyle);
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        foreach (var n in marks)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"  Mark {n.Num}  {MarkColorNames[Mathf.Clamp(n.Vis - VisMark, 0, MarkColorNames.Length - 1)]}  by {n.OwnerName}", labelStyle, GUILayout.ExpandWidth(true));

            if (CanChange(n) && GUILayout.Button("Delete", buttonStyle, GUILayout.Width(90), GUILayout.Height(30)))
            {
                DmNetwork.Send(DmNetwork.DmCommand.NoteDelete, n.Id);
            }

            GUILayout.EndHorizontal();
        }
    }
}

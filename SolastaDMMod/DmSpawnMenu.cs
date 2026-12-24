using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TA;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SolastaDMMod;

// The DM menu (host only; toolbar "DM menu" button or Ctrl+Shift+U; always open on the DM's second
// monitor). Tabs: Spawn mobs | Party | Cast spell | Traps | Teleport | Control | Items | Rolls | Travel | Settings;
// the other tabs are drawn by their own classes (DmSideline, DmSpellTool, DmTraps, DmTeleport,
// DmControl, DmItems, DmSettings, DmTravel). On the campaign map only the Travel tab works (v0.21.0).
// This file draws the window and the Spawn monsters tab:
//   1. Pick a monster from the full alphabetical list (search box + Challenge Rating and Type filters).
//   2. Choose how many and the surprise setting.
//   3. Press "Place on map", then click a spot: the group appears there, spread around that spot.
// Right-click or Esc cancels placement; Esc or Close shuts the menu.
//
// While the menu is open the game's own keys are switched off, so typing in the search box
// doesn't move the camera or open game screens, and clicks on the menu don't reach the map.
internal static class DmSpawnMenu
{
    internal const int MaxCount = 20;

    private sealed class Entry
    {
        public string Name;          // database name (sent over the network)
        public string Title;         // what the DM sees
        public float Cr;
        public string CrText;
        public string Type;
        public int Ac;
        public int Hp;
        public MonsterDefinition Definition;
        public bool Child;               // shown indented under its standard monster
        public string Note = string.Empty;
        public string Tip;
        public string List;              // Dungeon Maker list: Monsters / NPCs / Story & summons
        public string Faction;           // Hostile monsters / Neutral monsters / Party / Other (story factions)
    }

    private static List<Entry> _all;
    private static List<Entry> _filtered = new();
    private static List<string> _crOptions = new();
    private static List<string> _typeOptions = new();

    private static bool _open;
    private static string _search = string.Empty;
    private static string _lastSearch;
    private static string _crFilter = "All";
    private static string _typeFilter = "All";
    private static bool _filtersChanged = true;
    private static int _openDropdown;            // 0 none, 1 CR, 2 type, 3 list, 4 faction
    private static string _listFilter = "All";
    private static int _notOwned;                 // v0.26.4: monsters left out (DLC this game doesn't have)
    private static string _factionFilter = "All";
    private static Rect _dropdownButtonRect;      // the open filter's button (menu-area coordinates)
    private static GUIStyle _filterStyle;
    private static readonly List<string> ListOptions = new() { "All", "Monsters", "NPCs", "Story & summons" };
    private static readonly List<string> FactionOptions = new() { "All", "Hostile monsters", "Neutral monsters", "Party", "Other (story factions)" };
    private static int _tab;                     // 0 Spawn mobs, 1 Party, 2 Cast spell, 3 Traps, 4 Teleport, 5 Control, 6 Items, 7 Rolls, 8 Travel, 9 Settings
    internal const int CastTab = 2;
    internal const int TrapsTab = 3;
    internal const int TeleportTab = 4;
    internal const int ControlTab = 5;
    internal const int ItemsTab = 6;
    internal const int RollsTab = 7;      // v0.22.0 rolls for the player characters (DmRolls)
    internal const int TimeTab = 8;       // v0.23.0 tell / advance time (DmTime)
    internal const int NotesTab = 9;      // v0.24.0 map notes (DmNotes)
    internal const int TravelTab = 10;    // Pyrae 11-26: Travel before Settings; Settings always last
    internal const int SettingsTab = 11;
    internal const int LooksTab = 12;     // v0.24.3 Looks panel (DmLooksPanel) - shown right after Spawn mobs

    // Tab order on screen (index = tab id above): Looks sits next to Spawn mobs.
    private static readonly int[] TabOrder = { 0, LooksTab, 1, 2, 3, 4, 5, 6, 7, 8, NotesTab, TravelTab, SettingsTab };
    private static readonly string[] TabNames =
        { "Spawn mobs", "Edit Spawn", "Party", "Cast spell", "Traps", "Teleport", "Control", "Items", "Rolls", "Time", "Notes/Marks", "Travel", "Settings" };
    private static Vector2 _listScroll;
    private static float _rowStep = 28f;          // measured row height + spacing (v0.21.2 list drawing)
    private static float _listViewHeight = 800f;  // visible height of the list
    private static float _lastRowY = -1f;
    private static Vector2 _dropdownScroll;
    private static Entry _selected;
    private static int _count = 1;
    private static bool _focusSearch;

    // Placement mode: menu hidden, next map click places the group.
    private static bool _placing;
    private static bool _placeReady;   // becomes true once the button that started placing is released
    private static bool _oneAtATime;   // "Place one at a time": each click marks one monster's spot
    private static readonly List<int3> _marks = new();
    private static GUIStyle _markStyle;
    private static float _swallowClicksUntil;

    private static InputActionMap _disabledMap;

    private static Rect _window;
    private static readonly Vector2 MinSize = new(1400f, 560f);
    private static Vector2 _size = new(1240f, 760f);   // DM can drag the corner grip to change it
    private static bool _resizing;
    private static bool _dragging;                       // moving the window by its title strip
    private static Vector2 _dragOffset;
    private static Vector2 _pos = new(-1f, -1f);        // top-left corner; x < 0 = centre it
    private static string _layoutLoadedFor;
    private const float TitleHeight = 28f;
    private static string PrefKey => "SolastaDMMod.Menu." + DmMonitor.PrefSuffix;   // main screen / second monitor
    private static GUIStyle _titleStyle;
    private static GUIStyle _rowStyle, _rowSelectedStyle, _rowRightStyle;
    private static GUIStyle _labelStyle, _bigButtonStyle, _countStyle;

    internal static bool IsOpen => _open;
    internal static bool IsPlacing => _placing;

    // --- Opening / closing -----------------------------------------------------

    internal static void Toggle()
    {
        if (_open || _placing)
        {
            Close();
            return;
        }

        if (!DmNetwork.DmTools)
        {
            DmOverlay.Show("DM spawn menu: not in a game.");
            return;
        }

        if (!DmNetwork.IsHost)
        {
            DmOverlay.Show("DM spawn menu: only the host (DM) can spawn monsters.");
            return;
        }

        if (Gui.GameLocation == null && !DmTravel.OnCampaignMap)
        {
            DmOverlay.Show("DM menu: not on a map or the campaign map.");
            return;
        }

        BuildListIfNeeded();

        if (DmTravel.OnCampaignMap)
        {
            _tab = TravelTab;   // the only tab that works there
        }
        else if (_tab == TravelTab)
        {
            _tab = 0;           // back on a map: the map tools
        }

        _open = true;
        _focusSearch = true;
        DisableGameKeys();
    }

    // Opens the menu on a given tab (see the tab constants); used by the party wipe and Items.
    internal static void OpenOnTab(int tab)
    {
        if (_placing)
        {
            Close();
        }

        if (!_open)
        {
            Toggle();
        }

        _tab = tab;
    }

    // Opens the menu on whatever tab was last used (surprise choice).
    internal static void OpenKeepTab()
    {
        if (_placing)
        {
            Close();
        }

        if (!_open)
        {
            Toggle();
        }
    }

    // A tool that needs map clicks: the menu gets out of the way on the main screen; on the DM's
    // second monitor it doesn't cover the map, so it stays open.
    internal static void CloseForMap()
    {
        if (!DmMonitor.UiOnMonitor)
        {
            Close();
        }
    }

    // The open menu sits over the map (main screen only).
    internal static bool CoversMap => _open && !DmMonitor.UiOnMonitor;

    internal static void Close()
    {
        _open = false;
        _placing = false;
        _openDropdown = 0;
        EnableGameKeys();
    }

    private static void StartPlacing(bool oneAtATime)
    {
        if (_selected == null)
        {
            return;
        }

        _open = DmMonitor.UiOnMonitor;   // second monitor: the menu stays open while placing
        _openDropdown = 0;
        _placing = true;
        _placeReady = false;
        _oneAtATime = oneAtATime && _count > 1;
        _marks.Clear();
        EnableGameKeys();

        DmOverlay.Show(_oneAtATime
            ? $"Click a spot for each of {_count} x {_selected.Title}  (right-click or Esc: spawn the ones marked so far)"
            : $"Click a spot to place {_count} x {_selected.Title}  (right-click or Esc to cancel)");
    }

    // Called every frame (from DmOverlay.Update).
    internal static void Update()
    {
        // Game keys while the menu is open: main screen - off the whole time (as before); second
        // monitor - the menu can stay open all session, so off only while typing in a text box.
        // Re-checked every frame in case the game switches its keys back on.
        // Second monitor: the menu is always open on a map (no DM menu button there).
        if (DmMonitor.UiOnMonitor && !_open && (Gui.GameLocation != null || DmTravel.OnCampaignMap) && DmNetwork.IsHost)
        {
            BuildListIfNeeded();
            _tab = DmTravel.OnCampaignMap ? TravelTab : _tab == TravelTab ? 0 : _tab;
            _open = true;
        }

        if (_open)
        {
            if (DmMonitor.UiOnMonitor && !DmKeys.Typing)
            {
                EnableGameKeys();
            }
            else
            {
                DisableGameKeys();
            }
        }

        if (_placing && !_placeReady && !Input.GetMouseButton(0))
        {
            _placeReady = true;
        }

        if (_resizing)
        {
            if (Input.GetMouseButton(0))
            {
                var mouse = DmMonitor.UiMouse;
                // Stops at the screen edge (the window never slides the other way; Pyrae, 2026-11-08).
                _size = new Vector2(
                    Mathf.Clamp(mouse.x - _window.x + 6, MinSize.x, Mathf.Max(MinSize.x, DmMonitor.UiWidth - _window.x)),
                    Mathf.Clamp(mouse.y - _window.y + 6, MinSize.y, Mathf.Max(MinSize.y, DmMonitor.UiHeight - _window.y)));
            }
            else
            {
                _resizing = false;
                SaveLayout();
            }
        }

        if (_dragging)
        {
            if (Input.GetMouseButton(0))
            {
                _pos = DmMonitor.UiMouse - _dragOffset;
            }
            else
            {
                _dragging = false;
                SaveLayout();
            }
        }
    }

    // Leaving a map closes everything.
    internal static void ResetLocal()
    {
        if (_open || _placing)
        {
            Close();
        }
    }

    // --- Game keys on/off while the menu is open --------------------------------

    private static void DisableGameKeys()
    {
        try
        {
            var input = ServiceRepository.GetService<IInputService>() as InputManager;
            var map = input?.CurrentActionMap;

            if (map is { enabled: true })
            {
                if (_disabledMap != null && _disabledMap != map)
                {
                    _disabledMap.Enable();   // a different map now: give the old one back first
                }

                map.Disable();
                _disabledMap = map;
            }
        }
        catch (Exception ex)
        {
            DmErrors.Report("DM menu", "switching off game keys", ex);
        }
    }

    private static void EnableGameKeys()
    {
        if (_disabledMap == null)
        {
            return;
        }

        try
        {
            _disabledMap.Enable();
        }
        catch (Exception ex)
        {
            DmErrors.Report("DM menu", "switching game keys back on", ex);
        }

        _disabledMap = null;
    }

    // --- Mouse clicks on the map (called from DmInput patches) --------------------

    // Returns true if the click was used here and must not reach the game.
    internal static bool HandleMapClick(Cursor cursor, bool isMainClick)
    {
        if (CoversMap)
        {
            // The menu covers part of the screen; never let a click through while it's open.
            return true;
        }

        if (Time.realtimeSinceStartup < _swallowClicksUntil)
        {
            return true;
        }

        if (!_placing)
        {
            return false;
        }

        // Ignore the click that pressed "Place on map" (it reaches the map after the menu hides),
        // and ignore button releases: only a fresh click, after moving the mouse, places the group.
        if (!_placeReady || !isMainClick)
        {
            return true;
        }

        if (cursor is not CursorLocation locationCursor)
        {
            return true;
        }

        var positioning = ServiceRepository.GetService<IGameLocationPositioningService>();

        // The cursor only updates its position while the mouse is over walkable ground. Over the
        // void outside a room it KEEPS the last valid square the mouse passed over, so a click "way
        // outside" landed on the floor square along the wall (Pyrae's monsters 9 and 12). The cursor
        // marks that case with an invalid sector, so reject it.
        if (!locationCursor.HoveredLocationSectorID.IsValid)
        {
            DmOverlay.Show("Can't place there (no floor under the mouse) - move the mouse over the floor and click again.");
            Main.Log($"Spawn placing: no floor under the mouse (cursor {cursor?.GetType().Name}, mouse on second monitor: {DmMonitor.MouseOnMonitor})");
            return true;
        }

        // The game's own square under the mouse (it already handles floor height and wall sides;
        // replaces our HoveredPosition + 0.5 conversion from v0.6.2).
        var cell = locationCursor.HoveredLocation;

        // Reject spots a creature can't be placed on (inside or on top of a wall, empty air, an
        // occupied square) right away, instead of marking them and failing at spawn time.
        if (!TryFindStandingCell(positioning, cell, out var standCell))
        {
            DmOverlay.Show("Can't place there (wall, no floor, or occupied) - pick another spot.");
            return true;
        }

        cell = standCell;

        if (!_oneAtATime)
        {
            DmSpawn.RequestSpawn(_selected.Name, _count, new List<int3> { cell }, exactCells: false);
            FinishPlacing();
            return true;
        }

        // One at a time: mark this spot; spawn the whole group after the last one.
        if (_marks.Contains(cell))
        {
            DmOverlay.Show("That spot is already marked - pick another.");
            return true;
        }

        _marks.Add(cell);

        if (_marks.Count >= _count)
        {
            DmSpawn.RequestSpawn(_selected.Name, _marks.Count, _marks.ToList(), exactCells: true);
            FinishPlacing();
        }
        else
        {
            DmOverlay.Show($"Marked {_marks.Count} of {_count} - click the next spot  (right-click or Esc: spawn the ones marked so far)");
        }

        return true;
    }

    private static void FinishPlacing()
    {
        _placing = false;
        _marks.Clear();
        _swallowClicksUntil = Time.realtimeSinceStartup + 0.4f;
    }

    // The same test the game uses when it places characters in formation
    // (GameLocationPositioningManager.ComputeFormationPlacementPositions): try the clicked cell,
    // then one level down, then one level up; a cell counts if a creature can be placed there AND
    // stand there on real ground. Uses the game's built-in stand-in character (DummyCharacter).
    // (v0.6.4 used CanStayAtPosition_Floor, which also accepts the TOP of a wall.)
    private static readonly int[] HeightTries = { 0, -1, 1 };

    private static bool TryFindStandingCell(IGameLocationPositioningService positioning, int3 cell, out int3 found)
    {
        found = cell;

        try
        {
            var dummy = ServiceRepository.GetService<IGameLocationCharacterService>()?.DummyCharacter;

            if (dummy != null)
            {
                foreach (var dy in HeightTries)
                {
                    var tryCell = new int3(cell.x, cell.y + dy, cell.z);

                    if (positioning.CanPlaceCharacter(dummy, tryCell, CellHelpers.PlacementMode.Station)
                        && positioning.CanCharacterStayAtPosition(dummy, tryCell, groundOnly: true))
                    {
                        found = tryCell;
                        return true;
                    }
                }

                return false;
            }
        }
        catch (Exception ex)
        {
            DmErrors.Report("Spawn mobs", "standing check (using the simple floor check)", ex);
        }

        return positioning.CanStayAtPosition_Floor(cell);
    }

    internal static bool HandleRightClick()
    {
        if (!_placing && !CoversMap)
        {
            return false;
        }

        if (_placing)
        {
            if (_oneAtATime && _marks.Count > 0)
            {
                // Stop early: spawn the monsters whose spots are already marked.
                DmSpawn.RequestSpawn(_selected.Name, _marks.Count, _marks.ToList(), exactCells: true);
                FinishPlacing();
            }
            else
            {
                FinishPlacing();
                DmOverlay.Show("Placement cancelled.");
            }
        }

        return true;
    }

    // v0.24.1 diagnostic: what the list sees of the loaded campaign's custom monsters.
    private static void LogCampaignMonsters()
    {
        try
        {
            var db = DatabaseRepository.GetDatabase<MonsterDefinition>();
            var campaign = ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaign;
            var users = campaign?.UserMonsters ?? new List<UserMonster>();
            var inList = new HashSet<string>(_all.Select(e => e.Name));
            var missing = new List<string>();
            var hidden = new List<string>();
            var notListed = new List<string>();

            foreach (var u in users)
            {
                if (!db.TryGetElement(u.InternalName, out var def))
                {
                    missing.Add($"{u.InternalName} '{u.Title}'");
                }
                else if (def.GuiPresentation != null && def.GuiPresentation.Hidden)
                {
                    hidden.Add($"{u.InternalName} '{u.Title}'");
                }
                else if (!inList.Contains(u.InternalName))
                {
                    notListed.Add($"{u.InternalName} '{u.Title}'");
                }
            }

            Main.Log($"Spawn list built: {_all.Count} entries, database {db.ElementsCount}; left out (DLC this game doesn't have): {_notOwned}; campaign '{campaign?.Title}' has {users.Count} custom monsters"
                     + $"; not in the database: {(missing.Count == 0 ? "none" : string.Join(", ", missing))}"
                     + $"; hidden: {(hidden.Count == 0 ? "none" : string.Join(", ", hidden))}"
                     + $"; other not listed: {(notListed.Count == 0 ? "none" : string.Join(", ", notListed))}");
        }
        catch (Exception ex)
        {
            DmErrors.Report("Spawn mobs", "list check", ex);
        }
    }

    // --- Monster list ------------------------------------------------------------

    // v0.24.1: the list was built once per game launch and never refreshed (12-06: the three LookTest
    // monsters were in the loaded game but not in the list). Now it is rebuilt whenever the game's
    // monster database or the loaded campaign's custom monsters change (checked at most every 2 s).
    private static string _builtSignature;
    private static float _nextSignatureCheck;

    private static string CurrentSignature()
    {
        var count = DatabaseRepository.GetDatabase<MonsterDefinition>().ElementsCount;
        var campaign = ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaign;
        var names = campaign?.UserMonsters == null ? string.Empty : string.Join(",", campaign.UserMonsters.Select(u => u.InternalName));
        return $"{count}|{campaign?.Title}|{names.GetHashCode()}|edit {DmLooksPanel.EditVersion}";
    }

    private static void BuildListIfNeeded()
    {
        if (_all != null)
        {
            if (Time.realtimeSinceStartup < _nextSignatureCheck)
            {
                return;
            }

            _nextSignatureCheck = Time.realtimeSinceStartup + 2f;

            string signature;

            try
            {
                signature = CurrentSignature();
            }
            catch (Exception ex)
            {
                DmErrors.Report("Spawn mobs", "checking for changed monsters", ex);
                return;
            }

            if (signature == _builtSignature)
            {
                return;
            }

            Main.Log($"Spawn list: the game's monsters changed ({_builtSignature} -> {signature}) - rebuilding the list.");
            _all = null;
        }

        try
        {
            _builtSignature = CurrentSignature();
        }
        catch (Exception ex)
        {
            DmErrors.Report("Spawn mobs", "checking for changed monsters", ex);
            _builtSignature = null;
        }

        _nextSignatureCheck = Time.realtimeSinceStartup + 2f;
        _filtersChanged = true;

        var families = DatabaseRepository.GetDatabase<CharacterFamilyDefinition>();
        _all = new List<Entry>();

        _notOwned = 0;

        foreach (var monster in DatabaseRepository.GetDatabase<MonsterDefinition>())
        {
            if (monster == null || (monster.GuiPresentation != null && monster.GuiPresentation.Hidden))
            {
                continue;
            }

            // v0.26.4 (Pyrae 12-11): only creatures from content this game has - the game's own check
            // (the host's DLCs in multiplayer, this PC's in single player), as the Dungeon Maker does.
            if (!monster.IsContentAvailable)
            {
                _notOwned++;
                continue;
            }

            string title;

            try
            {
                title = Gui.Localize(monster.GuiPresentation.Title);
            }
            catch
            {
                // Safe to ignore: only a name is missing, and the game's internal name is shown instead.
                title = null;
            }

            if (string.IsNullOrWhiteSpace(title) || title.Contains("/&"))
            {
                title = monster.Name;
            }

            var familyName = monster.CharacterFamily ?? string.Empty;
            var family = families.GetElement(familyName, allowFail: true);
            var type = family != null ? family.FormatTitle() : familyName;

            if (string.IsNullOrWhiteSpace(type) || type.Contains("/&"))
            {
                type = familyName;
            }

            _all.Add(new Entry
            {
                Name = monster.Name,
                Title = title.Trim(),
                Cr = monster.ChallengeRating,
                CrText = FormatCr(monster.ChallengeRating),
                Type = type,
                Ac = monster.ArmorClass,
                Hp = monster.StandardHitPoints,
                Definition = monster,
                List = monster.DungeonMakerPresence switch
                {
                    MonsterDefinition.DungeonMaker.Monster => "Monsters",
                    MonsterDefinition.DungeonMaker.NPC => "NPCs",
                    _ => "Story & summons"
                },
                Faction = monster.DefaultFaction switch
                {
                    "HostileMonsters" => "Hostile monsters",
                    "NeutralMonsters" or "Neutral" => "Neutral monsters",
                    "Party" => "Party",
                    _ => "Other (story factions)"
                }
            });
        }

        _all = Arrange(_all);
        LogCampaignMonsters();
        _crOptions = new[] { "All" }.Concat(_all.Select(e => e.Cr).Distinct().OrderBy(c => c).Select(FormatCr)).ToList();
        _typeOptions = new[] { "All" }.Concat(_all.Select(e => e.Type).Where(t => t.Length > 0).Distinct()
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)).ToList();

    }

    // Story / summon / wild-shape copies go indented under their standard monster (Pyrae, 2026-11-08).
    // Group = the monster the game names as its "bestiary reference" (its standard version), else
    // the same display name. Main entry: in the Dungeon Maker's monster list first, then NPC list,
    // then not in the Dungeon Maker at all (story-only); a copy that points to a standard version
    // never leads; base game before DLC before Unfinished Business. Children show their internal
    // name and why they differ; the hover box says where each comes from.
    private static List<Entry> Arrange(List<Entry> entries)
    {
        var byName = entries.ToDictionary(e => e.Name);
        var campaign = new HashSet<string>(
            ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaign?.UserMonsters?.Select(u => u.InternalName)
            ?? Enumerable.Empty<string>());

        string GroupKey(Entry e)
        {
            var reference = e.Definition.BestiaryReference;
            return reference != null && byName.TryGetValue(reference.Name, out var standard) ? standard.Title : e.Title;
        }

        int Presence(Entry e) => e.Definition.DungeonMakerPresence switch
        {
            MonsterDefinition.DungeonMaker.Monster => 0,
            MonsterDefinition.DungeonMaker.NPC => 1,
            _ => 2
        };

        int Pack(Entry e) => e.Definition.ContentPack == GamingPlatformDefinitions.ContentPack.BaseGame ? 0
            : (int)e.Definition.ContentPack == 9999 ? 2 : 1;

        var parent = new Dictionary<Entry, Entry>();

        foreach (var group in entries.GroupBy(GroupKey).Where(g => g.Count() > 1))
        {
            var main = group
                .OrderBy(e => campaign.Contains(e.Name) ? 1 : 0)
                .ThenBy(Presence)
                .ThenBy(e => e.Definition.BestiaryReference != null ? 1 : 0)
                .ThenBy(Pack)
                .ThenBy(e => e.Name.Length)
                .First();

            foreach (var other in group.Where(e => e != main))
            {
                parent[other] = main;
            }
        }

        foreach (var e in entries)
        {
            e.Child = parent.ContainsKey(e);
            var tags = new List<string>();

            if (e.Child)
            {
                tags.Add(e.Name);
            }

            if (campaign.Contains(e.Name))
            {
                tags.Add("your campaign");
            }
            else if (e.Child)
            {
                switch (Presence(e))
                {
                    case 1:
                        tags.Add("NPC");
                        break;
                    case 2:
                        tags.Add("story-only");
                        break;
                }
            }

            if (DmLooks.LookFor(e.Definition) != null)
            {
                tags.Add("look");   // v0.24.3: a [look: ...] tag or a Looks panel save
            }

            if (e.Name.StartsWith("DmLook_", StringComparison.Ordinal))
            {
                tags.Add("saved in Edit Spawn");
            }

            e.Note = tags.Count > 0 ? "  [" + string.Join(" · ", tags) + "]" : string.Empty;
            e.Tip = MonsterTip(e, parent.TryGetValue(e, out var p) ? p : null, campaign.Contains(e.Name));
        }

        var result = new List<Entry>();

        foreach (var main in entries.Where(e => !e.Child).OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(main);
            result.AddRange(entries.Where(e => parent.TryGetValue(e, out var p) && p == main)
                .OrderBy(Presence).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name));
        }

        return result;
    }

    private static string MonsterTip(Entry e, Entry standard, bool campaign)
    {
        var m = e.Definition;
        var presence = m.DungeonMakerPresence switch
        {
            MonsterDefinition.DungeonMaker.Monster => "in the Dungeon Maker's monster list",
            MonsterDefinition.DungeonMaker.NPC => "in the Dungeon Maker's NPC list",
            _ => "not in the Dungeon Maker (story-only / summon / wild shape)"
        };

        var lines = new List<string>
        {
            $"<b>{e.Title}</b>   ({e.Name})",
            DmTooltip.Source(m.ContentPack, campaign),
            $"CR {e.CrText}, {e.Type}, AC {e.Ac}, HP {e.Hp}",
            presence + (string.IsNullOrEmpty(m.DefaultFaction) ? string.Empty : $"; faction {m.DefaultFaction}")
        };

        if (standard != null)
        {
            lines.Add($"Version of: {standard.Title}  ({standard.Name})");
        }

        var look = DmLooks.LookFor(m);

        if (look != null)
        {
            lines.Add($"Look: {DmLooks.Describe(look, m)}");
        }

        var description = DmTooltip.Description(m.GuiPresentation);

        if (description.Length > 0)
        {
            lines.Add(string.Empty);
            lines.Add(description);
        }

        return string.Join("\n", lines);
    }

    private static string FormatCr(float cr) => cr switch
    {
        0.125f => "1/8",
        0.25f => "1/4",
        0.5f => "1/2",
        _ => cr.ToString("0.##", CultureInfo.InvariantCulture)
    };

    private static void ApplyFiltersIfNeeded()
    {
        if (!_filtersChanged && _search == _lastSearch)
        {
            return;
        }

        _lastSearch = _search;
        _filtersChanged = false;

        var text = _search.Trim();
        _filtered = _all.Where(e =>
                (text.Length == 0
                 || e.Title.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0
                 || e.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                && (_crFilter == "All" || e.CrText == _crFilter)
                && (_typeFilter == "All" || e.Type == _typeFilter)
                && (_listFilter == "All" || e.List == _listFilter)
                && (_factionFilter == "All" || e.Faction == _factionFilter))
            .ToList();

        if (_selected != null && !_filtered.Contains(_selected))
        {
            _selected = null;
        }
    }

    // --- Drawing (called from DmOverlay.OnGUI) -------------------------------------

    internal static bool IsMouseOverMenu()
    {
        if (_resizing || _dragging)
        {
            return true;
        }

        if (!_open)
        {
            return false;
        }

        return _window.Contains(DmMonitor.UiMouse);
    }

    internal static void OnGUI()
    {
        if (!_open)
        {
            return;
        }

        var e = Event.current;

        // Esc closes the menu - on the second monitor only with the mouse there (Esc on the map
        // cancels a map pick instead and leaves the menu open).
        if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape && !(DmMonitor.UiOnMonitor && !DmMonitor.MouseOnMonitor))
        {
            if (_openDropdown != 0)
            {
                _openDropdown = 0;
            }
            else if (!DmMonitor.UiOnMonitor)
            {
                Close();
            }
            else
            {
                GUIUtility.keyboardControl = 0;   // second monitor: Esc just leaves the text box
            }

            e.Use();
            return;
        }

        EnsureStyles();
        DmGuard.Run("Spawn mobs", ApplyFiltersIfNeeded);

        LoadLayout();

        var surfaceWidth = DmMonitor.UiWidth;
        var surfaceHeight = DmMonitor.UiHeight;

        if (_pos.x < 0 && DmMonitor.UiOnMonitor)
        {
            // Second monitor, first time: on the left under the toolbar, the combat log on the right.
            _pos = new Vector2(20f, 220f);
            _size = new Vector2(Mathf.Max(MinSize.x, surfaceWidth * 0.62f - 30f), Mathf.Max(MinSize.y, surfaceHeight - 240f));
        }

        var width = Mathf.Min(_size.x, surfaceWidth - 20f);
        var height = Mathf.Min(_size.y, surfaceHeight - 20f);

        if (_pos.x < 0)
        {
            _pos = new Vector2((surfaceWidth - width) / 2f, (surfaceHeight - height) / 2f);
        }

        _pos = new Vector2(Mathf.Clamp(_pos.x, 0f, surfaceWidth - width), Mathf.Clamp(_pos.y, 0f, surfaceHeight - height));
        _window = new Rect(_pos.x, _pos.y, width, height);

        GUI.Box(_window, string.Empty);
        GUI.Box(_window, string.Empty);

        if (DmGrip.Pressed(e, _window))
        {
            _resizing = true;   // v0.25.0: the 48 px corner wins over the window's buttons
        }

        // Title strip: drag to move the menu.
        var titleRect = new Rect(_window.x, _window.y, _window.width, TitleHeight);
        GUI.Box(titleRect, "DM menu  (drag here to move, corner to resize)", _titleStyle);

        if (e.type == EventType.MouseDown && e.button == 0 && titleRect.Contains(e.mousePosition))
        {
            _dragging = true;
            _dragOffset = e.mousePosition - _pos;
            e.Use();
        }

        GUILayout.BeginArea(new Rect(_window.x + 12, _window.y + TitleHeight + 8, _window.width - 24, _window.height - TitleHeight - 18));

        // Tabs: Spawn monsters | Party | Cast spell | Traps | Teleport | Control | Items | Settings
        // (Traps got its own tab in v0.20.2 - Pyrae, 2026-11-09.)
        // Travel (v0.21.0) = the campaign map's encounter panel.
        // Pyrae 11-26: "Spawn mobs" (the old name didn't fit the button); Travel before Settings.
        var newTab = TabOrder[GUILayout.Toolbar(Mathf.Max(0, Array.IndexOf(TabOrder, _tab)), TabNames, TabStyle,
            GUILayout.Width(1400), GUILayout.Height(36))];

        if (DmTravel.OnCampaignMap && newTab != NotesTab)
        {
            newTab = TravelTab;   // on the campaign map the map tools can't work (v0.25.0: Notes can)
        }

        if (newTab != _tab)
        {
            _tab = newTab;
            _openDropdown = 0;
            DmSpellTool.ClosePopups();
            DmItems.ClosePopups();
        }
        GUILayout.Space(6);

        // Party wipe: Continue / Game over, on every tab while a wipe is pending.
        if (DmWipe.Pending)
        {
            DmGuard.Draw("Party wipe", "tab", () => DmWipe.DrawPanel(_labelStyle, _bigButtonStyle));
            GUILayout.Space(8);
        }

        // Surprise choice: on every tab while it is pending.
        if (DmSurprise.Pending)
        {
            DmGuard.Draw("Surprise", "tab", () => DmSurprise.DrawPanel(_labelStyle, _bigButtonStyle));
            GUILayout.Space(8);
        }

        if (_tab == TravelTab)
        {
            DmGuard.Draw("Travel", "tab", () => DmTravel.DrawPanel(_labelStyle, _bigButtonStyle));

            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();

            if (!DmMonitor.UiOnMonitor && GUILayout.Button("Close", _bigButtonStyle, GUILayout.Width(110), GUILayout.Height(34)))
            {
                Close();
            }

            GUILayout.Space(DmGrip.Size + 4);
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
            DrawResizeGrip(e);

            if (DmTravel.PickerShown)
            {
                DmGuard.Draw("Travel", "filter list", DrawDropdown);
            }
            else
            {
                _openDropdown = 0;
            }

            return;
        }

        if (_tab is TeleportTab or ControlTab or RollsTab or TimeTab or NotesTab or SettingsTab or LooksTab)
        {
            _openDropdown = 0;

            if (_tab == TeleportTab)
            {
                DmGuard.Draw("Teleport", "tab", () => DmTeleport.DrawPanel(_labelStyle, _bigButtonStyle));
            }
            else if (_tab == ControlTab)
            {
                DmGuard.Draw("Control", "tab", () => DmControl.DrawPanel(_labelStyle, _bigButtonStyle));
            }
            else if (_tab == RollsTab)
            {
                DmGuard.Draw("Rolls", "tab", () => DmRolls.DrawPanel(_labelStyle, _bigButtonStyle));
            }
            else if (_tab == TimeTab)
            {
                DmGuard.Draw("Time", "tab", () => DmTime.DrawPanel(_labelStyle, _bigButtonStyle));
            }
            else if (_tab == NotesTab)
            {
                DmGuard.Draw("Notes", "tab", () => DmNotes.DrawPanel(_labelStyle, _bigButtonStyle));
            }
            else if (_tab == LooksTab)
            {
                DmGuard.Draw("Edit Spawn", "tab", () => DmLooksPanel.DrawPanel(_labelStyle, _bigButtonStyle));
            }
            else
            {
                DmGuard.Draw("Settings", "tab", () => DmSettings.DrawPanel(_labelStyle, _bigButtonStyle));
            }

            GUILayout.FlexibleSpace();
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();

            if (!DmMonitor.UiOnMonitor && GUILayout.Button("Close", _bigButtonStyle, GUILayout.Width(110), GUILayout.Height(34)))
            {
                Close();
            }

            GUILayout.Space(DmGrip.Size + 4);
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
            DrawResizeGrip(e);
            return;
        }

        if (_tab is CastTab or TrapsTab or ItemsTab)
        {
            _openDropdown = 0;

            if (_tab == CastTab)
            {
                DmGuard.Draw("Cast spell", "tab", () => DmSpellTool.DrawPanel(_labelStyle, _bigButtonStyle));
            }
            else if (_tab == TrapsTab)
            {
                DmGuard.Draw("Traps", "tab", () => DmTraps.DrawPanel(_labelStyle, _bigButtonStyle));
            }
            else
            {
                DmGuard.Draw("Items", "tab", () => DmItems.DrawPanel(_labelStyle, _bigButtonStyle));
            }

            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();

            if (!DmMonitor.UiOnMonitor && GUILayout.Button("Close", _bigButtonStyle, GUILayout.Width(110), GUILayout.Height(34)))
            {
                Close();
            }

            GUILayout.Space(DmGrip.Size + 4);
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
            DrawResizeGrip(e);
            return;
        }

        if (_tab == 1)
        {
            _openDropdown = 0;
            DmGuard.Draw("Party", "tab", () => DmSideline.DrawPanel(_labelStyle, _bigButtonStyle));

            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();

            if (!DmMonitor.UiOnMonitor && GUILayout.Button("Close", _bigButtonStyle, GUILayout.Width(110), GUILayout.Height(34)))
            {
                Close();
            }

            GUILayout.Space(DmGrip.Size + 4);
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
            DrawResizeGrip(e);
            return;
        }

        DmGuard.Draw("Spawn mobs", "tab", DrawSpawnTab);

        // The last row, with Close at its end.
        GUILayout.BeginHorizontal();
        DmGuard.Draw("Spawn mobs", "tab buttons", DrawSpawnButtons);

        if (!DmMonitor.UiOnMonitor && GUILayout.Button("Close", _bigButtonStyle, GUILayout.Width(110), GUILayout.Height(34)))
        {
            Close();
        }

        GUILayout.Space(DmGrip.Size + 4); // keep clear of the resize grip
        GUILayout.EndHorizontal();
        GUILayout.EndArea();

        DrawResizeGrip(e);
        DmGuard.Draw("Spawn mobs", "filter list", DrawDropdown);
    }

    // Spawn mobs: the list, and row 1 under it.
    private static void DrawSpawnTab()
    {
        // --- Search, filters and the list (shared with the Travel tab's custom monsters, v0.21.1)
        DrawMonsterList(Event.current, entry => entry == _selected, (entry, clickCount) =>
        {
            _selected = entry;

            if (clickCount == 2)
            {
                StartPlacing(oneAtATime: false);
            }
        });

        // --- Bottom: row 1 = selection + how many; row 2 = surprise + buttons
        GUILayout.Space(6);
        GUILayout.BeginHorizontal();
        GUILayout.Label(_selected == null ? "Pick a monster" : $"Selected: {_selected.Title}",
            _labelStyle, GUILayout.ExpandWidth(true));
        GUILayout.Label("How many:", _labelStyle, GUILayout.Width(110));

        if (GUILayout.Button("-", _bigButtonStyle, GUILayout.Width(44), GUILayout.Height(32)))
        {
            _count = Math.Max(1, _count - 1);
        }

        GUILayout.Label(_count.ToString(CultureInfo.InvariantCulture), _countStyle, GUILayout.Width(44), GUILayout.Height(32));

        if (GUILayout.Button("+", _bigButtonStyle, GUILayout.Width(44), GUILayout.Height(32)))
        {
            _count = Math.Min(MaxCount, _count + 1);
        }

        GUILayout.EndHorizontal();

        GUILayout.Space(6);
    }

    // Spawn mobs: row 2, without Close.
    private static void DrawSpawnButtons()
    {
        GUILayout.Label("If outside combat:", _labelStyle, GUILayout.Width(170), GUILayout.Height(34));
        var mode = (int)DmSpawn.CurrentMode;
        // Equal-width buttons, just wide enough for the longest label (Pyrae: less empty space).
        var modeLabels = new[] { "No surprise", "Party surprised", "Monsters surprised", "No fight yet" };
        var modeWidth = modeLabels.Max(l => _bigButtonStyle.CalcSize(new GUIContent(l)).x) + 14f;
        var newMode = GUILayout.Toolbar(mode, modeLabels, _bigButtonStyle, GUILayout.Height(34), GUILayout.Width(modeWidth * modeLabels.Length));

        if (newMode != mode)
        {
            DmSpawn.SetMode((DmSpawn.SurpriseMode)newMode);
        }

        GUI.enabled = DmSpawn.CurrentMode == DmSpawn.SurpriseMode.NoFightYet;
        DmSpawn.Hidden = GUILayout.Toggle(DmSpawn.Hidden, " Hidden", _bigButtonStyle, GUILayout.Width(110), GUILayout.Height(34));
        GUI.enabled = true;

        GUILayout.Space(16);
        GUI.enabled = _selected != null;

        if (GUILayout.Button("Place all on map", _bigButtonStyle, GUILayout.Width(190), GUILayout.Height(34)))
        {
            StartPlacing(oneAtATime: false);
        }

        GUI.enabled = _selected != null && _count > 1;

        if (GUILayout.Button("Place one at a time", _bigButtonStyle, GUILayout.Width(210), GUILayout.Height(34)))
        {
            StartPlacing(oneAtATime: true);
        }

        GUI.enabled = true;
    }

    // Search box, the four filters and the monster list - the Spawn monsters tab and the Travel tab's
    // custom monsters (v0.21.1, Pyrae: "the same filters as spawn monster") share it, filters included.
    private static void DrawMonsterList(Event e, Func<Entry, bool> isSelected, Action<Entry, int> clicked)
    {
        BuildListIfNeeded();
        ApplyFiltersIfNeeded();

        // Search and filters on one line, the same look as Cast spell and Items (v0.21.6, Pyrae 11-26:
        // the tabs should match; this replaces the search-on-its-own-line layout from 11-08).
        _filterStyle ??= SmallButtonStyle;
        GUILayout.BeginHorizontal();
        GUILayout.Label("Search", _labelStyle, GUILayout.Width(70), GUILayout.Height(30));
        GUI.SetNextControlName("DmSpawnSearch");
        _search = GUILayout.TextField(_search, GUILayout.Width(220), GUILayout.Height(30));
        GUILayout.Space(10);
        FilterButton(1, $"Challenge: {_crFilter} ▼", e);
        FilterButton(2, $"Type: {_typeFilter} ▼", e);
        FilterButton(3, $"List: {_listFilter} ▼", e);
        FilterButton(4, $"Faction: {_factionFilter} ▼", e);
        GUILayout.Space(10);

        // Reset: every filter back to All and the search cleared (v0.21.6, Pyrae 11-26).
        if (GUILayout.Button("Reset", _filterStyle, GUILayout.Height(30)) && _openDropdown == 0)
        {
            _crFilter = _typeFilter = _listFilter = _factionFilter = "All";
            _search = string.Empty;
            GUIUtility.keyboardControl = 0;
            _filtersChanged = true;
            _listScroll = Vector2.zero;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        if (_focusSearch)
        {
            GUI.FocusControl("DmSpawnSearch");
            _focusSearch = false;
        }

        GUILayout.Label($"{_filtered.Count} of {_all.Count} monsters");

        // List. While a filter list is open the mouse wheel belongs to it, not to this list.
        var wheelForDropdown = _openDropdown != 0 && e.type == EventType.ScrollWheel;

        if (wheelForDropdown)
        {
            e.type = EventType.Ignore;
        }

        _listScroll = GUILayout.BeginScrollView(_listScroll, GUILayout.ExpandHeight(true));

        // v0.21.2 (Pyrae 11-26: frame rate fell to ~25 while this list was open): only the rows in view
        // are drawn; the rest is empty space of the same height, so scrolling looks the same.
        var first = Mathf.Clamp((int)(_listScroll.y / _rowStep) - 2, 0, _filtered.Count);
        var last = Mathf.Clamp(first + (int)(_listViewHeight / _rowStep) + 6, first, _filtered.Count);

        if (first > 0)
        {
            GUILayout.Space(first * _rowStep);
        }

        for (var index = first; index < last; index++)
        {
            var entry = _filtered[index];

            // A button row, like Cast spell / Items / Traps (v0.21.6, Pyrae 11-26: the lists should match).
            var text = (entry.Child ? "      ↳ " : string.Empty) + entry.Title + entry.Note +
                       $"   |  CR {entry.CrText}  |  {entry.Type}  |  AC {entry.Ac}  |  HP {entry.Hp}";
            var clickCount = ListRow(text, isSelected(entry), _openDropdown == 0, out var rowRect);

            // Measure the real row step (row + spacing) once, from two neighbouring rows.
            if (e.type == EventType.Repaint)
            {
                if (index == first + 1 && _lastRowY >= 0f && rowRect.y > _lastRowY)
                {
                    _rowStep = rowRect.y - _lastRowY;
                }

                _lastRowY = index == first ? rowRect.y : -1f;
            }

            if (_openDropdown == 0)
            {
                DmTooltip.ForLastRow(entry.Tip);
            }

            if (clickCount > 0)
            {
                clicked(entry, clickCount);
            }
        }

        if (last < _filtered.Count)
        {
            GUILayout.Space((_filtered.Count - last) * _rowStep);
        }

        GUILayout.EndScrollView();

        if (e.type == EventType.Repaint)
        {
            _listViewHeight = Mathf.Max(200f, GUILayoutUtility.GetLastRect().height);
        }

        DmTooltip.EndList();

        if (wheelForDropdown)
        {
            e.type = EventType.ScrollWheel;
        }
    }

    // --- Shared look (v0.21.6, Pyrae 11-26: tabs should match each other) --------------------------

    private static GUIStyle _smallButtonStyle, _listRowStyle, _listRowSelectedStyle;

    // Filter / small buttons: the same values as Cast spell and Items use.
    // Tabs: font 15 like the Spawn mobs / Cast spell list rows, so 11 tabs fit (Pyrae 11-27, v0.23.1).
    private static GUIStyle _tabStyle;
    private static GUIStyle TabStyle => _tabStyle ??= new GUIStyle(GUI.skin.button) { fontSize = 15, padding = new RectOffset(4, 4, 4, 4) };

    internal static GUIStyle SmallButtonStyle =>
        _smallButtonStyle ??= new GUIStyle(GUI.skin.button) { fontSize = 14, padding = new RectOffset(6, 6, 3, 3) };

    // A list row drawn as a button, like Cast spell / Items / Traps rows ("► " and bold when selected).
    // Returns the click count of a left click on it (0 if none). Drawn with our own hover answer, so
    // it follows the DM-UI mouse on the second monitor too.
    internal static int ListRow(string text, bool selected, bool clickable, out Rect rect)
    {
        _listRowStyle ??= new GUIStyle(GUI.skin.button) { alignment = TextAnchor.MiddleLeft, fontSize = 15 };
        _listRowSelectedStyle ??= new GUIStyle(_listRowStyle) { fontStyle = FontStyle.Bold };

        var style = selected ? _listRowSelectedStyle : _listRowStyle;
        var content = new GUIContent((selected ? "► " : "   ") + text);
        rect = GUILayoutUtility.GetRect(content, style, GUILayout.Height(26), GUILayout.ExpandWidth(true));
        var e = Event.current;

        if (e.type == EventType.Repaint)
        {
            style.Draw(rect, content, clickable && !DmMonitor.HoverOff && rect.Contains(e.mousePosition), false, false, false);
        }
        else if (clickable && e.type == EventType.MouseDown && e.button == 0 && rect.Contains(e.mousePosition))
        {
            var count = e.clickCount;
            e.Use();
            return Mathf.Max(1, count);
        }

        return 0;
    }

    // Travel tab, custom monsters: the same list and filters; a click adds the monster.
    internal static void DrawMonsterPicker(Event e, Action<string, string> picked)
    {
        DrawMonsterList(e, _ => false, (entry, _) => picked(entry.Name, entry.Title + entry.Note));
    }

    // Resize grip (bottom-right corner): drag to change the window size.
    private static void DrawResizeGrip(Event e)
    {
        DmGrip.Draw(_window);
    }

    // Numbered markers on the map for spots chosen with "Place one at a time".
    internal static void DrawMarks()
    {
        if (!_placing || _marks.Count == 0)
        {
            return;
        }

        var camera = Camera.main;

        if (camera == null)
        {
            return;
        }

        _markStyle ??= new GUIStyle(GUI.skin.box)
        {
            fontSize = 22,
            fontStyle = FontStyle.Bold,
            alignment = TextAnchor.MiddleCenter
        };

        for (var i = 0; i < _marks.Count; i++)
        {
            var cell = _marks[i];
            var screen = camera.WorldToScreenPoint(new Vector3(cell.x + 0.5f, cell.y + 0.1f, cell.z + 0.5f));

            if (screen.z <= 0)
            {
                continue; // behind the camera
            }

            var rect = new Rect(screen.x - 18, Screen.height - screen.y - 18, 36, 36);
            GUI.Box(rect, (i + 1).ToString(CultureInfo.InvariantCulture), _markStyle);
        }
    }

    private static void FilterButton(int id, string text, Event e)
    {
        // The same size as Cast spell's filters (v0.21.6); the small padding keeps the text inside.
        if (GUILayout.Button(text, _filterStyle, GUILayout.Height(30)))
        {
            _openDropdown = _openDropdown == id ? 0 : id;
            _dropdownScroll = Vector2.zero;
        }

        if (e.type == EventType.Repaint && _openDropdown == id)
        {
            _dropdownButtonRect = GUILayoutUtility.GetLastRect();
        }
    }

    private static void DrawDropdown()
    {
        if (_openDropdown == 0)
        {
            return;
        }

        var options = _openDropdown switch
        {
            1 => _crOptions,
            2 => _typeOptions,
            3 => ListOptions,
            _ => FactionOptions
        };

        // Under its button (the menu area starts at x + 12, y + title + 8).
        var w = Mathf.Max(_dropdownButtonRect.width, 240f);
        var rect = new Rect(_window.x + 12 + _dropdownButtonRect.x, _window.y + TitleHeight + 8 + _dropdownButtonRect.yMax + 2,
            w, Mathf.Min(360f, options.Count * 28f + 8));

        GUI.Box(rect, string.Empty);
        GUI.Box(rect, string.Empty);
        GUILayout.BeginArea(rect);
        _dropdownScroll = GUILayout.BeginScrollView(_dropdownScroll);

        foreach (var option in options)
        {
            if (GUILayout.Button(option, SmallButtonStyle, GUILayout.Height(26)))
            {
                switch (_openDropdown)
                {
                    case 1:
                        _crFilter = option;
                        break;
                    case 2:
                        _typeFilter = option;
                        break;
                    case 3:
                        _listFilter = option;
                        break;
                    default:
                        _factionFilter = option;
                        break;
                }

                _filtersChanged = true;
                _openDropdown = 0;
                _listScroll = Vector2.zero;
            }
        }

        GUILayout.EndScrollView();
        GUILayout.EndArea();
    }

    // Menu position and size are remembered between sessions (Unity PlayerPrefs on this PC).
    private static void LoadLayout()
    {
        if (_layoutLoadedFor == PrefKey)
        {
            return;
        }

        _layoutLoadedFor = PrefKey;
        _pos = new Vector2(-1f, -1f);
        _size = new Vector2(1240f, 760f);

        if (PlayerPrefs.HasKey(PrefKey + "w"))
        {
            _pos = new Vector2(PlayerPrefs.GetFloat(PrefKey + "x"), PlayerPrefs.GetFloat(PrefKey + "y"));
            _size = new Vector2(Mathf.Max(MinSize.x, PlayerPrefs.GetFloat(PrefKey + "w")),
                Mathf.Max(MinSize.y, PlayerPrefs.GetFloat(PrefKey + "h")));
        }
    }

    private static void SaveLayout()
    {
        PlayerPrefs.SetFloat(PrefKey + "x", _pos.x);
        PlayerPrefs.SetFloat(PrefKey + "y", _pos.y);
        PlayerPrefs.SetFloat(PrefKey + "w", _size.x);
        PlayerPrefs.SetFloat(PrefKey + "h", _size.y);
        PlayerPrefs.Save();
    }

    private static void EnsureStyles()
    {
        if (_rowStyle != null)
        {
            return;
        }

        _titleStyle = new GUIStyle(GUI.skin.box) { fontSize = 15, alignment = TextAnchor.MiddleCenter };

        _labelStyle = new GUIStyle(GUI.skin.label) { fontSize = 18, alignment = TextAnchor.MiddleLeft, wordWrap = false };
        _bigButtonStyle = new GUIStyle(GUI.skin.button) { fontSize = 18, padding = new RectOffset(6, 6, 4, 4) };
        _countStyle = new GUIStyle(GUI.skin.label) { fontSize = 20, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };

        _rowStyle = new GUIStyle(GUI.skin.label) { fontSize = 16, alignment = TextAnchor.MiddleLeft };
        _rowStyle.normal.textColor = new Color(1f, 0.45f, 0.45f);

        var selectedBg = new Texture2D(1, 1);
        selectedBg.SetPixel(0, 0, new Color(0.25f, 0.35f, 0.55f, 0.9f));
        selectedBg.Apply();

        _rowSelectedStyle = new GUIStyle(_rowStyle);
        _rowSelectedStyle.normal.background = selectedBg;
        _rowSelectedStyle.normal.textColor = Color.white;

        _rowRightStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, alignment = TextAnchor.MiddleRight };
        _rowRightStyle.normal.textColor = new Color(0.6f, 0.75f, 0.9f);
    }
}

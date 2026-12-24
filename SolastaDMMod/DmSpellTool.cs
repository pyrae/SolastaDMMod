using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using TA;
using UnityEngine;

namespace SolastaDMMod;

// DM spell tool ("Cast spell" tab of the DM menu): cast any spell in the game on any character,
// as an invisible caster - for impromptu traps, healing, raising the dead, and so on.
// No projectile is drawn (Pyrae, 2026-11-06): the combat log just says "X was hit by Y", and the
// players work out where it came from. Nothing players see names the DM.
//
// How it works: the game's own traps apply an effect with no caster (a "environment effect":
// the effect, a save DC, extra dice). We wrap each spell's effect in one of those and run it
// through the game's trap code, so saves, damage, conditions and lasting effects all work the
// game's way. The DM picks the cast level, the save DC, and whether attack-roll spells auto-hit
// or roll d20 + a bonus against each target's AC.
//
// Targets: single-target spells - click characters on the map (right-click casts).
// Spells with several darts or rays (Magic Missile, Scorching Ray, Eldritch Blast - v0.20.2, Pyrae
// 2026-11-09) work the game's way: each click is one dart, the same creature can take several,
// Shift+click takes one off; it goes off by itself once every dart is placed (right-click: early).
// Spheres / cubes / cylinders - one click for the centre. Cones / lines - click where it starts,
// then click the direction. The game's own area outline follows the mouse.
//
// The cast is a synced DM command: the DM's PC works out the targets and sends their ids; every
// PC then applies the effect on the same tick, with the same (synced) dice.
//
// v0.20.0 (Pyrae, 2026-11-09) adds two more ways to cast from this tab:
//   * "Cast as" a creature on the map (DmCastAs.cs): that creature casts the spell for real, through
//     the game's own casting - its animation, the spell's full visuals, clouds, concentration.
//     Spells that leave an object on the map (clouds, darkness...) can only be cast this way.
//   * Traps (DmTraps.cs, its own tab since v0.20.2): the Dungeon Maker's own trap effects, fired at
//     a spot the DM clicks.
// Both use the targeting below (picking the caster, the trap's spot and who it hits).
internal static class DmSpellTool
{
    internal const string WrapperPrefix = "DMSpell_";

    // --- Spell list -----------------------------------------------------------------------------

    private sealed class Entry
    {
        internal SpellDefinition Spell;
        internal string Title, School, Save, Target, LevelText, Caster;
        internal HashSet<string> Classes = new();
        internal bool Child;            // shown indented under its main entry
        internal bool Variant;          // same-name copy (not a sub-spell): hidden unless "Show variants"
        internal string Note = string.Empty, Tip;
    }

    private static List<Entry> _all;
    private static List<Entry> _filtered = new();
    private static readonly Dictionary<string, List<string>> FilterOptions = new();
    private static readonly string[] FilterNames = { "Class", "Level", "School", "Save", "Target", "Caster" };
    private static readonly string[] FilterValues = { "All", "All", "All", "All", "All", "All" };
    private const string WorksWithoutCaster = "Works without a caster";
    private const string NeedsCasterText = "Needs a caster";
    private static int _openFilter = -1;
    private static bool _showVariants;           // same-name copies (UB / invocation / item versions) - off by default
    private static Rect _filterButtonRect;
    private static string _search = string.Empty, _lastSearch;
    private static bool _filtersChanged = true;
    private static Vector2 _listScroll, _filterScroll;
    private static Entry _selected;

    // --- Cast settings --------------------------------------------------------------------------

    private static readonly (string Label, int Dc, string Tip)[] DcChoices =
    {
        ("Very easy 5", 5, "Routine tasks with almost no chance of failure."),
        ("Easy 10", 10, "Basic tasks that a regular person can accomplish about half the time."),
        ("Medium 15", 15, "Standard challenge requiring some training or a favorable roll."),
        ("Hard 20", 20, "Demanding tasks that require high stats, proficiency, or good luck."),
        ("Very hard 25", 25, "Trivial only for high-level or heavily specialized heroes."),
        ("Nearly impossible 30", 30, "Requires near-peak stats, master proficiency, and a near-perfect roll.")
    };

    private static int _castLevel = 1;
    private static int _dcChoice = 2;          // index into DcChoices, or -1 = manual
    private static string _manualDc = "15";
    private static bool _rollAttack;
    private static string _attackBonus = "5";  // remembered between sessions (PlayerPrefs)
    private static bool _bonusLoaded;

    // --- Targeting on the map -------------------------------------------------------------------

    private enum Mode { None, Characters, Point, TwoPoint, PickCaster, TrapSpot, TrapTargets }

    private static Mode _mode;
    private static GameLocationCharacter _caster;    // "Cast as": this creature casts for real; null = unseen DM
    private static bool _withCaster;                 // this targeting started with a caster chosen
    private static int3 _trapCell;                   // where the trap's animation plays
    private static bool _clickReady;                 // the click that started targeting must be released first
    private static readonly List<GameLocationCharacter> MapTargets = new();   // darts: a creature once per dart
    private static int _darts;                       // > 0: dart spell, this many darts to place
    private static bool _haveFirstPoint;
    private static int3 _firstCell;
    private static GeometricShape _shape;
    private static GUIStyle _markStyle, _rowStyle, _rowSelectedStyle, _smallButtonStyle;

    // True while a DM spell is being applied (healing and other forms then use the target as "caster").
    internal static bool Applying;

    internal static bool IsTargeting => _mode != Mode.None;

    // The chosen caster, while it is still on the map and able to act. Knocked out or sidelined:
    // not available for now, but remembered (it comes back when it is up again); gone from the map:
    // forgotten (review, 2026-11-09 - it used to be forgotten as soon as it dropped).
    private static GameLocationCharacter Caster
    {
        get
        {
            if (_caster == null)
            {
                return null;
            }

            var service = ServiceRepository.GetService<IGameLocationCharacterService>();
            var ruleset = _caster.RulesetCharacter;

            if (service == null || ruleset == null
                || !(service.PartyCharacters.Contains(_caster) || service.GuestCharacters.Contains(_caster) || service.AllValidEntities.Contains(_caster)))
            {
                _caster = null;
                return null;
            }

            return ruleset.IsDeadOrDyingOrUnconscious || DmSideline.IsSidelined(ruleset) ? null : _caster;
        }
    }

    // ============================================================================================
    // Panel (drawn inside the DM menu)
    // ============================================================================================

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        BuildListIfNeeded();
        LoadBonus();

        var e = Event.current;
        _smallButtonStyle ??= new GUIStyle(GUI.skin.button) { fontSize = 14, padding = new RectOffset(6, 6, 3, 3) };

        // Who casts ("Cast as"). Traps have their own tab since v0.20.2 (DmTraps).
        GUILayout.BeginHorizontal();
        var caster = Caster;
        GUILayout.Label(caster == null ? "Cast as:  nobody (unseen DM)" : $"Cast as:  {caster.Name}", labelStyle);
        GUILayout.Space(8);

        if (GUILayout.Button(caster == null ? "Pick a creature..." : "Change...", _smallButtonStyle, GUILayout.Height(30)) && _openFilter < 0)
        {
            StartPickingCaster();
        }

        if (caster != null && GUILayout.Button("Nobody", _smallButtonStyle, GUILayout.Height(30)) && _openFilter < 0)
        {
            _caster = null;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        // Search + filters
        GUILayout.BeginHorizontal();
        GUILayout.Label("Search", labelStyle, GUILayout.Width(70));
        _search = GUILayout.TextField(_search, GUILayout.Width(220), GUILayout.Height(30));
        GUILayout.Space(10);

        for (var i = 0; i < FilterNames.Length; i++)
        {
            // The caster filter's choices are long: shorter on its button.
            var value = FilterValues[i] switch
            {
                WorksWithoutCaster => "not needed",
                NeedsCasterText => "needed",
                _ => FilterValues[i]
            };
            var text = $"{FilterNames[i]}: {value} ▼";

            if (GUILayout.Button(text, _smallButtonStyle, GUILayout.Height(30)))
            {
                _openFilter = _openFilter == i ? -1 : i;
            }

            if (e.type == EventType.Repaint && _openFilter == i)
            {
                _filterButtonRect = GUILayoutUtility.GetLastRect();
            }
        }

        GUILayout.Space(10);
        // Pyrae 11-26: the button says what a click will do ("Hide variants" once they show).
        var showVariants = GUILayout.Toggle(_showVariants, _showVariants ? " Hide variants" : " Show variants", _smallButtonStyle, GUILayout.Height(30));

        if (showVariants != _showVariants)
        {
            _showVariants = showVariants;
            _filtersChanged = true;
        }

        // Reset: every filter back to All, variants hidden again, search cleared (v0.21.6, Pyrae 11-26).
        if (GUILayout.Button("Reset", _smallButtonStyle, GUILayout.Height(30)) && _openFilter < 0)
        {
            for (var i = 0; i < FilterValues.Length; i++)
            {
                FilterValues[i] = "All";
            }

            _search = string.Empty;
            GUIUtility.keyboardControl = 0;
            _showVariants = false;
            _filtersChanged = true;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        if (_search != _lastSearch)
        {
            _lastSearch = _search;
            _filtersChanged = true;
        }

        ApplyFiltersIfNeeded();

        // While a filter list is open, nothing underneath takes clicks (they went through to the spell list).
        GUI.enabled = _openFilter < 0;

        // Spell list
        GUILayout.Label($"{_filtered.Count} spell(s)   (Name / Level / School / Save / Target / Classes)", labelStyle);
        // While a filter list is open the mouse wheel belongs to it, not to this list.
        var wheelForPopup = _openFilter >= 0 && e.type == EventType.ScrollWheel;

        if (wheelForPopup)
        {
            e.type = EventType.Ignore;
        }

        // The list takes whatever room the rest of the tab leaves (Pyrae: no gaps, nothing cut off).
        _listScroll = GUILayout.BeginScrollView(_listScroll, GUILayout.ExpandHeight(true));

        foreach (var entry in _filtered)
        {
            var row = (entry.Child ? "      ↳ " : string.Empty) + entry.Title + entry.Note +
                      $"   |  {entry.LevelText}  |  {entry.School}  |  save: {entry.Save}  |  {entry.Target}" +
                      $"  |  {string.Join(", ", entry.Classes.OrderBy(c => c))}";
            _rowStyle ??= new GUIStyle(GUI.skin.button) { alignment = TextAnchor.MiddleLeft, fontSize = 15 };
            _rowSelectedStyle ??= new GUIStyle(_rowStyle) { fontStyle = FontStyle.Bold };
            var style = entry == _selected ? _rowSelectedStyle : _rowStyle;

            if (GUILayout.Button((entry == _selected ? "► " : "   ") + row, style, GUILayout.Height(26)) && _openFilter < 0)
            {
                Select(entry);
            }

            if (_openFilter < 0)
            {
                DmTooltip.ForLastRow(entry.Tip);
            }
        }

        GUILayout.EndScrollView();
        DmTooltip.EndList();

        if (wheelForPopup)
        {
            e.type = EventType.ScrollWheel;
        }
        GUILayout.Space(4);

        if (_selected == null)
        {
            GUILayout.Label("Pick a spell from the list.", labelStyle);
            GUI.enabled = true;
            DrawFilterPopup();
            return;
        }

        var spell = _selected.Spell;
        var effect = spell.EffectDescription;

        // Cast level (cantrips: caster level for damage scaling)
        GUILayout.BeginHorizontal();
        var isCantrip = spell.SpellLevel == 0;
        var minLevel = isCantrip ? 1 : spell.SpellLevel;
        var maxLevel = isCantrip ? 20 : 9;
        GUILayout.Label(isCantrip ? "Caster level" : "Cast at level", labelStyle, GUILayout.Width(130));

        if (GUILayout.Button("–", buttonStyle, GUILayout.Width(40), GUILayout.Height(30)))
        {
            _castLevel--;
        }

        _castLevel = Mathf.Clamp(_castLevel, minLevel, maxLevel);
        GUILayout.Label(_castLevel.ToString(CultureInfo.InvariantCulture), labelStyle, GUILayout.Width(40));

        if (GUILayout.Button("+", buttonStyle, GUILayout.Width(40), GUILayout.Height(30)))
        {
            _castLevel++;
        }

        _castLevel = Mathf.Clamp(_castLevel, minLevel, maxLevel);
        GUILayout.Space(30);

        // Attack roll choice (only matters for attack-roll spells, but always available). With a
        // caster the game itself rolls the attack: d20 + this bonus.
        if (caster != null)
        {
            GUILayout.Label("Attack rolls: the game rolls d20 +", labelStyle);
        }
        else
        {
            GUILayout.Label("Attack:", labelStyle, GUILayout.Width(70));
            var attack = GUILayout.Toolbar(_rollAttack ? 1 : 0, new[] { "Auto-hit", "Roll attack" }, buttonStyle,
                GUILayout.Width(250), GUILayout.Height(30));
            _rollAttack = attack == 1;

            if (_rollAttack)
            {
                GUILayout.Label("d20 +", labelStyle, GUILayout.Width(55));
            }
        }

        if (caster != null || _rollAttack)
        {
            var bonus = GUILayout.TextField(_attackBonus, GUILayout.Width(50), GUILayout.Height(30));

            if (bonus != _attackBonus)
            {
                _attackBonus = bonus;
                SaveBonus();
            }
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        DrawDcRow(labelStyle, buttonStyle, effect.HasSavingThrow ? $"Save DC ({effect.SavingThrowAbility})" : "Save DC (no save)", 0);

        // Targets
        var mode = ModeFor(effect, caster != null);

        // A spell that leaves an object on the map (cloud, darkness, wall...): the game makes that
        // object for the caster, so it needs one (with no caster the game crashed at the next turn
        // start - Pyrae, 2026-11-09).
        var needsCaster = caster == null && effect.HasEffectProxy;

        if (needsCaster)
        {
            GUILayout.Label("This spell leaves something on the map (a cloud, darkness, a wall...) that has to belong to a caster. " +
                            "Pick a creature under \"Cast as\" first.", labelStyle);
        }

        GUILayout.BeginHorizontal();
        var selfOnly = caster != null && mode == Mode.Characters && effect.TargetType == RuleDefinitions.TargetType.Self;
        var how = mode switch
        {
            Mode.Characters when selfOnly => $"Cast now (on {caster.Name})",
            Mode.Characters => "Pick targets on the map (click characters, right-click to cast)",
            Mode.Point when effect.TargetType == RuleDefinitions.TargetType.Position => "Choose the square on the map (one click)",
            Mode.Point => "Choose area on map (click the centre)",
            _ when caster != null && IsCasterCentred(effect) => $"Cast around {caster.Name} (click the map to confirm)",
            _ when caster != null => $"Choose the direction on the map (it starts at {caster.Name})",
            _ => "Choose area on map (click where it starts, then the direction)"
        };

        GUI.enabled = _openFilter < 0 && !needsCaster;

        if (GUILayout.Button(how, buttonStyle, GUILayout.Height(36)))
        {
            StartTargeting(mode);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUI.enabled = true;
        DrawFilterPopup();
    }

    // The save DC choices (shared with the Traps list). ownDc > 0 adds "the trap's own DC" as a choice.
    internal static bool UseOwnDc = true;

    internal static void DrawDcRow(GUIStyle labelStyle, GUIStyle buttonStyle, string label, int ownDc)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(label, labelStyle, GUILayout.Width(200));

        var own = ownDc > 0 && UseOwnDc;

        if (ownDc > 0)
        {
            var on = GUILayout.Toggle(own, new GUIContent($"Trap's own {ownDc}", "The DC this trap has in the Dungeon Maker."), buttonStyle, GUILayout.Height(30));

            if (on && !own)
            {
                UseOwnDc = true;
                own = true;
            }
        }

        for (var i = 0; i < DcChoices.Length; i++)
        {
            var on = GUILayout.Toggle(!own && _dcChoice == i, new GUIContent(DcChoices[i].Label, DcChoices[i].Tip), buttonStyle,
                GUILayout.Height(30));

            if (on && (own || _dcChoice != i))
            {
                _dcChoice = i;
                own = false;

                if (ownDc > 0)
                {
                    UseOwnDc = false;
                }
            }
        }

        var manual = GUILayout.Toggle(!own && _dcChoice == -1, new GUIContent("Manual", "Type any DC."), buttonStyle, GUILayout.Height(30));

        if (manual && (own || _dcChoice != -1))
        {
            _dcChoice = -1;
            own = false;

            if (ownDc > 0)
            {
                UseOwnDc = false;
            }
        }

        if (!own && _dcChoice == -1)
        {
            _manualDc = GUILayout.TextField(_manualDc, GUILayout.Width(50), GUILayout.Height(30));
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        // Tooltip line for the DC buttons
        GUILayout.Label(string.IsNullOrEmpty(GUI.tooltip) ? " " : GUI.tooltip, labelStyle);
    }

    private static void DrawFilterPopup()
    {
        if (_openFilter < 0)
        {
            return;
        }

        var options = FilterOptions[FilterNames[_openFilter]];
        var rect = new Rect(_filterButtonRect.x, _filterButtonRect.yMax, Mathf.Max(220f, _filterButtonRect.width),
            Mathf.Min(400f, options.Count * 30f + 10));

        GUI.Box(rect, string.Empty);
        GUI.Box(rect, string.Empty);
        GUILayout.BeginArea(rect);
        _filterScroll = GUILayout.BeginScrollView(_filterScroll);

        foreach (var option in options)
        {
            if (GUILayout.Button(option, _smallButtonStyle, GUILayout.Height(26)))
            {
                FilterValues[_openFilter] = option;
                _openFilter = -1;
                _filtersChanged = true;
                break;
            }
        }

        GUILayout.EndScrollView();
        GUILayout.EndArea();
    }

    internal static void ClosePopups() => _openFilter = -1;

    private static void Select(Entry entry)
    {
        _selected = entry;
        _castLevel = entry.Spell.SpellLevel == 0 ? 1 : entry.Spell.SpellLevel;
    }

    // ============================================================================================
    // Building and filtering the list
    // ============================================================================================

    private static void BuildListIfNeeded()
    {
        if (_all != null)
        {
            return;
        }

        var classesBySpell = new Dictionary<SpellDefinition, HashSet<string>>();

        foreach (var klass in DatabaseRepository.GetDatabase<CharacterClassDefinition>())
        {
            var className = Gui.Localize(klass.GuiPresentation.Title);

            foreach (var unlock in klass.FeatureUnlocks)
            {
                if (unlock.FeatureDefinition is not FeatureDefinitionCastSpell cast || cast.SpellListDefinition == null)
                {
                    continue;
                }

                foreach (var spell in cast.SpellListDefinition.SpellsByLevel.SelectMany(l => l.Spells))
                {
                    if (!classesBySpell.TryGetValue(spell, out var set))
                    {
                        classesBySpell[spell] = set = new HashSet<string>();
                    }

                    set.Add(className);
                }
            }
        }

        _all = new List<Entry>();

        // Left out (Pyrae, 2026-11-08, from the export): spells the game marks unfinished or hidden,
        // and Unfinished Business's internal "SpellPower..." helpers (class features stored as
        // spells, not real spells).
        var notOwned = 0;

        foreach (var spell in DatabaseRepository.GetDatabase<SpellDefinition>())
        {
            if (spell == null || spell.EffectDescription == null || !spell.Implemented
                || (spell.GuiPresentation != null && spell.GuiPresentation.Hidden)
                || spell.Name.StartsWith("SpellPower", StringComparison.Ordinal))
            {
                continue;
            }

            // v0.26.4 (Pyrae 12-11): only spells from content this game has (the game's own check:
            // the host's DLCs in multiplayer, this PC's in single player).
            if (!spell.IsContentAvailable)
            {
                notOwned++;
                continue;
            }

            var title = Gui.Localize(spell.GuiPresentation.Title);

            if (string.IsNullOrWhiteSpace(title) || title.StartsWith("Spell/&", StringComparison.Ordinal))
            {
                title = spell.Name;
            }

            var effect = spell.EffectDescription;

            _all.Add(new Entry
            {
                Spell = spell,
                Title = title,
                LevelText = spell.SpellLevel == 0 ? "Cantrip" : "Level " + spell.SpellLevel,
                School = (spell.SchoolOfMagic ?? string.Empty).Replace("School", string.Empty),
                Save = effect.HasSavingThrow ? (effect.SavingThrowAbility ?? "?") : "None",
                Target = effect.IsAoE ? "Area" : "Single",
                // Spells that leave an object on the map (clouds, darkness, walls...) need a caster.
                Caster = effect.HasEffectProxy ? NeedsCasterText : WorksWithoutCaster,
                Classes = classesBySpell.TryGetValue(spell, out var classes) ? classes : new HashSet<string>()
            });
        }

        _all = Arrange(_all);
        Main.Log($"Spell list built: {_all.Count} spells; left out (DLC this game doesn't have): {notOwned}");

        FilterOptions["Class"] = new[] { "All" }.Concat(_all.SelectMany(x => x.Classes).Distinct().OrderBy(x => x)).ToList();
        FilterOptions["Level"] = new[] { "All" }.Concat(_all.Select(x => x.LevelText).Distinct()
            .OrderBy(x => x == "Cantrip" ? 0 : int.Parse(x.Substring(6), CultureInfo.InvariantCulture))).ToList();
        FilterOptions["School"] = new[] { "All" }.Concat(_all.Select(x => x.School).Where(x => x.Length > 0).Distinct().OrderBy(x => x)).ToList();
        FilterOptions["Save"] = new[] { "All" }.Concat(_all.Select(x => x.Save).Distinct().OrderBy(x => x)).ToList();
        FilterOptions["Target"] = new List<string> { "All", "Area", "Single" };
        FilterOptions["Caster"] = new List<string> { "All", WorksWithoutCaster, NeedsCasterText };

    }

    // Variants go indented under their main entry (Pyrae, 2026-11-08):
    //   * a sub-spell (e.g. one damage type of Chromatic Orb) under its bundle spell;
    //   * same-name spells: the one on the most class lists (then base game first) is the main one,
    //     the others (invocation, item, Unfinished Business versions) go under it.
    // Children show their internal name; the hover box says where each comes from.
    private static List<Entry> Arrange(List<Entry> entries)
    {
        var bySpell = entries.ToDictionary(e => e.Spell);
        var parent = new Dictionary<Entry, Entry>();

        foreach (var bundle in entries.Where(e => e.Spell.SpellsBundle && e.Spell.SubspellsList != null))
        {
            foreach (var sub in bundle.Spell.SubspellsList)
            {
                if (sub != null && bySpell.TryGetValue(sub, out var child) && child != bundle && !parent.ContainsKey(child))
                {
                    parent[child] = bundle;
                }
            }
        }

        foreach (var group in entries.Where(e => !parent.ContainsKey(e)).GroupBy(e => e.Title).Where(g => g.Count() > 1))
        {
            var main = group
                .OrderByDescending(e => e.Classes.Count)
                .ThenBy(e => e.Spell.ContentPack == GamingPlatformDefinitions.ContentPack.BaseGame ? 0 : (int)e.Spell.ContentPack == 9999 ? 2 : 1)
                .ThenBy(e => e.Spell.Name.Length)
                .First();

            foreach (var other in group.Where(e => e != main))
            {
                parent[other] = main;
            }
        }

        foreach (var e in entries)
        {
            e.Child = parent.ContainsKey(e);
            e.Variant = e.Child && !parent[e].Spell.SpellsBundle;
            e.Note = e.Child && parent[e].Title == e.Title ? $"  [{e.Spell.Name}]" : string.Empty;
            e.Tip = TipFor(e, parent.TryGetValue(e, out var p) ? p : null);
        }

        var result = new List<Entry>();

        foreach (var main in entries.Where(e => !e.Child).OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(main);
            result.AddRange(entries.Where(e => parent.TryGetValue(e, out var p) && p == main)
                .OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Spell.Name));
        }

        return result;
    }

    private static string TipFor(Entry e, Entry parentEntry)
    {
        var lines = new List<string>
        {
            $"<b>{e.Title}</b>   ({e.Spell.Name})",
            DmTooltip.Source(e.Spell.ContentPack),
            $"{e.LevelText}, {e.School}" + (e.Classes.Count > 0 ? "  -  " + string.Join(", ", e.Classes.OrderBy(c => c)) : "  -  on no class list")
        };

        if (parentEntry != null)
        {
            lines.Add(parentEntry.Spell.SpellsBundle
                ? $"Part of: {parentEntry.Title}"
                : $"Variant of: {parentEntry.Title}  ({parentEntry.Spell.Name})");
        }

        var description = DmTooltip.Description(e.Spell.GuiPresentation);

        if (description.Length > 0)
        {
            lines.Add(string.Empty);
            lines.Add(description);
        }

        return string.Join("\n", lines);
    }

    private static void ApplyFiltersIfNeeded()
    {
        if (!_filtersChanged)
        {
            return;
        }

        _filtersChanged = false;
        var text = _search.Trim();

        _filtered = _all.Where(x =>
                (_showVariants || !x.Variant)
                && (text.Length == 0 || x.Title.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0
                                  || x.Spell.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                && (FilterValues[0] == "All" || x.Classes.Contains(FilterValues[0]))
                && (FilterValues[1] == "All" || x.LevelText == FilterValues[1])
                && (FilterValues[2] == "All" || x.School == FilterValues[2])
                && (FilterValues[3] == "All" || x.Save == FilterValues[3])
                && (FilterValues[4] == "All" || x.Target == FilterValues[4])
                && (FilterValues[5] == "All" || x.Caster == FilterValues[5]))
            .ToList();

        if (_selected != null && !_filtered.Contains(_selected))
        {
            _selected = null;
        }
    }

    // ============================================================================================
    // Targeting on the map
    // ============================================================================================

    // Areas centred on the caster (Destructive Wave...): a DM spell has no caster, so the DM clicks
    // where an invisible stand-in stands, then the direction it faces (Pyrae, 2026-11-08). Cones and
    // lines from the caster (Burning Hands) already work that way.
    internal static bool IsCasterCentred(EffectDescription effect) =>
        effect != null && effect.IsAoE && effect.RangeType == RuleDefinitions.RangeType.Self &&
        effect.ShapeType is MetricsDefinitions.GeometricShapeType.Sphere or MetricsDefinitions.GeometricShapeType.Cube
            or MetricsDefinitions.GeometricShapeType.Cylinder or MetricsDefinitions.GeometricShapeType.WallRing;

    private static Mode ModeFor(EffectDescription effect, bool withCaster)
    {
        // Spells placed on a square (Spiritual Weapon, Flaming Sphere...): only a real caster can
        // cast those; the DM clicks the square.
        if (withCaster && effect.TargetType == RuleDefinitions.TargetType.Position)
        {
            return Mode.Point;
        }

        if (!effect.IsAoE)
        {
            return Mode.Characters;
        }

        if (IsCasterCentred(effect))
        {
            return Mode.TwoPoint;
        }

        return effect.ShapeType switch
        {
            MetricsDefinitions.GeometricShapeType.Cone => Mode.TwoPoint,
            MetricsDefinitions.GeometricShapeType.Line => Mode.TwoPoint,
            MetricsDefinitions.GeometricShapeType.WallLine => Mode.TwoPoint,
            MetricsDefinitions.GeometricShapeType.Sphere => Mode.Point,
            MetricsDefinitions.GeometricShapeType.Cube => Mode.Point,
            MetricsDefinitions.GeometricShapeType.Cylinder => Mode.Point,
            MetricsDefinitions.GeometricShapeType.WallRing => Mode.Point,
            _ => Mode.Characters
        };
    }

    private static void StartTargeting(Mode mode)
    {
        var caster = Caster;
        var effect = _selected?.Spell?.EffectDescription;

        // A self-only spell cast by a creature needs no picking.
        if (caster != null && effect != null && mode == Mode.Characters && effect.TargetType == RuleDefinitions.TargetType.Self)
        {
            SendCastAs(new List<GameLocationCharacter> { caster }, caster.LocationPosition);
            return;
        }

        _mode = mode;
        _withCaster = caster != null;
        _clickReady = false;
        _haveFirstPoint = false;
        _darts = mode == Mode.Characters ? DartsFor(effect, _castLevel) : 0;
        MapTargets.Clear();
        DmSpawnMenu.CloseForMap();

        // With a caster, cones / lines / caster-centred areas start at the caster: one click.
        if (caster != null && mode == Mode.TwoPoint)
        {
            _haveFirstPoint = true;
            _firstCell = caster.LocationPosition;
        }

        var spellName = _selected?.Title ?? "?";
        var by = caster != null ? $" (cast by {caster.Name})" : string.Empty;
        DmOverlay.Show(mode switch
        {
            Mode.Characters when _darts > 0 =>
                $"{spellName}{by}: {_darts} darts - click a creature for each (the same one again for another, Shift+click takes one off). " +
                "It goes off once all are placed; right-click goes off early (Esc cancels).",
            Mode.Characters => $"{spellName}{by}: click characters to add/remove them, then right-click to cast (Esc cancels).",
            Mode.Point when effect != null && effect.TargetType == RuleDefinitions.TargetType.Position =>
                $"{spellName}{by}: click the square where it appears (right-click or Esc cancels).",
            Mode.Point => $"{spellName}{by}: click the centre of the area (right-click or Esc cancels).",
            _ when caster != null && IsCasterCentred(effect) => $"{spellName}{by}: click anywhere on the map to cast (right-click or Esc cancels).",
            _ when caster != null => $"{spellName}{by}: click the direction (right-click or Esc cancels).",
            _ when IsCasterCentred(effect) =>
                $"{spellName}: click where the (invisible) caster stands, then click the direction it faces (right-click or Esc cancels).",
            _ => $"{spellName}: click where it starts, then click the direction (right-click or Esc cancels)."
        });
    }

    // "Cast as": click a creature on the map; it becomes the caster of the next spells.
    private static void StartPickingCaster()
    {
        _mode = Mode.PickCaster;
        _withCaster = false;
        _clickReady = false;
        MapTargets.Clear();
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show("Cast as: click the creature that casts the spell (right-click or Esc cancels).");
    }

    // Traps (DmTraps): click the spot where the trap goes off, then the creatures it hits.
    internal static void StartTrapTargeting(string trapTitle)
    {
        _mode = Mode.TrapSpot;
        _withCaster = false;
        _clickReady = false;
        MapTargets.Clear();
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show($"{trapTitle}: click the spot where it goes off (right-click or Esc cancels).");
    }

    internal static void CancelTargeting(string why)
    {
        if (_mode == Mode.None)
        {
            return;
        }

        var pickingCaster = _mode == Mode.PickCaster;
        _mode = Mode.None;
        _withCaster = false;
        _darts = 0;
        MapTargets.Clear();
        _shape?.Hide();

        if (why != null)
        {
            DmOverlay.Show(why);
        }

        // Picking the caster is a step of setting up a cast: back to the menu afterwards.
        if (pickingCaster && Gui.GameLocation != null)
        {
            DmSpawnMenu.OpenKeepTab();
        }
    }

    // Called every frame (DmOverlay.Update).
    internal static void Update()
    {
        if (_mode == Mode.None)
        {
            return;
        }

        if (Gui.GameLocation == null)
        {
            CancelTargeting(null);
            return;
        }

        if (!_clickReady && !Input.GetMouseButton(0))
        {
            _clickReady = true;
        }

        if (Input.GetKeyDown(KeyCode.Escape))
        {
            CancelTargeting("Cancelled.");
            return;
        }

        // The caster died or left while targeting: never fall back to an unseen-DM cast by surprise.
        if (_withCaster && Caster == null)
        {
            CancelTargeting("The caster is gone - spell cancelled.");
            return;
        }

        UpdatePreview();
    }

    // Left click on the map while targeting. Returns true if used (it must not reach the game).
    internal static bool HandleMapClick(Cursor cursor, bool isMainClick)
    {
        if (_mode == Mode.None)
        {
            return false;
        }

        if (!isMainClick || !_clickReady)
        {
            return true;
        }

        if (_mode is Mode.Characters or Mode.TrapTargets or Mode.PickCaster)
        {
            var hovered = ServiceRepository.GetService<IGameLocationSelectionService>()?.HoveredCharacters;
            var character = hovered?.FirstOrDefault(c => c?.RulesetCharacter != null && !DmSideline.IsSidelined(c.RulesetCharacter));

            if (character == null)
            {
                DmOverlay.Show("No character under the mouse.");
                return true;
            }

            if (_mode == Mode.PickCaster)
            {
                if (character.RulesetCharacter.IsDeadOrDyingOrUnconscious)
                {
                    DmOverlay.Show($"{character.Name} can't cast right now (down) - pick another creature.");
                    return true;
                }

                _caster = character;
                CancelTargeting($"Casting as {character.Name}. Pick a spell and cast it; \"Nobody\" goes back to the unseen DM.");
                return true;
            }

            if (_mode == Mode.Characters && _darts > 0)
            {
                PickDart(character);
                return true;
            }

            if (!MapTargets.Remove(character))
            {
                MapTargets.Add(character);
            }

            DmOverlay.Show(_mode == Mode.TrapTargets
                ? $"{MapTargets.Count} creature(s) hit - right-click to set it off, Esc to cancel."
                : $"{MapTargets.Count} target(s) - right-click to cast, Esc to cancel.");
            return true;
        }

        if (cursor is not CursorLocation location || !location.HoveredLocationSectorID.IsValid)
        {
            DmOverlay.Show("No floor under the mouse - pick another spot.");
            return true;
        }

        var cell = location.HoveredLocation;

        if (_mode == Mode.TrapSpot)
        {
            _trapCell = cell;
            _mode = Mode.TrapTargets;
            DmOverlay.Show("Now click the creatures it hits (click again to take one off). Right-click sets it off - with nobody picked it is just the effect. Esc cancels.");
            return true;
        }

        // Cast by a creature: the game works out who is in the area itself.
        if (_withCaster)
        {
            SendCastAs(new List<GameLocationCharacter>(), cell);
            CancelTargeting(null);
            return true;
        }

        if (_mode == Mode.TwoPoint && !_haveFirstPoint)
        {
            _haveFirstPoint = true;
            _firstCell = cell;
            DmOverlay.Show("Now click the direction.");
            return true;
        }

        // Area: work out who is inside and cast.
        ComputeArea(cell, out var origin, out var direction);
        var affected = new List<GameLocationCharacter>();
        var effect = _selected.Spell.EffectDescription;

        ServiceRepository.GetService<IGameLocationTargetingService>().ComputeTargetsOfAreaOfEffect(
            origin, direction, default, effect.ShapeType, RuleDefinitions.Side.Neutral, effect,
            effect.TargetParameter, effect.TargetParameter2, affected, false, null, null, null, null, null,
            true, effect.AffectOnlyGround);

        affected.RemoveAll(c => c?.RulesetCharacter == null || DmSideline.IsSidelined(c.RulesetCharacter));
        SendCast(affected, origin, direction);
        CancelTargeting(null);
        return true;
    }

    // --- Darts (Magic Missile, Scorching Ray, Eldritch Blast...) ----------------------------------

    // Spells whose targets may repeat (the game's "Individuals": one click per dart / ray).
    internal static bool AllowsRepeats(EffectDescription effect) =>
        effect != null && !effect.IsAoE && effect.TargetType == RuleDefinitions.TargetType.Individuals;

    // How many darts the spell has at this level, as the game counts them (RulesetEffectSpell.
    // ComputeTargetParameter): its own number, plus one per slot level above (Magic Missile), or by
    // caster level for cantrips (Eldritch Blast). 0 = not a dart spell (one target, or targets once each).
    private static int DartsFor(EffectDescription effect, int castLevel)
    {
        if (!AllowsRepeats(effect) || _selected == null)
        {
            return 0;
        }

        var spellLevel = _selected.Spell.SpellLevel;
        var count = effect.TargetParameter;

        if (effect.EffectAdvancement != null)
        {
            if (effect.HasAdditionalSlotAdvancement && spellLevel > 0)
            {
                count += effect.EffectAdvancement.ComputeAdditionalTargetsBySlotDelta(castLevel - spellLevel);
            }
            else if (effect.HasCasterLevelAdvancement && spellLevel == 0)
            {
                count += effect.EffectAdvancement.ComputeAdditionalTargetsByCasterLevel(castLevel);
            }
        }

        return count > 1 ? count : 0;
    }

    // A click on a creature while placing darts: one more dart on it (Shift: one fewer).
    private static void PickDart(GameLocationCharacter character)
    {
        var name = _selected?.Title ?? "?";
        // The level may have been changed meanwhile (the menu stays open on a second monitor).
        _darts = Mathf.Max(1, DartsFor(_selected?.Spell?.EffectDescription, _castLevel));

        if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
        {
            if (!MapTargets.Remove(character))
            {
                DmOverlay.Show($"{character.Name} has no dart to take off.");
                return;
            }
        }
        else
        {
            MapTargets.Add(character);
        }

        if (MapTargets.Count >= _darts)
        {
            CastOnPicked();
            return;
        }

        DmOverlay.Show($"{name}: {MapTargets.Count} of {_darts} darts placed" +
                       (MapTargets.Count > 0 ? $" ({string.Join(", ", Counted(MapTargets))})" : string.Empty) +
                       " - right-click goes off now, Esc cancels.");
    }

    // "Goblin x2, Orc" for a list that may name a creature more than once.
    private static IEnumerable<string> Counted(List<GameLocationCharacter> list) =>
        list.GroupBy(c => c).Select(g => g.Count() > 1 ? $"{g.Key.Name} x{g.Count().ToString(CultureInfo.InvariantCulture)}" : g.Key.Name);

    // Cast on the picked characters (single-target spells and darts).
    private static void CastOnPicked()
    {
        if (_withCaster)
        {
            SendCastAs(MapTargets.ToList(), MapTargets[0].LocationPosition);
        }
        else
        {
            SendCast(MapTargets.ToList(), CellCenter(MapTargets[0]), Vector3.forward);
        }

        CancelTargeting(null);
    }

    // Right click while targeting: cast on the picked characters, or cancel.
    internal static bool HandleRightClick()
    {
        if (_mode == Mode.None)
        {
            return false;
        }

        if (_mode == Mode.TrapTargets)
        {
            DmTraps.Send(MapTargets.ToList(), _trapCell);
            CancelTargeting(null);
        }
        else if (_mode == Mode.Characters && MapTargets.Count > 0)
        {
            CastOnPicked();
        }
        else
        {
            CancelTargeting("Cancelled.");
        }

        return true;
    }

    private static void ComputeArea(int3 cell, out Vector3 origin, out Vector3 direction)
    {
        var positioning = ServiceRepository.GetService<IGameLocationPositioningService>();
        var effect = _selected.Spell.EffectDescription;
        origin = default;
        direction = Vector3.forward;

        // Cast by a creature: exactly what the game's casting works out from the same click
        // (CharacterActionMagicEffect), so the outline shows what the cast will do.
        var caster = _withCaster ? Caster : null;

        if (caster != null)
        {
            var aim = AimPoint(effect, cell);

            if (effect.TargetType == RuleDefinitions.TargetType.Cube && effect.RangeType == RuleDefinitions.RangeType.Distance)
            {
                var size = effect.TargetParameter;
                aim += new Vector3(0f, 0.5f * size - 0.5f, 0f);

                if (size % 2 == 0)
                {
                    aim += new Vector3(0.5f, 0f, 0.5f);
                }
            }

            ServiceRepository.GetService<IGameLocationTargetingService>().ComputeTargetingParameters(
                aim, caster, caster.LocationPosition, effect.ShapeType, effect.RangeType, ref origin, ref direction);
            return;
        }

        if (_mode == Mode.TwoPoint)
        {
            origin = positioning.GetWorldPositionFromGridPosition(_firstCell);
            var target = positioning.GetWorldPositionFromGridPosition(cell);
            var flat = new Vector3(target.x - origin.x, 0f, target.z - origin.z);
            direction = flat.sqrMagnitude > 0.01f ? flat.normalized : Vector3.forward;

            // Caster-centred: the area sits on the stand-in's spot exactly as a one-click area would.
            if (IsCasterCentred(effect))
            {
                var facing = direction;
                ServiceRepository.GetService<IGameLocationTargetingService>().ComputeTargetingParameters(
                    origin, null, default, effect.ShapeType, RuleDefinitions.RangeType.Distance, ref origin, ref direction);
                direction = facing;
            }

            return;
        }

        var aimed = positioning.GetWorldPositionFromGridPosition(cell);
        ServiceRepository.GetService<IGameLocationTargetingService>().ComputeTargetingParameters(
            aimed, null, default, effect.ShapeType, RuleDefinitions.RangeType.Distance, ref origin, ref direction);
    }

    // Where a click on this square aims, the way the game's own spell cursor does it: areas that
    // start at the caster (cones, lines...) aim half a square above the floor.
    internal static Vector3 AimPoint(EffectDescription effect, int3 cell)
    {
        var point = ServiceRepository.GetService<IGameLocationPositioningService>().GetWorldPositionFromGridPosition(cell);
        return RuleDefinitions.IsUsingFloatingImpactPoint(effect.RangeType, effect.TargetType) ? point + new Vector3(0f, 0.5f, 0f) : point;
    }

    // The game's own area outline, following the mouse.
    private static void UpdatePreview()
    {
        if (_mode is not (Mode.Point or Mode.TwoPoint) || _selected == null)
        {
            _shape?.Hide();
            return;
        }

        if (_mode == Mode.TwoPoint && !_haveFirstPoint)
        {
            _shape?.Hide();
            return;
        }

        if (!EnsureShape())
        {
            return;
        }

        var cursor = ServiceRepository.GetService<ICursorService>()?.CurrentCursor as CursorLocation;

        if (cursor == null || !cursor.HoveredLocationSectorID.IsValid)
        {
            return;
        }

        ComputeArea(cursor.HoveredLocation, out var origin, out var direction);
        var effect = _selected.Spell.EffectDescription;
        var p1 = effect.TargetParameter;
        var p2 = effect.TargetParameter2;
        var tc = GameConfiguration.TargetingConfiguration;

        switch (effect.ShapeType)
        {
            case MetricsDefinitions.GeometricShapeType.Line:
            case MetricsDefinitions.GeometricShapeType.WallLine:
                _shape.UpdateLinePosition(origin, direction, p1, tc.LineNormalizedRadius, tc.LineMargin, true);
                break;
            case MetricsDefinitions.GeometricShapeType.Cone:
                _shape.UpdateConePosition(origin, direction, p1, tc.ConeMargin, true);
                break;
            case MetricsDefinitions.GeometricShapeType.Cube:
                _shape.UpdateCubePosition_Regular(origin, p1, 1, true, true);
                break;
            case MetricsDefinitions.GeometricShapeType.Sphere:
                _shape.UpdateSpherePosition(origin, p1, true);
                break;
            case MetricsDefinitions.GeometricShapeType.Cylinder:
            case MetricsDefinitions.GeometricShapeType.WallRing:
                var radius = effect.TargetType == RuleDefinitions.TargetType.CylinderWithDiameter ? p1 * 0.5f : p1;
                _shape.UpdateCylinderPosition(origin, radius, p2, true, true);
                break;
            default:
                _shape.Hide();
                return;
        }

        _shape.SetParticleSystemStartColor(true);
    }

    private static bool EnsureShape()
    {
        if (_shape != null)
        {
            return true;
        }

        try
        {
            var cursor = Resources.FindObjectsOfTypeAll<CursorLocationGeometricShape>().FirstOrDefault();
            var prefab = cursor == null ? null : Traverse.Create(cursor).Field("geometricShapePrefab").GetValue<GameObject>();

            if (prefab == null)
            {
                Main.Log("Spell tool: area outline not available (game prefab not found)");
                return false;
            }

            var go = UnityEngine.Object.Instantiate(prefab);
            UnityEngine.Object.DontDestroyOnLoad(go);
            _shape = go.GetComponent<GeometricShape>();
            return _shape != null;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Cast spell", "area outline", ex);
            return false;
        }
    }

    // Markers on the map while targeting: numbers over picked characters, the caster, the trap's spot.
    internal static void OnGUI()
    {
        if (_mode == Mode.None)
        {
            return;
        }

        var camera = Camera.main;

        if (camera == null)
        {
            return;
        }

        _markStyle ??= new GUIStyle(GUI.skin.box) { fontSize = 22, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };

        void Mark(int3 cell, float height, string text, float width)
        {
            var screen = camera.WorldToScreenPoint(new Vector3(cell.x + 0.5f, cell.y + height, cell.z + 0.5f));

            if (screen.z > 0)
            {
                GUI.Box(new Rect(screen.x - width / 2f, Screen.height - screen.y - 18, width, 36), text, _markStyle);
            }
        }

        if (_mode == Mode.Characters && _darts > 0)
        {
            // Darts: one mark per creature with its number of darts.
            foreach (var group in MapTargets.GroupBy(c => c))
            {
                Mark(group.Key.LocationPosition, 2.2f, "x" + group.Count().ToString(CultureInfo.InvariantCulture), 50f);
            }
        }
        else if (_mode is Mode.Characters or Mode.TrapTargets)
        {
            for (var i = 0; i < MapTargets.Count; i++)
            {
                Mark(MapTargets[i].LocationPosition, 2.2f, (i + 1).ToString(CultureInfo.InvariantCulture), 36f);
            }
        }

        if (_mode == Mode.TrapTargets)
        {
            Mark(_trapCell, 0.6f, "Trap", 80f);
        }

        if (_withCaster && Caster != null)
        {
            Mark(_caster.LocationPosition, 2.9f, "Caster", 100f);
        }
    }

    // ============================================================================================
    // Casting (synced)
    // ============================================================================================

    internal static int CurrentDc()
    {
        if (_dcChoice >= 0)
        {
            return DcChoices[_dcChoice].Dc;
        }

        return int.TryParse(_manualDc, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dc) ? Mathf.Clamp(dc, 1, 40) : 15;
    }

    private static Vector3 CellCenter(GameLocationCharacter character) =>
        character == null ? Vector3.zero
            : ServiceRepository.GetService<IGameLocationPositioningService>().GetWorldPositionFromGridPosition(character.LocationPosition);

    private static void SendCast(List<GameLocationCharacter> targets, Vector3 origin, Vector3 direction)
    {
        if (_selected == null)
        {
            return;
        }

        // A lasting area (Stinking Cloud, Darkness, Fog Cloud...) is cast even on an empty spot -
        // whoever walks in later is affected.
        if (targets.Count == 0 && !IsLastingArea(_selected.Spell.EffectDescription))
        {
            DmOverlay.Show($"{_selected.Title}: nobody in the area - nothing cast.");
            return;
        }

        int.TryParse(_attackBonus, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bonus);

        DmNetwork.Send(DmNetwork.DmCommand.CastSpell,
            _selected.Spell.Name,
            _castLevel,
            CurrentDc(),
            _rollAttack,
            bonus,
            targets.Select(c => c.RulesetCharacter.Guid.ToString(CultureInfo.InvariantCulture)).ToArray(),
            new[] { origin.x, origin.y, origin.z, direction.x, direction.y, direction.z });
    }

    // "Cast as": the chosen creature casts the spell for real (DmCastAs, on every PC).
    private static void SendCastAs(List<GameLocationCharacter> targets, int3 cell)
    {
        var caster = Caster;

        if (_selected == null || caster == null)
        {
            DmOverlay.Show("The caster is gone - nothing cast.");
            return;
        }

        int.TryParse(_attackBonus, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bonus);

        DmNetwork.Send(DmNetwork.DmCommand.CastAs,
            caster.RulesetCharacter.Guid.ToString(CultureInfo.InvariantCulture),
            _selected.Spell.Name,
            _castLevel,
            CurrentDc(),
            bonus,
            targets.Select(c => c.RulesetCharacter.Guid.ToString(CultureInfo.InvariantCulture)).ToArray(),
            new[] { cell.x, cell.y, cell.z });
    }

    // Runs on every PC at the scheduled tick.
    internal static IEnumerator CastAsync(string sender, string spellName, int castLevel, int dc, bool rollAttack,
        int bonus, string[] targetIds, float[] place)
    {
        try
        {
            Applying = true;
            Cast(sender, spellName, castLevel, dc, rollAttack, bonus, targetIds, place);
        }
        catch (Exception ex)
        {
            Main.Log($"DM spell '{spellName}' failed: {ex}");
            DmOverlay.Show($"DM spell failed - see the log.");
        }
        finally
        {
            Applying = false;
        }

        yield break;
    }

    private static void Cast(string sender, string spellName, int castLevel, int dc, bool rollAttack, int bonus,
        string[] targetIds, float[] place)
    {
        var spell = DatabaseRepository.GetDatabase<SpellDefinition>().GetElement(spellName, true);
        var wrapper = DmSpellEffects.GetWrapper(spell);

        if (spell == null || wrapper == null)
        {
            Main.Log($"DM spell: unknown spell '{spellName}'");
            return;
        }

        // Targets in the order sent (the same on every PC). A dart spell lists a creature once per dart.
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();
        var everyone = service.PartyCharacters.Concat(service.GuestCharacters).Concat(service.AllValidEntities)
            .Where(c => c?.RulesetCharacter != null)
            .Distinct()
            .ToList();
        var effect = spell.EffectDescription;
        var targets = new List<GameLocationCharacter>();

        foreach (var id in targetIds)
        {
            var guid = ulong.Parse(id, CultureInfo.InvariantCulture);
            var target = everyone.FirstOrDefault(c => c.RulesetCharacter.Guid == guid);

            if (target != null && (AllowsRepeats(effect) || !targets.Contains(target)))
            {
                targets.Add(target);
            }
        }

        var advancement = effect.EffectAdvancement;
        var addDice = advancement == null ? 0
            : spell.SpellLevel == 0 ? advancement.ComputeAdditionalDiceByCasterLevel(castLevel)
            : advancement.ComputeAdditionalDiceBySlotDelta(castLevel - spell.SpellLevel);

        var title = Gui.Localize(spell.GuiPresentation.Title);
        var hits = new List<GameLocationCharacter>();
        var crits = new List<GameLocationCharacter>();
        var report = new StringBuilder($"DM spell {title} (level {castLevel}, DC {dc}) by {sender}:");

        foreach (var target in targets)
        {
            if (!rollAttack)
            {
                hits.Add(target);
                continue;
            }

            var roll = RuleDefinitions.RollDie(RuleDefinitions.DieType.D20, RuleDefinitions.AdvantageType.None, out _, out _);
            var ac = target.RulesetCharacter.GetAttribute(AttributeDefinitions.ArmorClass, true)?.CurrentValue ?? 10;
            var total = roll + bonus;
            var result = roll == 20 ? "CRIT" : roll == 1 ? "miss (natural 1)" : total >= ac ? "hit" : "miss";
            report.Append($" {target.Name} (AC {ac}) rolled {roll}+{bonus}={total} {result};");
            ConsoleLine($"{title} attack on {target.Name}: rolled {roll} + {bonus} = {total} vs AC {ac} - {result.ToUpperInvariant()}");

            if (roll == 20)
            {
                crits.Add(target);
            }
            else if (roll != 1 && total >= ac)
            {
                hits.Add(target);
            }
        }

        if (!rollAttack)
        {
            report.Append($" {string.Join(", ", Counted(targets))}");
        }

        // Raise-the-dead spells: say why one won't work (alive, or dead too long - e.g. Revivify is 1 minute).
        var revive = effect.EffectForms.FirstOrDefault(f => f.FormType == EffectForm.EffectFormType.Revive)?.ReviveForm;

        if (revive != null)
        {
            var now = ServiceRepository.GetService<IGameService>()?.Game?.GameCampaign?.GameTime?.GetTimeCode() ?? 0;

            foreach (var target in targets)
            {
                var ruleset = target.RulesetCharacter;
                var line = !ruleset.IsDead ? $"{target.Name} is not dead - nothing to revive."
                    : revive.MaxSecondsSinceDeath > 0 && now - ruleset.TimeOfDeath > revive.MaxSecondsSinceDeath
                        ? $"{target.Name} has been dead {now - ruleset.TimeOfDeath} s - too late for {title} (limit {revive.MaxSecondsSinceDeath} s)."
                        : null;

                if (line != null)
                {
                    Main.Log("DM spell: " + line);
                    ConsoleLine(title + ": " + line);

                    if (DmNetwork.IsHost)
                    {
                        DmOverlay.Show(line);
                    }
                }
            }
        }

        Main.Log(report.ToString());
        // The summary names the DM - show it on the DM's screen only (players just see the combat log).
        if (DmNetwork.IsHost)
        {
            DmOverlay.Show(report.ToString());
        }

        var origin = new Vector3(place[0], place[1], place[2]);
        var direction = new Vector3(place[3], place[4], place[5]);
        var cell = new int3(Mathf.FloorToInt(origin.x), Mathf.FloorToInt(origin.y), Mathf.FloorToInt(origin.z));

        PlayStandInVisual(effect, title, origin, direction);
        PlayAreaVisual(effect, title, origin, direction);
        Trigger(wrapper, hits, addDice, dc, cell);

        if (crits.Count > 0)
        {
            // Critical hit: roll the spell's damage dice twice.
            var baseDice = effect.EffectForms.FirstOrDefault(f => f.FormType == EffectForm.EffectFormType.Damage)?.DamageForm?.DiceNumber ?? 0;
            Trigger(wrapper, crits, addDice + baseDice, dc, cell);
        }

        // Plain "who was hit by what" lines - no caster named (Pyrae: the players work out where it came
        // from). Only where the game's own lines never name the spell: not for spells with a saving
        // throw (the save line names it) and not after a rolled attack (our attack line names it).
        var hurts = effect.EffectForms.Any(f => f.FormType == EffectForm.EffectFormType.Damage);

        if (!rollAttack && !(hurts && effect.HasSavingThrow))
        {
            var verb = hurts ? "was hit by" : "was affected by";

            // Darts: one line per creature ("Goblin was hit by Magic Missile x3.").
            foreach (var group in hits.GroupBy(t => t))
            {
                ConsoleLine($"{group.Key.Name} {verb} {title}{(group.Count() > 1 ? " x" + group.Count().ToString(CultureInfo.InvariantCulture) : string.Empty)}.");
            }
        }

        foreach (var target in crits)
        {
            ConsoleLine($"{target.Name} took a critical hit from {title}!");
        }
    }

    // A line in the game's own combat log (every PC writes it, so everyone sees it).
    private static void ConsoleLine(string text)
    {
        try
        {
            ServiceRepository.GetService<IGameService>()?.Game?.GameConsole?.LogSimpleLine(text);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Combat log", "adding a line", ex);
        }
    }

    // The spell's own area effect (Fireball's blast, Burning Hands' flames) - normally started from
    // the caster's cast, which we don't have.
    private static void PlayAreaVisual(EffectDescription effect, string title, Vector3 origin, Vector3 direction)
    {
        if (!effect.IsAoE)
        {
            return;
        }

        try
        {
            var zone = effect.EffectParticleParameters?.ZoneParticle;

            if (zone == null)
            {
                return;
            }

            var positioning = ServiceRepository.GetService<IGameLocationPositioningService>();
            var parameters = new ParticleSentParameters
            {
                Source = title,
                ImpactPoint = origin,
                Origin = origin,
                Direction = direction,
                ImpactRotation = Quaternion.LookRotation(direction.sqrMagnitude > 0.01f ? direction : Vector3.forward),
                ImpactPlanePoint = positioning.GetImpactPlanePosition(origin),
                Duration = 1f,
                ComputedTargetParameter = effect.TargetParameter
            };

            WorldLocationPoolManager.GetElement(zone, activeState: true).GetComponent<ParticleSetup>().Setup(parameters);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Cast spell", "area visual (effect still applied)", ex);
        }
    }

    // Caster-centred areas: the animation that normally plays on the caster, played at the invisible
    // stand-in's spot, facing the chosen direction.
    private static void PlayStandInVisual(EffectDescription effect, string title, Vector3 origin, Vector3 direction)
    {
        if (!IsCasterCentred(effect))
        {
            return;
        }

        try
        {
            var particles = effect.EffectParticleParameters;
            var prefab = particles?.CasterSelfParticle;

            if (prefab == null)
            {
                prefab = particles?.CasterParticle;
            }

            if (prefab == null)
            {
                Main.Log($"DM spell {title}: no caster animation to play");
                return;
            }

            var facing = direction.sqrMagnitude > 0.01f ? direction : Vector3.forward;
            var rotation = Quaternion.LookRotation(facing);
            var positioning = ServiceRepository.GetService<IGameLocationPositioningService>();
            var parameters = new ParticleSentParameters
            {
                Source = title,
                ImpactPoint = origin,
                Origin = origin,
                Direction = facing,
                ImpactRotation = rotation,
                ImpactPlanePoint = positioning.GetImpactPlanePosition(origin),
                Duration = 1f,
                ComputedTargetParameter = effect.TargetParameter
            };

            var element = WorldLocationPoolManager.GetElement(prefab, activeState: true);
            element.transform.SetPositionAndRotation(origin, rotation);
            element.GetComponent<ParticleSetup>()?.Setup(parameters);

            // Without a caster to follow, keep it on the stand-in's spot.
            element.transform.SetPositionAndRotation(origin, rotation);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Cast spell", "stand-in visual (effect still applied)", ex);
        }
    }

    private static void Trigger(EnvironmentEffectDefinition wrapper, List<GameLocationCharacter> targets, int addDice, int dc, int3 cell)
    {
        if (targets.Count == 0 && !IsLastingArea(wrapper?.EffectDescription))
        {
            return;
        }

        if (ServiceRepository.GetService<IGameLocationEnvironmentService>() is not GameLocationEnvironmentManager environment)
        {
            Main.Log("DM spell: environment service missing");
            return;
        }

        var effect = ServiceRepository.GetService<IRulesetImplementationService>().InstantiateEffectEnvironment(
            null, wrapper, dc, addDice, false, default, cell, "DMSpell", false);
        PlaceLastingArea(effect, cell);

        var affected = Traverse.Create(environment).Field("affectedCharacters").GetValue<List<GameLocationCharacter>>();
        affected.Clear();
        affected.AddRange(targets);

        // Visuals: the game plays the effect's particles at this spot.
        try
        {
            var origin = ServiceRepository.GetService<IGameLocationPositioningService>().GetWorldPositionFromGridPosition(cell);
            environment.EnvironmentEffectTriggered?.Invoke(effect, origin);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Cast spell", "visuals (effect still applied)", ex);
        }

        AccessTools.Method(typeof(GameLocationEnvironmentManager), "TriggerEnvironmentEffect", new[] { typeof(RulesetEffectEnvironment) })
            .Invoke(environment, new object[] { effect });

        // Lasting area: make sure it sits on the cast spot, then have the game work out the squares
        // it covers now (that draws the cloud and makes walking in / starting a turn in it count).
        if (PlaceLastingArea(effect, cell))
        {
            try
            {
                AccessTools.Method(typeof(GameLocationEnvironmentManager), "UpdateTopologyChangesOfGlobalEffects")
                    ?.Invoke(environment, new object[] { null });
            }
            catch (Exception ex)
            {
                DmErrors.Report("Cast spell", "lasting area refresh", ex);
            }
        }

    }

    // Spells whose area stays on the map for a while (clouds, darkness, walls of fire...).
    internal static bool IsLastingArea(EffectDescription d) =>
        d != null && d.IsAoE && d.DurationType != RuleDefinitions.DurationType.Instantaneous &&
        (d.RecurrentEffect != RuleDefinitions.RecurrentEffect.No || d.HasFormOfType(EffectForm.EffectFormType.Topology));

    // A trap effect's map position is never set by the game (a spell's is set by its caster's cast),
    // so a lasting DM area sat at the map's corner square 0,0,0 and covered nothing there
    // (v0.19.4 report: trackedCells=0). Returns true when the effect has a map position to set.
    private static bool PlaceLastingArea(RulesetEffect effect, int3 cell)
    {
        if (effect?.EntityImplementation is not GameLocationEffect location)
        {
            return false;
        }

        location.Position = cell;
        location.Position2 = cell;
        location.SourceOriginalPosition = cell;
        return true;
    }

    // --- Remembered attack bonus ----------------------------------------------------------------

    private static void LoadBonus()
    {
        if (_bonusLoaded)
        {
            return;
        }

        _bonusLoaded = true;
        _attackBonus = PlayerPrefs.GetString("SolastaDMMod.Spell.AttackBonus", "5");
    }

    private static void SaveBonus()
    {
        PlayerPrefs.SetString("SolastaDMMod.Spell.AttackBonus", _attackBonus);
        PlayerPrefs.Save();
    }
}

// One "trap" effect per spell, registered in the game's database so lasting effects survive
// save and reload (the save refers to them by name).
internal static class DmSpellEffects
{
    private static bool _registered;
    private static readonly Dictionary<string, EnvironmentEffectDefinition> Wrappers = new();

    internal static EnvironmentEffectDefinition GetWrapper(SpellDefinition spell)
    {
        if (spell == null)
        {
            return null;
        }

        RegisterAll();
        return Wrappers.TryGetValue(spell.Name, out var wrapper) ? wrapper : null;
    }

    internal static void RegisterAll()
    {
        if (_registered)
        {
            return;
        }

        var spells = DatabaseRepository.GetDatabase<SpellDefinition>();
        var db = DatabaseRepository.GetDatabase<EnvironmentEffectDefinition>();

        if (spells == null || db == null)
        {
            return; // database not loaded yet
        }

        _registered = true;

        foreach (var spell in spells)
        {
            if (spell?.EffectDescription == null)
            {
                continue;
            }

            var name = DmSpellTool.WrapperPrefix + spell.Name;

            if (db.TryGetElement(name, out var existing))
            {
                Wrappers[spell.Name] = existing;
                continue;
            }

            var wrapper = ScriptableObject.CreateInstance<EnvironmentEffectDefinition>();
            wrapper.name = name;
            Traverse.Create(wrapper).Field("guid").SetValue(MakeGuid(name));
            Traverse.Create(wrapper).Field("guiPresentation").SetValue(spell.GuiPresentation);
            Traverse.Create(wrapper).Field("effectDescription").SetValue(spell.EffectDescription);
            db.Add(wrapper);
            Wrappers[spell.Name] = wrapper;
        }
    }

    // Same id for the same spell on every PC and in every session.
    private static string MakeGuid(string name)
    {
        using var md5 = MD5.Create();
        return new Guid(md5.ComputeHash(Encoding.UTF8.GetBytes("SolastaDMMod/" + name))).ToString();
    }
}

// Register the spell effects once the game database (and UB's spells) is loaded.
[HarmonyPatch(typeof(GameManager), nameof(GameManager.BindPostDatabase))]
internal static class DmSpellEffectsRegisterPatch
{
    private static void Postfix()
    {
        try
        {
            DmSpellEffects.RegisterAll();
        }
        catch (Exception ex)
        {
            DmErrors.Report("Cast spell", "registering effects", ex);
        }
    }
}

// Healing (and a few other effect types) read the caster's details and crashed with no caster.
// While a DM spell applies, non-damage forms get the target itself as the "caster" (it adds
// nothing: no ability modifier, as Pyrae chose). Damage keeps no caster.
// v0.20.0: also when a lasting DM spell applies again later (at a creature's turn start, or when it
// walks in) - that happens outside the cast, with no caster again, and crashed the same way the
// cloud did (review, 2026-11-09).
[HarmonyPatch(typeof(RulesetImplementationManager), nameof(RulesetImplementationManager.ApplyEffectForm))]
internal static class DmSpellCasterForFormsPatch
{
    private static bool IsDmSpell(RulesetEffect effect) =>
        effect is RulesetEffectEnvironment { EnvironmentEffectDefinition: not null } environment
        && environment.EnvironmentEffectDefinition.Name.StartsWith(DmSpellTool.WrapperPrefix, StringComparison.Ordinal);

    private static void Prefix(EffectForm effectForm, ref RulesetImplementationDefinitions.ApplyFormsParams formsParams)
    {
        try
        {
            if (formsParams.sourceCharacter != null || effectForm == null
                || effectForm.FormType == EffectForm.EffectFormType.Damage
                || !(DmSpellTool.Applying || IsDmSpell(formsParams.activeEffect)))
            {
                return;
            }

            // Not for cloud objects: with the target as stand-in owner the game made the cloud at the
            // map's corner (0,0,0), owned by whoever was hit (found 2026-11-09). Left with no caster, the
            // patch below skips it; such spells are cast "as" a creature instead.
            if (effectForm.FormType == EffectForm.EffectFormType.Summon && effectForm.SummonForm?.SummonType == SummonForm.Type.EffectProxy)
            {
                return;
            }

            formsParams.sourceCharacter = formsParams.targetCharacter as RulesetCharacter;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Cast spell", "a spell with no caster", ex);
        }
    }
}

// Clouds (Stinking Cloud, Fog Cloud, Darkness...) are a "cloud object" (effect proxy) the game
// creates for the caster. A DM spell has no caster, and the game then crashes at the next turn
// start in the area (Pyrae, 2026-11-09: "Solasta has detected an instability" - NullReference in
// ApplySummonForm). Until DM clouds get an owner, skip making the cloud object when there is no
// caster.
[HarmonyPatch(typeof(RulesetImplementationManagerLocation), nameof(RulesetImplementationManagerLocation.ApplySummonForm))]
internal static class DmSpellNoCasterCloudPatch
{
    private static bool _logged;

    private static bool Prefix(EffectForm effectForm, RulesetImplementationDefinitions.ApplyFormsParams formsParams)
    {
        if (effectForm?.SummonForm?.SummonType != SummonForm.Type.EffectProxy || formsParams.sourceCharacter != null)
        {
            return true;
        }

        if (!_logged)
        {
            _logged = true;
            Main.Log("Cloud object skipped: the effect has no caster (DM spell) - " + formsParams.activeEffect?.SourceDefinition?.Name);
        }

        return false;
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using TA;
using UnityEngine;

namespace SolastaDMMod;

// v0.24.3 Looks panel (DM menu -> Looks; Pyrae 12-06): adjust ONE placed monster live - size, color,
// color strength, effect - and the change shows on every PC (display only; kept in the save as a live
// look). Then "Save look as NAME" makes a new monster from it, with the stats and grid size typed in the
// panel, on every PC, the same way the Dungeon Maker makes custom monsters (a UserMonster in the running
// campaign, built by UserCampaign.LoadUserMonster), and swaps the adjusted monster for the new one in the
// same spot (Pyrae 12-06: "yup ok").
//
// Why a new monster and not a change to the placed one: every copy of a monster shares one definition,
// so changing its stats would change every copy on the map; and the game rereads the grid size each time
// a monster gets a condition, so a placed monster that grew to Large could end up inside a wall.
//
// Where the saved monsters live:
//   * In the running campaign's copy inside every save (Session "UCJson"), exactly like Dungeon Maker
//     monsters - so players get them with the save and a loaded save always has them.
//   * In a file per campaign on the DM's PC (Mods\SolastaDMMod\Looks\<campaign>.txt, Pyrae's option b):
//     when a campaign is loaded on this PC (e.g. "From Disk" after a Dungeon Maker update, whose campaign
//     file doesn't have them), they are put back in before its content is built, so placed ones still load.
internal static class DmLooksPanel
{
    internal static ulong LastPlaced;     // set by DmSpawn on every PC; the DM's panel uses it
    internal static ulong Target;
    private static ulong _autoPicked;

    private static ulong _loadedFor;
    private static DmLooks.Look _look = new();
    private static bool _dirty;
    private static float _lastSend;
    private static string _message = string.Empty;
    private static Vector2 _scroll;

    // Stats typed in the panel (text, so a half-typed number doesn't jump).
    private static string _name = string.Empty, _hp = string.Empty, _ac = string.Empty, _cr = string.Empty;
    private static readonly string[] Abil = new string[6];
    private static readonly string[] AbilNames = { "STR", "DEX", "CON", "INT", "WIS", "CHA" };
    private static readonly List<AttackRow> Attacks = new();
    private static string _grid = string.Empty, _baseGrid = string.Empty;

    private sealed class AttackRow
    {
        public string Title = string.Empty;
        public string ToHit = string.Empty;
        public string Damage = string.Empty;
        public bool HasDamage;
    }

    internal static readonly string[] Grids = { "Tiny", "Small", "Medium", "Large", "Huge", "Gargantuan" };

    // --- picking a monster on the map ---------------------------------------------------------------

    private static bool _picking, _clickReady, _reopenMenu;

    internal static bool IsTargeting => _picking;

    private static void StartPicking()
    {
        _picking = true;
        _clickReady = false;
        _reopenMenu = DmNetwork.IsHost && DmSpawnMenu.CoversMap;
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show("Edit Spawn: click the monster to adjust. Right-click or Esc to cancel.");
    }

    private static void StopPicking(string why)
    {
        if (!_picking)
        {
            return;
        }

        _picking = false;

        if (why != null)
        {
            DmOverlay.Show(why);
        }

        if (_reopenMenu)
        {
            _reopenMenu = false;
            DmSpawnMenu.OpenOnTab(DmSpawnMenu.LooksTab);
        }
    }

    internal static bool HandleMapClick(bool isMainClick)
    {
        if (!_picking)
        {
            return false;
        }

        if (!isMainClick || !_clickReady)
        {
            return true;
        }

        var characters = ServiceRepository.GetService<IGameLocationCharacterService>();
        var hovered = ServiceRepository.GetService<IGameLocationSelectionService>()?.HoveredCharacters;
        var monster = hovered?.FirstOrDefault(c => c?.RulesetCharacter is RulesetCharacterMonster
                                                   && !characters.PartyHasCharacter(c, checkGuest: true, checkProxy: true));

        if (monster == null)
        {
            DmOverlay.Show("Edit Spawn: click a monster (not a party member). Right-click or Esc to cancel.");
            return true;
        }

        Target = monster.Guid;
        StopPicking($"Edit Spawn: adjusting {monster.Name}.");
        return true;
    }

    internal static bool HandleRightClick()
    {
        if (!_picking)
        {
            return false;
        }

        StopPicking("Edit Spawn: picking cancelled.");
        return true;
    }

    internal static void Update()
    {
        if (_picking)
        {
            if (Gui.GameLocation == null)
            {
                _picking = false;
                return;
            }

            if (!_clickReady && !Input.GetMouseButton(0))
            {
                _clickReady = true;
            }

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                StopPicking("Edit Spawn: picking cancelled.");
            }
        }

        // Live changes go out at most 4 times a second while a slider moves.
        if (_dirty && Time.unscaledTime - _lastSend > 0.25f && Target != 0 && _editing == null)
        {
            _dirty = false;
            _lastSend = Time.unscaledTime;
            DmNetwork.Send(DmNetwork.DmCommand.LookLive, Target.ToString(CultureInfo.InvariantCulture), DmLooks.ToTag(_look));
        }
    }

    // --- the panel ----------------------------------------------------------------------------------

    private static GameLocationCharacter FindCharacter(ulong id) =>
        id == 0 ? null : ServiceRepository.GetService<IGameLocationCharacterService>()?.AllValidEntities
            .OfType<GameLocationCharacter>().FirstOrDefault(c => c.Guid == id);

    private static GUIStyle _colorButton, _colorButtonOn, _darkText, _darkTextOn;

    private static GUIStyle DarkText(GUIStyle from)
    {
        var style = new GUIStyle(from);
        style.normal.textColor = style.hover.textColor = style.active.textColor = style.focused.textColor = Color.black;
        style.onNormal.textColor = style.onHover.textColor = Color.black;
        return style;
    }

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        if (!DmNetwork.DmTools || !DmNetwork.IsHost)
        {
            GUILayout.Label("Edit Spawn: only the DM.", labelStyle);
            return;
        }

        if (Gui.GameLocation == null)
        {
            GUILayout.Label("Edit Spawn: works on a map (not the campaign map).", labelStyle);
            return;
        }

        _colorButton ??= new GUIStyle(DmSpawnMenu.SmallButtonStyle) { fontSize = 14 };
        _colorButtonOn ??= new GUIStyle(_colorButton) { fontStyle = FontStyle.Bold };
        _darkText ??= DarkText(_colorButton);
        _darkTextOn ??= DarkText(_colorButtonOn);

        // v0.25.0 Edit Spawn (Pyrae 12-07): editing a saved monster needs no placed monster.
        var editingDef = _editing != null ? DatabaseRepository.GetDatabase<MonsterDefinition>().GetElement(_editing, allowFail: true) : null;

        if (_editing != null && editingDef == null)
        {
            _editing = null;
        }

        if (editingDef != null)
        {
            GUILayout.Label($"EDITING SAVED MONSTER: {Gui.Localize(editingDef.GuiPresentation.Title)}  - fix it and click Save changes "
                            + "(copies on this map are replaced with the fixed one; older saves keep their version)", labelStyle);
            DrawBody(labelStyle, buttonStyle, null, null, editingDef);
            return;
        }

        var character = FindCharacter(Target);

        if (character == null && Target != 0)
        {
            Target = 0;
        }

        // Opening the tab right after placing a monster: adjust that one.
        if (character == null && LastPlaced != 0 && LastPlaced != _autoPicked)
        {
            _autoPicked = LastPlaced;
            character = FindCharacter(LastPlaced);
            Target = character != null ? LastPlaced : 0;
        }

        GUILayout.BeginHorizontal();
        GUILayout.Label(character == null
            ? "No monster chosen. Place one with Spawn mobs (\"No fight yet\" is easiest), or pick one on the map."
            : $"Adjusting: {character.Name}  ({(character.RulesetCharacter as RulesetCharacterMonster)?.MonsterDefinition?.Name})", labelStyle);
        GUILayout.FlexibleSpace();

        if (GUILayout.Button("Use the last placed", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(170), GUILayout.Height(30)))
        {
            Target = FindCharacter(LastPlaced) != null ? LastPlaced : 0;
            _message = Target == 0 ? "No monster placed yet (or it's gone)." : string.Empty;
        }

        if (GUILayout.Button("Pick on the map...", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(170), GUILayout.Height(30)))
        {
            StartPicking();
        }

        GUILayout.EndHorizontal();

        if (character?.RulesetCharacter is not RulesetCharacterMonster monster)
        {
            if (_message.Length > 0)
            {
                GUILayout.Label(_message, labelStyle);
            }

            _savedScroll = GUILayout.BeginScrollView(_savedScroll);
            DrawSavedList(labelStyle);
            GUILayout.EndScrollView();
            return;
        }

        if (_loadedFor != Target)
        {
            LoadFrom(monster);
        }

        DrawBody(labelStyle, buttonStyle, character, monster, null);
    }

    private static Vector2 _savedScroll;
    private static string _editing;   // v0.25.0: internal name of the saved monster being edited

    // The saved monsters of this campaign, each with an Edit button.
    private static void DrawSavedList(GUIStyle labelStyle)
    {
        var campaign = ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaign;
        var saved = campaign?.UserMonsters.Where(u => u.InternalName.StartsWith("DmLook_", StringComparison.Ordinal)).ToList();

        GUILayout.Space(10);
        GUILayout.Label(saved == null || saved.Count == 0
            ? "SAVED MONSTERS: none yet for this campaign."
            : "SAVED MONSTERS (this campaign, also in Spawn mobs):", labelStyle);

        if (saved == null)
        {
            return;
        }

        foreach (var u in saved)
        {
            GUILayout.BeginHorizontal();

            if (GUILayout.Button("Edit", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(80), GUILayout.Height(28)))
            {
                StartEdit(u.InternalName);
            }

            GUILayout.Label("  " + u.Title, labelStyle);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }
    }

    private static void StartEdit(string internalName)
    {
        var def = DatabaseRepository.GetDatabase<MonsterDefinition>().GetElement(internalName, allowFail: true);

        if (def == null)
        {
            _message = "That saved monster isn't in the game any more.";
            return;
        }

        _editing = internalName;
        _dirty = false;
        _message = string.Empty;
        LoadFromDefinition(def, DmLooks.LookFor(def));
        _loadedFor = ulong.MaxValue;   // back to adjusting later: reload the placed monster's values
        Main.Log($"Edit Spawn: editing saved monster {internalName}.");
    }

    // The look + stats + save part of the panel. Adjusting a placed monster: character/monster set;
    // editing a saved monster: editingDef set.
    private static void DrawBody(GUIStyle labelStyle, GUIStyle buttonStyle, GameLocationCharacter character, RulesetCharacterMonster monster,
        MonsterDefinition editingDef)
    {
        var editing = editingDef != null;
        _scroll = GUILayout.BeginScrollView(_scroll);

        // LOOK ---------------------------------------------------------------------------------------
        GUILayout.Space(4);
        GUILayout.Label(editing
            ? "LOOK  - shows on this monster after Save changes"
            : "LOOK  - changes show on every PC right away (looks only, no rules)", labelStyle);

        GUILayout.BeginHorizontal();
        GUILayout.Label("Size", labelStyle, GUILayout.Width(90));
        var scale = GUILayout.HorizontalSlider(_look.Scale, 0.2f, 3f, GUILayout.Width(320));
        scale = Mathf.Round(scale * 20f) / 20f;
        GUILayout.Label($"{scale:0.00}x", labelStyle, GUILayout.Width(70));

        if (GUILayout.Button("1x", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(44), GUILayout.Height(28)))
        {
            scale = 1f;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        if (!Mathf.Approximately(scale, _look.Scale))
        {
            _look.Scale = scale;
            _dirty = true;
        }

        GUILayout.BeginHorizontal();
        GUILayout.Label("Color", labelStyle, GUILayout.Width(90));

        if (GUILayout.Button(_look.Tint == null ? "► None" : "None", _look.Tint == null ? _colorButtonOn : _colorButton, GUILayout.Height(28)))
        {
            _look.Tint = null;
            _dirty = true;
        }

        var old = GUI.backgroundColor;

        for (var i = 0; i < DmLooks.PanelColors.Length; i++)
        {
            if (i == 8)
            {
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
                GUILayout.Space(94);
            }

            var name = DmLooks.PanelColors[i];
            var c = DmLooks.Colors[name];
            var on = _look.Tint.HasValue && DmLooks.ColorName(_look.Tint.Value) == name;
            GUI.backgroundColor = c;

            var light = 0.299f * c.r + 0.587f * c.g + 0.114f * c.b > 0.55f;   // light buttons get black text
            var style = light ? (on ? _darkTextOn : _darkText) : (on ? _colorButtonOn : _colorButton);

            if (GUILayout.Button(on ? "► " + name : name, style, GUILayout.Height(28)))
            {
                _look.Tint = c;
                _dirty = true;
            }

            GUI.backgroundColor = old;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        GUILayout.Label("Strength", labelStyle, GUILayout.Width(90));
        var strength = GUILayout.HorizontalSlider(_look.Strength, 0.1f, 1f, GUILayout.Width(320));
        strength = Mathf.Round(strength * 20f) / 20f;
        GUILayout.Label($"{Mathf.RoundToInt(strength * 100f)}%", labelStyle, GUILayout.Width(70));
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        if (!Mathf.Approximately(strength, _look.Strength))
        {
            _look.Strength = strength;
            _dirty = _look.Tint != null || _dirty;
        }

        GUILayout.BeginHorizontal();
        GUILayout.Label("Effect", labelStyle, GUILayout.Width(90));
        EffectButton("Its own", !_look.NoEffect && _look.Effect.Length == 0, () => { _look.NoEffect = false; _look.Effect = string.Empty; });
        EffectButton("None", _look.NoEffect, () => { _look.NoEffect = true; _look.Effect = string.Empty; });

        foreach (var word in DmLooks.PanelEffects)
        {
            if (!DmLooks.EffectAvailable(word))
            {
                continue;   // v0.26.4: its creature is from a DLC this game doesn't have
            }

            var source = DmLooks.Effects[word];
            EffectButton(word, !_look.NoEffect && string.Equals(_look.Effect, source, StringComparison.OrdinalIgnoreCase),
                () => { _look.NoEffect = false; _look.Effect = source; });
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();

        if (!editing && GUILayout.Button("Back to its normal look", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(220), GUILayout.Height(30)))
        {
            _look = Clone(DmLooks.LookFor(monster.MonsterDefinition)) ?? new DmLooks.Look();
            _dirty = false;
            DmNetwork.Send(DmNetwork.DmCommand.LookLive, Target.ToString(CultureInfo.InvariantCulture), string.Empty);
        }

        GUILayout.Label("  Look tag: " + (DmLooks.ToTag(_look) is { Length: > 0 } t ? "[look: " + t + "]" : "(normal look)"), labelStyle);
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        // SAVE ---------------------------------------------------------------------------------------
        GUILayout.Space(12);
        GUILayout.Label(editing
            ? "STATS"
            : "SAVE AS A NEW MONSTER  - with these stats; it then replaces the monster you adjusted, in the same spot", labelStyle);

        GUILayout.BeginHorizontal();
        GUILayout.Label("Name", labelStyle, GUILayout.Width(90));
        _name = GUILayout.TextField(_name, 40, GUILayout.Width(260), GUILayout.Height(30));
        GUILayout.Space(14);
        Field("Hit points", ref _hp, 4, 90);
        Field("Armor class", ref _ac, 2, 100);
        Field("Challenge rating", ref _cr, 4, 140);
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        GUILayout.Label("Abilities", labelStyle, GUILayout.Width(90));

        for (var i = 0; i < 6; i++)
        {
            Field(AbilNames[i], ref Abil[i], 2, 40);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        foreach (var row in Attacks)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Attack", labelStyle, GUILayout.Width(90));
            GUILayout.Label(row.Title, labelStyle, GUILayout.Width(200));
            Field("to-hit", ref row.ToHit, 3, 50);

            if (row.HasDamage)
            {
                GUILayout.Label("damage", labelStyle, GUILayout.Width(66));
                row.Damage = GUILayout.TextField(row.Damage, 10, GUILayout.Width(90), GUILayout.Height(30));
                GUILayout.Label("  (e.g. 1d4+2)", labelStyle);
            }
            else
            {
                GUILayout.Label("(no damage dice)", labelStyle);
            }

            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        GUILayout.BeginHorizontal();
        GUILayout.Label("Grid size", labelStyle, GUILayout.Width(90));

        GUI.enabled = !editing;   // v0.25.0: a saved monster's grid size can't change (copies on maps would end up in walls)

        foreach (var g in Grids)
        {
            var on = string.Equals(_grid, g, StringComparison.OrdinalIgnoreCase);

            if (GUILayout.Button(on ? "► " + g : g, on ? _colorButtonOn : _colorButton, GUILayout.Height(28)))
            {
                _grid = g;
            }
        }

        GUI.enabled = true;
        GUILayout.Label(editing
            ? "  Grid size can't change on a saved monster - place it and save as a new one for that."
            : "  Tiny/Small/Medium = 1 square, Large 2x2, Huge 3x3, Gargantuan 4x4", labelStyle);
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.Space(6);
        GUILayout.BeginHorizontal();

        if (editing)
        {
            if (GUILayout.Button("Save changes", buttonStyle, GUILayout.Width(220), GUILayout.Height(34)))
            {
                _message = SaveChanges(editingDef);
            }

            if (GUILayout.Button("Cancel", buttonStyle, GUILayout.Width(120), GUILayout.Height(34)))
            {
                _editing = null;
                _message = string.Empty;
            }
        }
        else if (GUILayout.Button($"Save look as \"{(_name.Trim().Length > 0 ? _name.Trim() : "...")}\"", buttonStyle, GUILayout.Width(380), GUILayout.Height(34)))
        {
            _message = Save(character, monster);
        }

        GUILayout.Label("  " + _message, labelStyle);
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        DrawSavedList(labelStyle);
        GUILayout.EndScrollView();
    }

    private static void EffectButton(string text, bool on, Action pick)
    {
        if (GUILayout.Button(on ? "► " + text : text, on ? _colorButtonOn : _colorButton, GUILayout.Height(28)))
        {
            pick();
            _dirty = true;
        }
    }

    private static void Field(string label, ref string value, int max, float width)
    {
        GUILayout.Label(label, GUILayout.ExpandWidth(false));
        value = GUILayout.TextField(value ?? string.Empty, max, GUILayout.Width(width), GUILayout.Height(30));
        GUILayout.Space(10);
    }

    private static DmLooks.Look Clone(DmLooks.Look look) => look == null
        ? null
        : new DmLooks.Look
        {
            Scale = look.Scale, Effect = look.Effect, Tint = look.Tint, Strength = look.Strength, NoEffect = look.NoEffect,
            Glow = look.Glow, ShaderFrom = look.ShaderFrom, Raw = look.Raw, Grid = look.Grid
        };

    private static void LoadFrom(RulesetCharacterMonster monster)
    {
        _loadedFor = Target;
        _dirty = false;
        _message = string.Empty;
        LoadFromDefinition(monster.MonsterDefinition, DmLooks.EffectiveLook(monster));
    }

    private static void LoadFromDefinition(MonsterDefinition def, DmLooks.Look look)
    {
        _look = Clone(look) ?? new DmLooks.Look();
        var title = Gui.Localize(def.GuiPresentation.Title);
        _name = title;
        _hp = def.StandardHitPoints.ToString(CultureInfo.InvariantCulture);
        _ac = def.ArmorClass.ToString(CultureInfo.InvariantCulture);
        _cr = CrText(def.ChallengeRating);

        for (var i = 0; i < 6; i++)
        {
            Abil[i] = i < def.AbilityScores.Length ? def.AbilityScores[i].ToString(CultureInfo.InvariantCulture) : "10";
        }

        Attacks.Clear();

        foreach (var iteration in def.AttackIterations.Take(4))
        {
            var attack = iteration.MonsterAttackDefinition;
            var row = new AttackRow
            {
                Title = (iteration.Number > 1 ? iteration.Number + "x " : string.Empty) + Gui.Localize(attack.GuiPresentation.Title),
                ToHit = attack.ToHitBonus.ToString("+0;-0;+0", CultureInfo.InvariantCulture)
            };
            var damage = attack.EffectDescription?.EffectForms?.FirstOrDefault(f => f.FormType == EffectForm.EffectFormType.Damage)?.DamageForm;

            if (damage != null)
            {
                row.HasDamage = true;
                row.Damage = DiceText(damage.DiceNumber, damage.DieType, damage.BonusDamage);
            }

            Attacks.Add(row);
        }

        _baseGrid = def.SizeDefinition != null ? def.SizeDefinition.Name : "Medium";
        _grid = Grids.FirstOrDefault(g => string.Equals(g, _baseGrid, StringComparison.OrdinalIgnoreCase)) ?? _baseGrid;
    }

    private static string DamageText(MonsterAttackDefinition attack)
    {
        var d = attack?.EffectDescription?.EffectForms?.FirstOrDefault(f => f.FormType == EffectForm.EffectFormType.Damage)?.DamageForm;
        return d == null ? "none" : DiceText(d.DiceNumber, d.DieType, d.BonusDamage);
    }

    private static string CrText(float cr) =>
        Mathf.Approximately(cr, 0.125f) ? "1/8" : Mathf.Approximately(cr, 0.25f) ? "1/4" : Mathf.Approximately(cr, 0.5f) ? "1/2"
        : cr.ToString("0.###", CultureInfo.InvariantCulture);

    private static bool TryCr(string text, out float cr)
    {
        text = (text ?? string.Empty).Trim();
        var slash = text.IndexOf('/');

        if (slash > 0 && int.TryParse(text.Substring(0, slash), out var a) && int.TryParse(text.Substring(slash + 1), out var b) && b > 0)
        {
            cr = (float)a / b;
            return true;
        }

        return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out cr) && cr >= 0f && cr <= 30f;
    }

    private static string DiceText(int count, RuleDefinitions.DieType die, int bonus) =>
        $"{count}{die.ToString().ToLowerInvariant()}" + (bonus > 0 ? "+" + bonus : bonus < 0 ? bonus.ToString(CultureInfo.InvariantCulture) : string.Empty);

    private static readonly Regex DiceRegex = new(@"^\s*(\d{1,2})\s*d\s*(\d{1,3})\s*(?:([+-])\s*(\d{1,3}))?\s*$", RegexOptions.IgnoreCase);

    private static bool TryDice(string text, out int count, out RuleDefinitions.DieType die, out int bonus)
    {
        count = 0;
        bonus = 0;
        die = RuleDefinitions.DieType.D1;
        var m = DiceRegex.Match(text ?? string.Empty);

        if (!m.Success || !Enum.TryParse("D" + m.Groups[2].Value, out die))
        {
            return false;
        }

        count = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        bonus = m.Groups[3].Success ? int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) * (m.Groups[3].Value == "-" ? -1 : 1) : 0;
        return count > 0;
    }

    private static int? Int(string text, int min, int max)
    {
        var t = (text ?? string.Empty).Trim().TrimStart('+');
        return int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v >= min && v <= max ? v : null;
    }

    internal static string InternalNameFor(string title)
    {
        var safe = new StringBuilder();

        foreach (var ch in title)
        {
            if (char.IsLetterOrDigit(ch))
            {
                safe.Append(ch);
            }
        }

        return "DmLook_" + (safe.Length > 0 ? safe.ToString() : "Monster");
    }

    // DM's PC: check everything, build the new monster exactly like the Dungeon Maker's data, send it.
    private static string Save(GameLocationCharacter character, RulesetCharacterMonster monster)
    {
        var campaign = ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaign;

        if (campaign == null)
        {
            return "Saving works only in a Dungeon Maker campaign.";
        }

        var title = _name.Trim();

        if (title.Length == 0)
        {
            return "Type a name first.";
        }

        var internalName = InternalNameFor(title);

        if (campaign.UserMonsters.Any(u => u.InternalName == internalName) || DatabaseRepository.GetDatabase<MonsterDefinition>().HasElement(internalName))
        {
            return $"A saved monster named \"{title}\" already exists - pick another name.";
        }

        var def = monster.MonsterDefinition;
        var own = campaign.UserMonsters.FirstOrDefault(u => u.InternalName == def.Name);
        UserMonster made;

        if (own != null)
        {
            made = own.Clone();
        }
        else if (def.IsUserContent)
        {
            return "This one is a Dungeon Maker character, not a monster - saving from it isn't supported.";
        }
        else
        {
            made = UserMonster.CreateUserMonster(def.Name);
        }

        made.InternalName = internalName;
        var look = Clone(_look);
        // v0.25.0: compare with the base game monster's own size (saving from a saved Small kobold kept
        // "Small" only if it differed from the kobold, so the new one went back to Medium).
        var naturalGrid = made.ReferenceMonsterDefinition?.SizeDefinition?.Name ?? _baseGrid;
        look.Grid = string.Equals(_grid, naturalGrid, StringComparison.OrdinalIgnoreCase) ? string.Empty : _grid;
        var error = ApplyFields(made, title, look);

        if (error != null)
        {
            return error;
        }

        var json = JsonUtility.ToJson(made);
        var inBattle = ServiceRepository.GetService<IGameLocationBattleService>()?.IsBattleInProgress ?? false;
        DmSpawnCounter++;

        DmNetwork.Send(DmNetwork.DmCommand.LookSave, json, internalName, character.Guid.ToString(CultureInfo.InvariantCulture),
            970000L + DmSpawnCounter, !inBattle);

        return inBattle
            ? $"Saving \"{title}\"... (in combat: not swapped - place it from Spawn mobs)"
            : $"Saving \"{title}\" and swapping it in...";
    }

    // Checks the typed stats and writes them, the name and the look (with grid) into a custom monster.
    // Returns an error to show, or null.
    private static string ApplyFields(UserMonster made, string title, DmLooks.Look look)
    {
        var hp = Int(_hp, 1, 999);
        var ac = Int(_ac, 1, 40);

        if (hp == null || ac == null || !TryCr(_cr, out var cr))
        {
            return "Check hit points (1-999), armor class (1-40) and challenge rating (e.g. 1/8, 2).";
        }

        var abilities = new int[6];

        for (var i = 0; i < 6; i++)
        {
            var v = Int(Abil[i], 1, 30);

            if (v == null)
            {
                return $"{AbilNames[i]} must be 1-30.";
            }

            abilities[i] = v.Value;
        }

        made.DungeonMakerVersion = 7;
        Override(made, "Title");
        made.Title = title;

        var tag = DmLooks.ToTag(look);
        var description = Regex.Replace(made.Description ?? string.Empty, @"\[\s*look\s*:[^\]]*\]", string.Empty).Trim();
        Override(made, "Description");
        made.Description = (description + (tag.Length > 0 ? " [look: " + tag + "]" : string.Empty)).Trim();

        Override(made, "AbilityScores");
        made.AbilityScores = abilities;
        Override(made, "HitPoints");
        made.HitPoints = hp.Value;
        Override(made, "ArmorClass");
        made.ArmorClass = ac.Value;
        Override(made, "ChallengeRating");
        made.ChallengeRating = cr;

        var userAttacks = new[] { made.Attack1, made.Attack2, made.Attack3, made.Attack4 };

        for (var i = 0; i < Attacks.Count && i < 4; i++)
        {
            var attack = userAttacks[i];
            var row = Attacks[i];

            if (attack == null)
            {
                continue;
            }

            var toHit = Int(row.ToHit, -10, 30);

            if (toHit == null)
            {
                return $"Attack {i + 1}: to-hit must be a number like +4.";
            }

            attack.ToHitBonus = toHit.Value;

            // v0.25.1: Unfinished Business builds a custom monster's attack from the base game's attack
            // unless "AttackN" is marked as changed (its CreateMonsterDefinition patch, there to keep
            // effects like knocking prone), so typed to-hit/damage never reached the game. Mark the
            // attack as changed only when it differs from the base monster's attack.
            var baseAttack = made.ReferenceMonsterDefinition != null && i < made.ReferenceMonsterDefinition.AttackIterations.Count
                ? made.ReferenceMonsterDefinition.AttackIterations[i].MonsterAttackDefinition
                : null;
            var changed = baseAttack == null || baseAttack.ToHitBonus != toHit.Value;

            if (row.HasDamage)
            {
                if (!TryDice(row.Damage, out var count, out var die, out var bonus))
                {
                    return $"Attack {i + 1}: damage must look like 1d4+2.";
                }

                var form = attack.EffectDescription?.EffectForms?.FirstOrDefault(f => f.FormType == UserContentDefinitions.EffectFormType.Damage);

                if (form != null)
                {
                    form.DiceNumber = count;
                    form.DieType = die;
                    form.BonusDamage = bonus;
                }

                var baseDamage = baseAttack?.EffectDescription?.EffectForms?.FirstOrDefault(f => f.FormType == EffectForm.EffectFormType.Damage)?.DamageForm;
                changed |= baseDamage == null || baseDamage.DiceNumber != count || baseDamage.DieType != die || baseDamage.BonusDamage != bonus;
            }

            if (changed)
            {
                Override(made, "Attack" + (i + 1));
            }
        }

        return null;
    }

    private static long DmSpawnCounter;

    // v0.25.1: bumped on every Save changes so the Spawn mobs list rebuilds (same names and count,
    // so it kept showing the old hit points).
    internal static int EditVersion;

    // v0.25.0 Edit Spawn: same name, fixed stats/look; copies on this map are replaced on every PC.
    private static string SaveChanges(MonsterDefinition def)
    {
        var campaign = ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaign;
        var own = campaign?.UserMonsters.FirstOrDefault(u => u.InternalName == def.Name);

        if (own == null)
        {
            return "That saved monster isn't in this campaign.";
        }

        var title = _name.Trim();

        if (title.Length == 0)
        {
            return "Type a name first.";
        }

        var made = own.Clone();
        made.InternalName = def.Name;
        var look = Clone(_look);
        look.Grid = DmLooks.LookFor(def)?.Grid ?? string.Empty;   // grid size stays as it was
        var error = ApplyFields(made, title, look);

        if (error != null)
        {
            return error;
        }

        var inBattle = ServiceRepository.GetService<IGameLocationBattleService>()?.IsBattleInProgress ?? false;
        DmSpawnCounter++;
        DmNetwork.Send(DmNetwork.DmCommand.LookEdit, JsonUtility.ToJson(made), def.Name, 980000L + DmSpawnCounter * 100L, !inBattle);
        _editing = null;

        return inBattle
            ? $"Saved changes to \"{title}\". In combat: copies on the map keep the old version; new ones get the fix."
            : $"Saved changes to \"{title}\" - copies on this map are being replaced.";
    }

    // Every PC, same tick: replace the saved monster with the fixed one, then the copies on this map.
    internal static IEnumerator EditAsync(string sender, string json, string internalName, long encounterBase, bool swap)
    {
        try
        {
            var session = ServiceRepository.GetService<ISessionService>()?.Session;
            var campaign = session?.UserCampaign;
            var index = campaign?.UserMonsters.FindIndex(u => u.InternalName == internalName) ?? -1;

            if (index < 0)
            {
                Main.Log($"Edit Spawn: {internalName} from {sender} - not in this campaign, skipped.");
                yield break;
            }

            var made = JsonUtility.FromJson<UserMonster>(json);

            if (made == null)
            {
                Main.Log($"Edit Spawn: {internalName}: couldn't read the changes.");
                yield break;
            }

            made.InternalName = internalName;
            var removed = new List<string>();
            made.PostLoadJson(out _, out _, removed);

            if (made.ReferenceMonsterDefinition == null)
            {
                Main.Log($"Edit Spawn: {internalName}: its base monster '{made.ReferenceDefinition}' isn't in the game - not changed.");
                yield break;
            }

            campaign.UnloadUserMonster(campaign.UserMonsters[index]);
            campaign.UserMonsters[index] = made;
            campaign.LoadUserMonster(made, index);
            ForgetSavedCampaignCopy(session);
            EditVersion++;
            var built = DatabaseRepository.GetDatabase<MonsterDefinition>().GetElement(internalName, allowFail: true);
            Main.Log($"Edit Spawn: {internalName} '{made.Title}' changed by {sender}: in the game now hit points {built?.StandardHitPoints}, armor class {built?.ArmorClass}, "
                + $"attacks {(built == null ? "?" : string.Join("; ", built.AttackIterations.Select(a => $"{a.MonsterAttackDefinition?.Name} to-hit {a.MonsterAttackDefinition?.ToHitBonus} damage {DamageText(a.MonsterAttackDefinition)}")))}"
                + $" (changed attacks: {string.Join(",", made.OverridenAttributes.Where(o => o.StartsWith("Attack", StringComparison.Ordinal)))}).");

            if (DmNetwork.IsHost)
            {
                DmLooksStore.Save(campaign, internalName, json);
            }

            if (!swap)
            {
                if (DmNetwork.IsHost)
                {
                    DmOverlay.Show($"\"{made.Title}\" saved. Copies on the map keep the old version (combat).");
                }

                yield break;
            }

            var copies = ServiceRepository.GetService<IGameLocationCharacterService>()?.AllValidEntities
                .OfType<GameLocationCharacter>()
                .Where(c => c.RulesetCharacter is RulesetCharacterMonster m && m.MonsterDefinition != null && m.MonsterDefinition.Name == internalName)
                .ToList() ?? new List<GameLocationCharacter>();
            var characters = ServiceRepository.GetService<IGameLocationCharacterService>();
            var k = 0;

            foreach (var old in copies)
            {
                var position = old.LocationPosition;
                var hidden = old.Stealthy;
                var wary = DmControl.IsWary(old);
                DmLooksLive.Forget(old.Guid);
                characters.KillCharacter(old, dropLoot: false, removeBody: true, forceRemove: true, considerDead: false);
                LastPlaced = 0;
                DmSpawn.SpawnHere(sender, internalName, position, encounterBase + k++, hidden);

                if (wary && LastPlaced != 0)
                {
                    DmControl.MakeWary(sender, LastPlaced);
                }
            }

            Main.Log($"Edit Spawn: replaced {copies.Count} cop{(copies.Count == 1 ? "y" : "ies")} of {internalName} on this map.");

            if (DmNetwork.IsHost)
            {
                DmOverlay.Show($"\"{made.Title}\" saved - {copies.Count} on this map replaced with the fixed one.");
            }
        }
        catch (Exception ex)
        {
            Main.Log("Edit Spawn: saving changes failed: " + ex);
            DmOverlay.Show("Edit Spawn: saving changes failed - see the mod log.");
        }

        yield break;
    }

    private static void Override(UserContent content, string attribute)
    {
        if (!content.OverridenAttributes.Contains(attribute))
        {
            content.OverridenAttributes.Add(attribute);
        }
    }

    // --- every PC, same tick: make the monster, then swap ----------------------------------------------

    internal static IEnumerator SaveAsync(string sender, string json, string internalName, string targetText, long encounterId, bool swap)
    {
        try
        {
            var session = ServiceRepository.GetService<ISessionService>()?.Session;
            var campaign = session?.UserCampaign;

            if (campaign == null)
            {
                Main.Log($"Looks: save of {internalName} from {sender} skipped - no Dungeon Maker campaign running.");
                yield break;
            }

            if (!Define(campaign, internalName, json, "saved by " + sender))
            {
                DmOverlay.Show($"Edit Spawn: saving {internalName} failed - see the mod log.");
                yield break;
            }

            ForgetSavedCampaignCopy(session);

            if (DmNetwork.IsHost)
            {
                DmLooksStore.Save(campaign, internalName, json);
            }

            var title = DatabaseRepository.GetDatabase<MonsterDefinition>().GetElement(internalName, allowFail: true)?.GuiPresentation?.Title;
            title = title != null ? Gui.Localize(title) : internalName;

            if (!swap || !ulong.TryParse(targetText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                DmOverlay.Show($"Edit Spawn: \"{title}\" saved - it's in Spawn mobs.");
                yield break;
            }

            var old = FindCharacter(id);

            if (old == null)
            {
                DmOverlay.Show($"Edit Spawn: \"{title}\" saved - the monster to swap is gone; place it from Spawn mobs.");
                yield break;
            }

            var position = old.LocationPosition;
            var hidden = old.Stealthy;
            var characters = ServiceRepository.GetService<IGameLocationCharacterService>();
            DmLooksLive.Forget(id);
            characters.KillCharacter(old, dropLoot: false, removeBody: true, forceRemove: true, considerDead: false);
            Main.Log($"Looks: swapped out {old.Name} (id {id}) at {position} for {internalName}.");
            DmSpawn.SpawnHere(sender, internalName, position, encounterId, hidden);

            if (DmNetwork.IsHost && LastPlaced != 0)
            {
                Target = LastPlaced;
                _loadedFor = 0;
            }
        }
        catch (Exception ex)
        {
            Main.Log("Looks: save failed: " + ex);
            DmOverlay.Show("Edit Spawn: saving failed - see the mod log.");
        }

        yield break;
    }

    // Adds a saved monster to the running campaign and builds it into the game's monster list (the same
    // calls the game makes when it loads a campaign's Dungeon Maker monsters).
    internal static bool Define(UserCampaign campaign, string internalName, string json, string why, bool build = true)
    {
        if (campaign.UserMonsters.Any(u => u.InternalName == internalName))
        {
            return true;
        }

        var made = JsonUtility.FromJson<UserMonster>(json);

        if (made == null)
        {
            Main.Log($"Looks: {internalName} ({why}): couldn't read it.");
            return false;
        }

        made.InternalName = internalName;
        var removed = new List<string>();
        made.PostLoadJson(out _, out _, removed);

        if (removed.Contains(internalName) || made.ReferenceMonsterDefinition == null)
        {
            Main.Log($"Looks: {internalName} ({why}): its base monster '{made.ReferenceDefinition}' isn't in the game - not added.");
            return false;
        }

        campaign.UserMonsters.Add(made);

        if (build)
        {
            campaign.LoadUserMonster(made, campaign.UserMonsters.Count - 1);
        }

        Main.Log($"Looks: added {internalName} '{made.Title}' (base {made.ReferenceDefinition}) to campaign '{campaign.Title}' ({why}).");
        return true;
    }

    // The game keeps the save's packed copy of the campaign after the first save; drop it so the next
    // save packs the campaign again, with the new monster in it.
    private static void ForgetSavedCampaignCopy(Session session)
    {
        AccessTools.Field(typeof(Session), "userCampaignCompressedJsonCache")?.SetValue(session, null);
    }
}

// The DM's file of saved monsters, one per campaign: Mods\SolastaDMMod\Looks\<campaign title>.txt
// Each line: internal name <tab> base64 of the monster's data (the Dungeon Maker's own format).
internal static class DmLooksStore
{
    private static string Folder => Path.Combine(Main.ModEntry.Path, "Looks");

    private static string FileFor(UserCampaign campaign)
    {
        var name = new StringBuilder();

        foreach (var ch in campaign.Title ?? "Campaign")
        {
            name.Append(Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch);
        }

        return Path.Combine(Folder, name + ".txt");
    }

    internal static List<(string Internal, string Json)> Load(UserCampaign campaign)
    {
        var list = new List<(string, string)>();

        try
        {
            var file = FileFor(campaign);

            if (!File.Exists(file))
            {
                return list;
            }

            foreach (var line in File.ReadAllLines(file))
            {
                var tab = line.IndexOf('\t');

                if (tab > 0)
                {
                    list.Add((line.Substring(0, tab), Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring(tab + 1).Trim()))));
                }
            }
        }
        catch (Exception ex)
        {
            Main.Log("Looks: couldn't read the saved monsters file: " + ex.Message);
        }

        return list;
    }

    internal static void Save(UserCampaign campaign, string internalName, string json)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var lines = Load(campaign).Where(x => x.Internal != internalName)
                .Select(x => x.Internal + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(x.Json))).ToList();
            lines.Add(internalName + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)));
            File.WriteAllLines(FileFor(campaign), lines, new UTF8Encoding(false));
            _names = null;
        }
        catch (Exception ex)
        {
            Main.Log("Looks: couldn't write the saved monsters file: " + ex.Message);
        }
    }

    private static List<string> _names;
    private static float _namesAt;

    // Titles of this campaign's saved monsters (for the panel; refreshed every few seconds).
    internal static List<string> Names()
    {
        if (_names != null && Time.unscaledTime - _namesAt < 3f)
        {
            return _names;
        }

        _namesAt = Time.unscaledTime;
        var campaign = ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaign;
        _names = campaign == null
            ? new List<string>()
            : campaign.UserMonsters.Where(u => u.InternalName.StartsWith("DmLook_", StringComparison.Ordinal)).Select(u => u.Title).ToList();
        return _names;
    }
}

// When a campaign's content is built on this PC: put back any saved monsters from this PC's file that the
// campaign doesn't have (e.g. after "From Disk" took the Dungeon Maker file, which never has them).
// On players' PCs there's no file - their saves carry the monsters.
[HarmonyPatch(typeof(Session), nameof(Session.LoadUserContent))]
internal static class DmLooksInjectPatch
{
    private static void Prefix(Session __instance)
    {
        try
        {
            var campaign = __instance.UserCampaign;

            if (campaign == null)
            {
                return;
            }

            var added = 0;

            foreach (var (internalName, json) in DmLooksStore.Load(campaign))
            {
                if (campaign.UserMonsters.All(u => u.InternalName != internalName)
                    && DmLooksPanel.Define(campaign, internalName, json, "from this PC's Looks file", build: false))
                {
                    added++;
                }
            }

            if (added > 0)
            {
                AccessTools.Field(typeof(Session), "userCampaignCompressedJsonCache")?.SetValue(__instance, null);
                Main.Log($"Looks: put {added} saved monster(s) back into campaign '{campaign.Title}' before it loaded.");
            }
        }
        catch (Exception ex)
        {
            Main.Log("Looks: putting saved monsters back failed: " + ex.Message);
        }
    }
}

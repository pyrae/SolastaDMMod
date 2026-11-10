using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using TA;
using UnityEngine;

namespace SolastaDMMod;

// DM traps (Pyrae, 2026-11-09): the Dungeon Maker's own trap effects (Fire Burst, Lightning Discharge,
// Ground Spikes, Collapsing Roof, Poison Cloud, Death Glyph, Disturbing Runes), set off by the DM at
// a spot on the map - for effect and narration (a trapped chest, a rune on the floor).
//
// A game trap is two things: the trap object on the map (trigger, moving parts) and a trap effect
// (save, damage, a condition, and an animation made to play on its own at the trap's spot). We use
// the effects - the ones the game lists for Dungeon Maker builders; the campaign's set pieces
// (boulder falls, lava...) have no animation of their own and stay out (Pyrae). None of them makes a
// cloud object, so none needs a caster.
//
// "Traps" tab of the DM menu (its own tab since v0.20.2; was part of Cast spell): pick a trap, the
// save DC (the trap's own, or the DM's), the damage dice (fewer or more than the trap's own, never
// below 1 die) and whether the combat log says "<trap> goes off" (off each time a trap is picked);
// click the spot where it goes off, then the creatures it hits; right-click sets it off (with
// nobody picked it is just the animation). A synced DM command (CastTrap): every PC plays the
// trap's animation at the spot and runs the effect on the picked creatures through the game's own
// trap code, on the same tick.
// Pyrae, 2026-11-09 (v0.20.2): dice may go down to 1 die, up to +20 as before; the combat-log line
// is chosen in this tab each time, not in Settings.
internal static class DmTraps
{
    private sealed class Entry
    {
        internal EnvironmentEffectDefinition Trap;
        internal string Title, Damage, Save, Extra, Tip;
        internal int OwnDc;
        internal int BaseDice;          // dice of the trap's first damage (0 = no damage)
    }

    private static List<Entry> _all;
    private static Entry _selected;
    private static Vector2 _scroll;
    private static int _extraDice;                   // added to (or, below 0, taken off) the first damage's dice
    private static bool _showInLog;                  // combat-log line "<trap> goes off" - off each time a trap is picked
    private static GUIStyle _rowStyle, _rowSelectedStyle;

    // --- Panel (the Traps tab) ----------------------------------------------------------------------

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        BuildListIfNeeded();

        GUILayout.Label($"{_all.Count} trap(s) from the Dungeon Maker   (Name / Damage / Save / Also)", labelStyle);
        _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));
        _rowStyle ??= new GUIStyle(GUI.skin.button) { alignment = TextAnchor.MiddleLeft, fontSize = 15 };
        _rowSelectedStyle ??= new GUIStyle(_rowStyle) { fontStyle = FontStyle.Bold };

        foreach (var entry in _all)
        {
            var row = $"{entry.Title}   |  {entry.Damage}  |  save: {entry.Save}  |  {entry.Extra}";

            if (GUILayout.Button((entry == _selected ? "► " : "   ") + row, entry == _selected ? _rowSelectedStyle : _rowStyle, GUILayout.Height(26)))
            {
                _selected = entry;
                _showInLog = false;
            }

            DmTooltip.ForLastRow(entry.Tip);
        }

        GUILayout.EndScrollView();
        DmTooltip.EndList();
        GUILayout.Space(4);

        if (_selected == null)
        {
            GUILayout.Label("Pick a trap from the list.", labelStyle);
            return;
        }

        // Damage dice, more or fewer than the trap's own (on its first damage), never below 1 die.
        var minExtra = _selected.BaseDice > 0 ? 1 - _selected.BaseDice : 0;
        GUILayout.BeginHorizontal();
        GUILayout.Label("Damage dice", labelStyle, GUILayout.Width(200));

        if (GUILayout.Button("–", buttonStyle, GUILayout.Width(40), GUILayout.Height(30)))
        {
            _extraDice--;
        }

        _extraDice = Mathf.Clamp(_extraDice, minExtra, 20);
        GUILayout.Label((_extraDice >= 0 ? "+" : string.Empty) + _extraDice.ToString(CultureInfo.InvariantCulture), labelStyle, GUILayout.Width(40));

        if (GUILayout.Button("+", buttonStyle, GUILayout.Width(40), GUILayout.Height(30)))
        {
            _extraDice++;
        }

        _extraDice = Mathf.Clamp(_extraDice, minExtra, 20);
        GUILayout.Space(20);
        GUILayout.Label($"Damage: {DamageText(_selected.Trap, _extraDice)}", labelStyle);
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        DmSpellTool.DrawDcRow(labelStyle, buttonStyle, $"Save DC ({_selected.Save})", _selected.OwnDc);

        // Combat log: everyone's log gets "<trap> goes off" (Pyrae, 2026-11-09).
        GUILayout.BeginHorizontal();
        _showInLog = GUILayout.Toggle(_showInLog, $"  Show in combat log  (\"{_selected.Title} goes off\")", buttonStyle, GUILayout.Height(30));
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
        GUILayout.Space(4);

        GUILayout.BeginHorizontal();

        if (GUILayout.Button("Choose the spot on the map (then click who it hits; right-click sets it off)", buttonStyle, GUILayout.Height(36)))
        {
            DmSpellTool.StartTrapTargeting(_selected.Title);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
    }

    private static void BuildListIfNeeded()
    {
        if (_all != null)
        {
            return;
        }

        _all = new List<Entry>();

        // The effects the game offers Dungeon Maker builders. Same-named copies: one entry
        // (the "_DM" version when there is one).
        var traps = DatabaseRepository.GetDatabase<EnvironmentEffectDefinition>()
            .Where(t => t != null && t.InDungeonEditor && t.EffectDescription != null
                        && !t.Name.StartsWith(DmSpellTool.WrapperPrefix, StringComparison.Ordinal))
            .GroupBy(TitleOf)
            .Select(g => g.OrderBy(t => t.Name.EndsWith("_DM", StringComparison.Ordinal) ? 0 : 1).ThenBy(t => t.Name).First());

        foreach (var trap in traps.OrderBy(TitleOf, StringComparer.OrdinalIgnoreCase))
        {
            var d = trap.EffectDescription;
            var forms = d.EffectForms ?? new List<EffectForm>();
            var conditions = string.Join(", ", forms
                .Where(f => f.FormType == EffectForm.EffectFormType.Condition && f.ConditionForm?.ConditionDefinition != null)
                .Select(f => Localized(f.ConditionForm.ConditionDefinition.GuiPresentation?.Title, f.ConditionForm.ConditionDefinition.Name)));

            var entry = new Entry
            {
                Trap = trap,
                Title = TitleOf(trap),
                Damage = DamageText(trap, 0),
                Save = d.HasSavingThrow ? d.SavingThrowAbility ?? "?" : "none",
                Extra = conditions.Length > 0 ? conditions : "-",
                OwnDc = d.HasSavingThrow ? d.FixedSavingThrowDifficultyClass : 0,
                BaseDice = forms.FirstOrDefault(f => f.FormType == EffectForm.EffectFormType.Damage && f.DamageForm != null)?.DamageForm.DiceNumber ?? 0
            };

            var lines = new List<string>
            {
                $"<b>{entry.Title}</b>   ({trap.Name})",
                $"Damage: {entry.Damage}" + (conditions.Length > 0 ? $"   Also: {conditions}" : string.Empty),
                d.HasSavingThrow ? $"Save: {entry.Save}, DC {entry.OwnDc} in the Dungeon Maker" : "No save"
            };

            var description = DmTooltip.Description(trap.GuiPresentation);

            if (description.Length > 0)
            {
                lines.Add(string.Empty);
                lines.Add(description);
            }

            entry.Tip = string.Join("\n", lines);
            _all.Add(entry);
        }
    }

    private static string TitleOf(EnvironmentEffectDefinition trap) => Localized(trap.GuiPresentation?.Title, trap.Name);

    private static string Localized(string key, string fallback)
    {
        try
        {
            var text = string.IsNullOrEmpty(key) ? null : Gui.Localize(key);
            return string.IsNullOrWhiteSpace(text) || text.Contains("/&") ? fallback : text.Trim();
        }
        catch
        {
            return fallback;
        }
    }

    // "3d6 fire" (extra dice - or fewer, below 0 - go on the first damage, as in the game).
    private static string DamageText(EnvironmentEffectDefinition trap, int extraDice)
    {
        var parts = new List<string>();
        var first = true;

        foreach (var form in trap.EffectDescription.EffectForms ?? new List<EffectForm>())
        {
            if (form.FormType != EffectForm.EffectFormType.Damage || form.DamageForm == null)
            {
                continue;
            }

            var dice = form.DamageForm.DiceNumber + (first ? extraDice : 0);
            first = false;
            parts.Add($"{dice}{form.DamageForm.DieType.ToString().ToLowerInvariant()} " +
                      $"{(form.DamageForm.DamageType ?? string.Empty).Replace("Damage", string.Empty).ToLowerInvariant()}");
        }

        return parts.Count > 0 ? string.Join(" + ", parts) : "none";
    }

    // --- DM's PC: set it off ------------------------------------------------------------------------

    internal static void Send(List<GameLocationCharacter> targets, int3 cell)
    {
        if (_selected == null)
        {
            return;
        }

        DmNetwork.Send(DmNetwork.DmCommand.CastTrap,
            _selected.Trap.Name,
            _selected.OwnDc > 0 && DmSpellTool.UseOwnDc ? -1 : DmSpellTool.CurrentDc(),
            _extraDice,
            targets.Select(c => c.RulesetCharacter.Guid.ToString(CultureInfo.InvariantCulture)).ToArray(),
            new[] { cell.x, cell.y, cell.z },
            _showInLog);
    }

    // --- Every PC: runs at the scheduled tick -----------------------------------------------------

    internal static IEnumerator FireAsync(string sender, string trapName, int dc, int extraDice, string[] targetIds, int[] spot, bool showInLog)
    {
        try
        {
            Fire(sender, trapName, dc, extraDice, targetIds, spot, showInLog);
        }
        catch (Exception ex)
        {
            Main.Log($"DM trap '{trapName}' failed: {ex}");

            if (DmNetwork.IsHost)
            {
                DmOverlay.Show("DM trap failed - see the log.");
            }
        }

        yield break;
    }

    private static void Fire(string sender, string trapName, int dc, int extraDice, string[] targetIds, int[] spot, bool showInLog)
    {
        var trap = DatabaseRepository.GetDatabase<EnvironmentEffectDefinition>().GetElement(trapName, true);

        if (trap?.EffectDescription == null || spot is not { Length: 3 })
        {
            Main.Log($"DM trap: unknown trap '{trapName}'");
            return;
        }

        var ids = new HashSet<ulong>(targetIds.Select(id => ulong.Parse(id, CultureInfo.InvariantCulture)));
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();
        var targets = service.PartyCharacters.Concat(service.GuestCharacters).Concat(service.AllValidEntities)
            .Where(c => c?.RulesetCharacter != null && ids.Contains(c.RulesetCharacter.Guid))
            .Distinct()
            .OrderBy(c => c.RulesetCharacter.Guid)   // same order on every PC
            .ToList();

        var cell = new int3(spot[0], spot[1], spot[2]);
        var title = TitleOf(trap);

        PlayVisual(trap, cell);

        // Every PC writes it to its own combat log, so every player sees it (before the damage lines).
        if (showInLog)
        {
            DmSpellTool.ConsoleLine($"{title} goes off.");
        }

        if (targets.Count > 0)
        {
            if (ServiceRepository.GetService<IGameLocationEnvironmentService>() is not GameLocationEnvironmentManager environment)
            {
                Main.Log("DM trap: environment service missing");
                return;
            }

            // The game's own trap code: saves, damage, conditions, and the hit animation on each victim.
            // No caster and no stand-in "caster": exactly how a Dungeon Maker trap runs.
            var effect = ServiceRepository.GetService<IRulesetImplementationService>().InstantiateEffectEnvironment(
                null, trap, dc, extraDice, false, default, cell, "DMTrap", false);

            var affected = Traverse.Create(environment).Field("affectedCharacters").GetValue<List<GameLocationCharacter>>();
            affected.Clear();
            affected.AddRange(targets);

            AccessTools.Method(typeof(GameLocationEnvironmentManager), "TriggerEnvironmentEffect", new[] { typeof(RulesetEffectEnvironment) })
                .Invoke(environment, new object[] { effect });
        }

        var report = $"DM trap {title} (DC {(dc > 0 ? dc.ToString(CultureInfo.InvariantCulture) : "trap's own")}, {(extraDice >= 0 ? "+" : string.Empty)}{extraDice} dice) at " +
                     $"{cell.x},{cell.y},{cell.z} by {sender}: " +
                     (targets.Count > 0 ? string.Join(", ", targets.Select(t => t.Name)) : "nobody (effect only)");
        Main.Log(report);

        // Names the DM: the DM's screen only.
        if (DmNetwork.IsHost)
        {
            DmOverlay.Show(report);
        }
    }

    // The trap's own animation at its spot - what the game plays when a trap goes off
    // (WorldLocationSpecialEffectsManager.EnvironmentEffectTriggered).
    private static void PlayVisual(EnvironmentEffectDefinition trap, int3 cell)
    {
        try
        {
            var particle = trap.EffectDescription.EffectParticleParameters?.EffectParticle;

            if (particle == null)
            {
                Main.Log($"DM trap {trap.Name}: no animation of its own");
                return;
            }

            var positioning = ServiceRepository.GetService<IGameLocationPositioningService>();
            var origin = positioning.GetWorldPositionFromGridPosition(cell);
            var parameters = new ParticleSentParameters
            {
                Gadget = null,
                ImpactPoint = origin,
                ImpactPlanePoint = positioning.GetImpactPlanePosition(origin)
            };

            WorldLocationPoolManager.GetElement(particle, activeState: true).GetComponent<ParticleSetup>().Setup(parameters);
        }
        catch (Exception ex)
        {
            Main.Log("DM trap animation failed (effect still applied): " + ex.Message);
        }
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TA;
using UnityEngine;

namespace SolastaDMMod;

// "Cast as" a creature (Pyrae, 2026-11-09): the DM picks a creature on the map and it casts the
// chosen spell for real - through the game's own casting (CharacterActionCastSpell), exactly as if
// that creature had cast it. That gives everything a caster-less DM spell can't have: the cast
// animation, the spell's full visuals (Burning Hands' cone comes out of the caster's hands), cloud
// objects (Stinking Cloud, Darkness, Fog Cloud - the game makes them for the caster), concentration
// (the cloud ends if the caster loses concentration or dies), counterspell, spell identification.
//
// How: a synced DM command (CastAs). On every PC, on the same tick, we build the same cast the
// game's own spell cursor would (the spell effect for that caster, the targets or the aimed square)
// and hand it to the game's action service - the step the game itself runs on every PC for a
// player's cast. The cast costs the creature nothing (no spell slot, no action: "CastNoCost"), and
// it may be any creature, spellcaster or not; range and line of sight are not checked (the DM
// decides).
//
// The DM's save DC and attack bonus from the Cast spell tab apply (the creature has no spell list
// entry for the spell, so the game would use DC 10 / +0). They are kept per cast in memory on each
// PC; after loading a save a still-running spell falls back to the game's DC 10 for later saves -
// the same on every PC, so nothing goes out of step.
internal static class DmCastAs
{
    internal sealed class Info
    {
        internal int Dc, Bonus, CasterLevel;
    }

    // Keyed by the spell effect itself (not its id): gone with the effect, never mixed up between saves.
    private static readonly ConditionalWeakTable<RulesetEffectSpell, Info> Casts = new();

    internal static bool TryGet(RulesetEffectSpell effect, out Info info)
    {
        info = null;
        return effect != null && Casts.TryGetValue(effect, out info);
    }

    // --- Every PC: runs at the scheduled tick -----------------------------------------------------

    internal static IEnumerator CastAsync(string sender, string casterId, string spellName, int castLevel, int dc, int bonus,
        string[] targetIds, int[] aim)
    {
        try
        {
            Cast(sender, casterId, spellName, castLevel, dc, bonus, targetIds, aim);
        }
        catch (Exception ex)
        {
            Main.Log($"Cast as: '{spellName}' failed: {ex}");

            if (DmNetwork.IsHost)
            {
                DmOverlay.Show("Cast as a creature failed - see the log.");
            }
        }

        yield break;
    }

    private static void Cast(string sender, string casterId, string spellName, int castLevel, int dc, int bonus, string[] targetIds, int[] aim)
    {
        var spell = DatabaseRepository.GetDatabase<SpellDefinition>().GetElement(spellName, true);

        if (spell?.EffectDescription == null)
        {
            Main.Log($"Cast as: unknown spell '{spellName}'");
            return;
        }

        var service = ServiceRepository.GetService<IGameLocationCharacterService>();
        var everyone = service.PartyCharacters.Concat(service.GuestCharacters).Concat(service.AllValidEntities)
            .Where(c => c?.RulesetCharacter != null)
            .Distinct()
            .ToList();

        GameLocationCharacter Find(string id) =>
            ulong.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var guid)
                ? everyone.FirstOrDefault(c => c.RulesetCharacter.Guid == guid)
                : null;

        var caster = Find(casterId);
        var title = Gui.Localize(spell.GuiPresentation.Title);

        if (caster == null || caster.RulesetCharacter.IsDeadOrDyingOrUnconscious)
        {
            Main.Log($"Cast as: the caster of {title} is gone or down - nothing cast");

            if (DmNetwork.IsHost)
            {
                DmOverlay.Show($"{title}: the caster is gone or down - nothing cast.");
            }

            return;
        }

        var effect = spell.EffectDescription;

        // Targets in the order the DM clicked them (the same on every PC).
        var targets = new List<GameLocationCharacter>();

        foreach (var id in targetIds)
        {
            var target = Find(id);

            // Dart spells (Magic Missile...): a creature once per dart, as the game's own target cursor does.
            if (target != null && (DmSpellTool.AllowsRepeats(effect) || !targets.Contains(target)))
            {
                targets.Add(target);
            }
        }

        if (!effect.IsAoE && effect.TargetType == RuleDefinitions.TargetType.Self)
        {
            targets.Clear();
            targets.Add(caster);
        }

        // The spell effect, for this caster. No spell list entry (repertoire): nothing is spent.
        // Registered when the cast actually starts, as the game's own spell cursor does
        // (delayRegistration; CharacterActionParams.SignalActionStarting) - a queued cast that never
        // starts leaves nothing behind (review, 2026-11-09).
        var slotLevel = spell.SpellLevel == 0 ? 0 : Mathf.Max(castLevel, spell.SpellLevel);
        var spellEffect = ServiceRepository.GetService<IRulesetImplementationService>()
            .InstantiateEffectSpell(caster.RulesetCharacter, null, spell, slotLevel, true);

        Casts.Add(spellEffect, new Info { Dc = dc, Bonus = bonus, CasterLevel = spell.SpellLevel == 0 ? castLevel : 0 });

        // The same cast the game's spell cursor builds.
        var actionParams = new CharacterActionParams(caster, ActionDefinitions.Id.CastNoCost) { RulesetEffect = spellEffect };

        foreach (var target in targets)
        {
            actionParams.TargetCharacters.Add(target);
            actionParams.ActionModifiers.Add(new ActionModifier());
        }

        // Areas and spells placed on a square: the aimed square (single-target spells have none,
        // as with the game's own target cursor).
        if ((effect.IsAoE || effect.TargetType == RuleDefinitions.TargetType.Position) && aim is { Length: 3 })
        {
            var cell = new int3(aim[0], aim[1], aim[2]);
            actionParams.Positions.Add(cell);
            actionParams.CursorHoveredPosition = DmSpellTool.AimPoint(effect, cell);
            actionParams.HasMagneticTargeting = false;
        }

        // Queued behind whatever the creature is doing right now (never cuts its current action short).
        ServiceRepository.GetService<IGameLocationActionService>().ExecuteAction(actionParams, null, true);

        var report = $"Cast as {caster.Name}: {title} (level {castLevel}, DC {dc}, attack +{bonus}) by {sender}" +
                     (targets.Count > 0 ? ": " + string.Join(", ", targets.Select(t => t.Name)) : string.Empty);
        Main.Log(report);

        // Names the DM: the DM's screen only (players see the creature cast, and the combat log).
        if (DmNetwork.IsHost)
        {
            DmOverlay.Show(report);
        }
    }
}

// The DM's save DC for a spell cast "as" a creature.
[HarmonyPatch(typeof(RulesetEffectSpell), nameof(RulesetEffectSpell.SaveDC), MethodType.Getter)]
internal static class DmCastAsSaveDcPatch
{
    private static void Postfix(RulesetEffectSpell __instance, ref int __result)
    {
        if (DmCastAs.TryGet(__instance, out var info))
        {
            __result = info.Dc;
        }
    }
}

// The DM's attack bonus for a spell cast "as" a creature (the game rolls d20 + this).
[HarmonyPatch(typeof(RulesetEffectSpell), nameof(RulesetEffectSpell.MagicAttackBonus), MethodType.Getter)]
internal static class DmCastAsAttackBonusPatch
{
    private static void Postfix(RulesetEffectSpell __instance, ref int __result)
    {
        if (DmCastAs.TryGet(__instance, out var info))
        {
            __result = info.Bonus;
        }
    }
}

// Cantrips grow with the caster's level; a creature casting "as" has no caster level for the spell,
// so the DM's "Caster level" from the Cast spell tab is used.
[HarmonyPatch(typeof(CharacterActionCastSpell), "GetAdvancementData")]
internal static class DmCastAsCantripLevelPatch
{
    private static readonly System.Reflection.MethodInfo SetAddDice =
        AccessTools.PropertySetter(typeof(CharacterActionMagicEffect), "AddDice");

    private static void Postfix(CharacterActionCastSpell __instance)
    {
        try
        {
            var spell = __instance.ActiveSpell;

            if (!DmCastAs.TryGet(spell, out var info) || info.CasterLevel <= 0)
            {
                return;
            }

            var effect = spell.EffectDescription;

            if (effect.HasCasterLevelAdvancement && effect.EffectAdvancement != null)
            {
                SetAddDice?.Invoke(__instance, new object[] { effect.EffectAdvancement.ComputeAdditionalDiceByCasterLevel(info.CasterLevel) });
            }
        }
        catch (Exception ex)
        {
            DmErrors.Report("Cast spell", "cast as: cantrip level", ex);
        }
    }
}

// With no spell list entry the game treats the cast as a ritual: the combat log would say "casts ...
// as a ritual" and material components would be used up. For a DM cast: the normal "casts" line,
// nothing used up.
[HarmonyPatch(typeof(RulesetCharacter), nameof(RulesetCharacter.CastRitual))]
internal static class DmCastAsNotRitualPatch
{
    private static bool Prefix(RulesetCharacter __instance, RulesetEffectSpell activeSpell)
    {
        if (!DmCastAs.TryGet(activeSpell, out _))
        {
            return true;
        }

        __instance.SpellCast?.Invoke(__instance, activeSpell);
        return false;
    }
}

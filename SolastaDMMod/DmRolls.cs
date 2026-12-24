using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// Rolls for the player characters (v0.22.0, work list item 2 - Pyrae 2026-11-26; v0.22.1 11-27).
//
//   * DM menu -> Rolls tab: pick heroes (or Whole party), a check (ability / skill / tool) or a save,
//     a Difficulty Class, the DM's advantage switch and who sees it, then
//       - "Roll now": the DM rolls for them at once, or
//       - "Send to players": each player gets the request in his PC Menu and clicks Roll for his own
//         hero; heroes the DM's PC holds (sidelined, or no player) get Roll / Skip buttons in the DM's
//         results list. Any waiting hero can be skipped.
//   * Saves (v0.22.1): "Against" - magic (any or one school), a condition, a damage type. Passed to the
//     game's own save features, so e.g. Fey Ancestry (vs charmed), Halfling Brave (vs frightened),
//     Dwarven Resilience (vs poison), Spell Resistance (vs magic) apply exactly as for the game's spells.
//     Two corrections where the game's data is looser than 5e (Pyrae 11-27): Gnome Cunning only against
//     magic, Antitoxin only against poison (DmRollsSaveFeaturePatch).
//   * Who sees it: Only me (DM rolls only; the players see "DM - Rolling..."), Me + player, Everyone.
//   * Plain dice rollers: the DM's (Only me / Everyone) here, the players' in their PC Menu
//     (DmPlayerMenu - always seen by everyone). Advantage / disadvantage applies to every die (v0.22.2).
//   * Favorites (v0.22.1): up to 5 saved rolls (heroes included), rolled exactly as saved.
//   * Heroes marked "Never rolls" (the DM's placeholder hero) are left out of every roll.
//
// The rolls are the game's own: GameLocationCharacter.RollAbilityCheck (the Dungeon Maker's Roll
// activator uses it) and, for saves, the game's pattern for a save that no spell causes
// (RulesetCharacter.RollConcentrationCheck: ComputeBaseSavingThrowBonus + ComputeSavingThrowModifier,
// then RulesetActor.RollSavingThrow). So every bonus, advantage and UB addition counts, and the game
// writes its own log line (DC, roll + bonus, success / failure) and shows its die.
//
// Every roll is a synced command: every PC rolls at the same tick, so the game's shared random
// numbers stay the same on all PCs. A secret roll still rolls everywhere - only the display (log
// line, die, captions) is skipped on PCs that may not see it (DmRollsHideDisplayPatch).
internal static class DmRolls
{
    internal const int VisDm = 0, VisPlayer = 1, VisAll = 2;

    internal static readonly string[] Abilities =
        { "Strength", "Dexterity", "Constitution", "Intelligence", "Wisdom", "Charisma" };

    internal static readonly string[] DiceNames = { "d4", "d6", "d8", "d10", "d12", "d20", "d100" };

    private static readonly RuleDefinitions.DieType[] DiceTypes =
    {
        RuleDefinitions.DieType.D4, RuleDefinitions.DieType.D6, RuleDefinitions.DieType.D8,
        RuleDefinitions.DieType.D10, RuleDefinitions.DieType.D12, RuleDefinitions.DieType.D20,
        RuleDefinitions.DieType.D10   // d100 = two d10s (tens and units); the game has no d100 die
    };

    // The game's own names (as in its data - note "SchoolEnchantment").
    private static readonly (string Name, string Title)[] Schools =
    {
        ("SchoolAbjuration", "Abjuration"), ("SchoolConjuration", "Conjuration"), ("SchoolDivination", "Divination"),
        ("SchoolEnchantment", "Enchantment"), ("SchoolEvocation", "Evocation"), ("SchoolIllusion", "Illusion"),
        ("SchoolNecromancy", "Necromancy"), ("SchoolTransmutation", "Transmutation")
    };

    private static readonly (string Name, string Title)[] Conditions =
    {
        ("ConditionCharmed", "charmed"), ("ConditionFrightened", "frightened"), ("ConditionPoisoned", "poisoned"),
        ("ConditionParalyzed", "paralyzed"), ("ConditionRestrained", "restrained"), ("ConditionStunned", "stunned"),
        ("ConditionBlinded", "blinded"), ("ConditionPossessed", "possessed")
    };

    private static readonly (string Name, string Title)[] Damages =
    {
        ("DamagePoison", "poison"), ("DamageFire", "fire"), ("DamageCold", "cold"), ("DamageAcid", "acid"),
        ("DamageLightning", "lightning"), ("DamageThunder", "thunder"), ("DamageNecrotic", "necrotic"),
        ("DamageRadiant", "radiant"), ("DamagePsychic", "psychic"), ("DamageForce", "force")
    };

    internal sealed class Entry
    {
        public ulong Guid;
        public string Name;
        public int State;          // 0 waiting, 1 rolled, 2 skipped
        public int Total;
        public bool Pass;
    }

    // What to roll - the settings of a request, the tab's choices and a favorite.
    internal sealed class Spec
    {
        public bool Save;
        public string Ability = "Dexterity";
        public string Proficiency = string.Empty;   // skill or tool (checks)
        public int Dc = 10;
        public int Adv;                             // 1 advantage, -1 disadvantage
        public int Vis = VisAll;
        public bool Magic;                          // saves: against magic
        public string School = string.Empty;        // "" = any school
        public string Condition = string.Empty;
        public string Damage = string.Empty;

        public Spec Clone() => (Spec)MemberwiseClone();

        public bool SameAs(Spec o) =>
            Save == o.Save && Ability == o.Ability && Proficiency == o.Proficiency && Dc == o.Dc && Adv == o.Adv
            && Vis == o.Vis && Magic == o.Magic && School == o.School && Condition == o.Condition && Damage == o.Damage;
    }

    internal sealed class Request
    {
        public int Id;
        public Spec Spec;
        public bool RollNow;
        public string Title;
        public readonly List<Entry> Entries = new();
        public bool Done => Entries.All(e => e.State != 0);
    }

    internal static Request Current { get; private set; }

    // True while this PC rolls a roll it may not see: the game's display handlers skip.
    internal static bool Hiding;

    // While a DM save is being worked out (DmRollsSaveFeaturePatch reads these).
    internal static bool SaveActive;
    internal static Spec SaveSpec;

    // ============================================================================================
    // Characters
    // ============================================================================================

    internal static GameLocationCharacter Find(ulong guid)
    {
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();
        return service?.PartyCharacters.Concat(service.InactivePartyCharacters).FirstOrDefault(c => c != null && c.Guid == guid);
    }

    // Party heroes. v0.22.2 (Pyrae 11-27): sidelined heroes are left out - rolls for them didn't work
    // in the test and he handles sidelined characters another way (future list).
    internal static List<GameLocationCharacter> Heroes()
    {
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();

        if (service == null)
        {
            return new List<GameLocationCharacter>();
        }

        return service.PartyCharacters
            .Where(c => c?.RulesetCharacter is RulesetCharacterHero && !IsSidelined(c))
            .Distinct()
            .ToList();
    }

    internal static bool IsSidelined(GameLocationCharacter c) => DmSideline.IsSidelined(c?.RulesetCharacter);

    // This PC controls the character (the game's own controller assignment).
    internal static bool LocalControls(GameLocationCharacter c)
    {
        try
        {
            return c != null && (ServiceRepository.GetService<IPlayerControllerService>()?.ActivePlayerController?.IsCharacterControlled(c) ?? false);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Rolls", "finding who controls a hero", ex);
            return false;
        }
    }

    // On a player's PC: a hero he rolls for himself.
    internal static bool PlayerRollsHere(GameLocationCharacter c) => c != null && !IsSidelined(c) && LocalControls(c);

    // On the DM's PC: heroes the DM rolls for (sidelined, or held by the DM's PC).
    internal static bool DmRollsFor(GameLocationCharacter c) => c != null && (IsSidelined(c) || LocalControls(c));

    internal static string PlayerName(GameLocationCharacter c)
    {
        try
        {
            return ServiceRepository.GetService<IPlayerControllerService>()?.GetPlayerController(c.ControllerId)?.Nickname ?? "?";
        }
        catch (Exception ex)
        {
            DmErrors.Report("Rolls", "a player's name", ex);
            return "?";
        }
    }

    // ============================================================================================
    // Names
    // ============================================================================================

    internal static string SkillTitle(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        try
        {
            if (Array.IndexOf(SkillDefinitions.AllSkillNames, name) >= 0)
            {
                return Gui.Localize(DatabaseRepository.GetDatabase<SkillDefinition>().GetElement(name).GuiPresentation.Title);
            }

            return Gui.Localize(DatabaseRepository.GetDatabase<ToolTypeDefinition>().GetElement(name).GuiPresentation.Title);
        }
        catch
        {
            // Safe to ignore: only a name is missing, and the game's internal name is shown instead.
            return name;
        }
    }

    private static string TitleOf((string Name, string Title)[] list, string name) =>
        list.FirstOrDefault(x => x.Name == name).Title ?? name;

    internal static string MakeTitle(Spec s)
    {
        var text = s.Save ? $"{s.Ability} save DC {s.Dc}"
            : string.IsNullOrEmpty(s.Proficiency) ? $"{s.Ability} check DC {s.Dc}"
            : $"{SkillTitle(s.Proficiency)} ({s.Ability}) check DC {s.Dc}";

        if (s.Save)
        {
            var against = new List<string>();

            if (s.Magic)
            {
                against.Add(string.IsNullOrEmpty(s.School) ? "magic" : "magic (" + TitleOf(Schools, s.School) + ")");
            }

            if (!string.IsNullOrEmpty(s.Condition))
            {
                against.Add(TitleOf(Conditions, s.Condition));
            }

            if (!string.IsNullOrEmpty(s.Damage))
            {
                against.Add(TitleOf(Damages, s.Damage));
            }

            if (against.Count > 0)
            {
                text += " vs " + string.Join(", ", against);
            }
        }

        return s.Adv > 0 ? text + " (advantage)" : s.Adv < 0 ? text + " (disadvantage)" : text;
    }

    internal static string VisText(int vis) => vis switch
    {
        VisDm => "only the DM sees it and players see \"DM - Rolling...\"",
        VisPlayer => "the DM and the rolling player see it",
        _ => "everyone sees it"
    };

    // The roll line (Pyrae 11-27 "AA"): "Athletics (Strength) check DC 10 - everyone sees it".
    internal static string FullText(Spec s) => MakeTitle(s) + " - " + VisText(s.Vis);

    // ============================================================================================
    // Sending (DM's PC; players send RollCheck for their own heroes and RollDice)
    // ============================================================================================

    private static int _nextId = 1 + (int)(DateTime.Now.Ticks % 100000);

    internal static void SendRequest(Spec s, List<GameLocationCharacter> heroes, bool rollNow)
    {
        if (!DmNetwork.DmTools || !DmNetwork.IsHost || Gui.GameLocation == null)
        {
            DmOverlay.Show("Rolls: only the host (DM), on a map.");
            return;
        }

        if (heroes.Count == 0)
        {
            DmOverlay.Show("Rolls: pick at least one hero.");
            return;
        }

        var guids = heroes.Select(h => h.Guid.ToString(CultureInfo.InvariantCulture)).ToArray();
        DmNetwork.Send(DmNetwork.DmCommand.RollRequest, _nextId++, s.Save, s.Ability, s.Proficiency ?? string.Empty, s.Dc, s.Adv, s.Vis,
            guids, rollNow, s.Magic, s.School ?? string.Empty, s.Condition ?? string.Empty, s.Damage ?? string.Empty);
    }

    internal static void SendRoll(Entry entry)
    {
        if (Current != null && entry != null && entry.State == 0)
        {
            DmNetwork.Send(DmNetwork.DmCommand.RollCheck, Current.Id, entry.Guid.ToString(CultureInfo.InvariantCulture));
        }
    }

    internal static void SendSkip(Entry entry)
    {
        if (Current != null && entry != null && entry.State == 0 && DmNetwork.IsHost)
        {
            DmNetwork.Send(DmNetwork.DmCommand.RollSkip, Current.Id, entry.Guid.ToString(CultureInfo.InvariantCulture));
        }
    }

    internal static void SendClear()
    {
        if (Current != null && DmNetwork.IsHost)
        {
            DmNetwork.Send(DmNetwork.DmCommand.RollClear, Current.Id);
        }
    }

    internal static void SendDice(string who, int[] counts, int modifier, int vis, int adv)
    {
        if (counts.Sum() == 0)
        {
            DmOverlay.Show("Dice: pick at least one die.");
            return;
        }

        DmNetwork.Send(DmNetwork.DmCommand.RollDice, who, counts, modifier, vis, adv);
    }

    // ============================================================================================
    // Received (every PC, same tick)
    // ============================================================================================

    internal static IEnumerator RequestAsync(string sender, int id, Spec spec, string[] guids, bool rollNow)
    {
        try
        {
            var request = new Request { Id = id, Spec = spec, RollNow = rollNow, Title = MakeTitle(spec) };

            foreach (var text in guids)
            {
                if (!ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var guid))
                {
                    continue;
                }

                var c = Find(guid);
                request.Entries.Add(new Entry { Guid = guid, Name = c?.Name ?? "?", State = c == null ? 2 : 0 });
            }

            Current = request;
            Main.Log($"DM roll {(rollNow ? "now" : "sent")} by {sender}: {request.Title}, {VisText(spec.Vis)}, {request.Entries.Count} hero(es)");

            if (spec.Vis == VisDm && !DmNetwork.IsHost)
            {
                RollingNotice();
            }

            if (rollNow)
            {
                foreach (var entry in request.Entries.Where(e => e.State == 0))
                {
                    RollEntry(request, entry);
                }
            }
            else if (!DmNetwork.IsHost && request.Entries.Any(e => PlayerRollsHere(Find(e.Guid))))
            {
                DmPlayerMenu.OnRequest();
            }
        }
        catch (Exception ex)
        {
            Main.Log("DM roll request failed: " + ex);
        }

        yield break;
    }

    // A player's PC during a secret DM roll: the top-of-screen message and a log line (Pyrae 11-27).
    private static void RollingNotice()
    {
        DmOverlay.Show("DM - Rolling...");
        ConsoleLine("DM - Rolling...");
    }

    internal static IEnumerator CheckAsync(string sender, int id, string guidText)
    {
        try
        {
            var entry = FindEntry(id, guidText);

            if (entry != null && entry.State == 0)
            {
                RollEntry(Current, entry);
                Main.Log($"DM roll: {entry.Name} rolled ({sender}) {Current.Title}: {entry.Total} {(entry.Pass ? "pass" : "fail")}");
            }
        }
        catch (Exception ex)
        {
            Main.Log("DM roll failed: " + ex);
        }

        yield break;
    }

    internal static IEnumerator SkipAsync(string sender, int id, string guidText)
    {
        var entry = FindEntry(id, guidText);

        if (entry != null && entry.State == 0)
        {
            entry.State = 2;
            Main.Log($"DM roll: {entry.Name} skipped by {sender}");
        }

        yield break;
    }

    internal static IEnumerator ClearAsync(string sender, int id)
    {
        if (Current != null && Current.Id == id)
        {
            Current = null;
        }

        yield break;
    }

    internal static IEnumerator DiceAsync(string sender, string who, int[] counts, int modifier, int vis, int adv)
    {
        try
        {
            var shown = new List<string>();
            var parts = new List<string>();
            var sum = 0;

            // v0.22.2 (Pyrae 11-27): advantage / disadvantage on every die - roll it twice, keep one.
            int RollOne(int i)
            {
                if (i != 6)
                {
                    return RuleDefinitions.RollDie(DiceTypes[i], RuleDefinitions.AdvantageType.None, out _, out _);
                }

                var tens = RuleDefinitions.RollDie(RuleDefinitions.DieType.D10, RuleDefinitions.AdvantageType.None, out _, out _) % 10;
                var units = RuleDefinitions.RollDie(RuleDefinitions.DieType.D10, RuleDefinitions.AdvantageType.None, out _, out _) % 10;
                var value = tens * 10 + units;
                return value == 0 ? 100 : value;
            }

            for (var i = 0; i < DiceTypes.Length && i < counts.Length; i++)
            {
                if (counts[i] <= 0)
                {
                    continue;
                }

                parts.Add(counts[i].ToString(CultureInfo.InvariantCulture) + DiceNames[i]);

                for (var n = 0; n < counts[i]; n++)
                {
                    if (adv == 0)
                    {
                        var value = RollOne(i);
                        sum += value;
                        shown.Add(value.ToString(CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        var a = RollOne(i);
                        var b = RollOne(i);
                        var kept = adv > 0 ? Math.Max(a, b) : Math.Min(a, b);
                        sum += kept;
                        shown.Add($"{kept} ({a}/{b})");
                    }
                }
            }

            var total = sum + modifier;
            var mod = modifier == 0 ? string.Empty : modifier.ToString("+0;-#", CultureInfo.InvariantCulture);
            var text = $"{who} rolls {string.Join(" + ", parts)}{mod}{(adv > 0 ? " with advantage" : adv < 0 ? " with disadvantage" : string.Empty)}: {string.Join(", ", shown)}{(mod.Length > 0 ? " " + mod : string.Empty)} = {total}";
            Main.Log($"Dice ({sender}, {VisText(vis)}): {text}");

            if (vis == VisAll || DmNetwork.IsHost)
            {
                ConsoleLine(vis == VisAll ? text : text + " (secret)");
            }
            else
            {
                RollingNotice();
            }
        }
        catch (Exception ex)
        {
            Main.Log("Dice roll failed: " + ex);
        }

        yield break;
    }

    private static Entry FindEntry(int id, string guidText)
    {
        if (Current == null || Current.Id != id
            || !ulong.TryParse(guidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var guid))
        {
            return null;
        }

        return Current.Entries.FirstOrDefault(e => e.Guid == guid);
    }

    // The roll itself - every PC, same tick, same order.
    private static void RollEntry(Request request, Entry entry)
    {
        var c = Find(entry.Guid);

        if (c?.RulesetCharacter == null)
        {
            entry.State = 2;
            return;
        }

        var s = request.Spec;
        var visible = s.Vis == VisAll || DmNetwork.IsHost || (s.Vis == VisPlayer && LocalControls(c));
        var advantage = s.Adv > 0 ? RuleDefinitions.AdvantageType.Advantage
            : s.Adv < 0 ? RuleDefinitions.AdvantageType.Disadvantage
            : RuleDefinitions.AdvantageType.None;

        Hiding = !visible;

        try
        {
            if (s.Save)
            {
                RollSave(c, s, entry, advantage, visible);
            }
            else
            {
                var modifier = new ActionModifier();
                var total = c.RollAbilityCheck(s.Ability, s.Proficiency, s.Dc, advantage, modifier, false, 0,
                    out var outcome, out _, true);
                entry.Total = total;
                entry.Pass = outcome is RuleDefinitions.RollOutcome.Success or RuleDefinitions.RollOutcome.CriticalSuccess;
            }
        }
        finally
        {
            Hiding = false;
        }

        entry.State = 1;
    }

    // The game's pattern for a save no spell causes (concentration check), plus its "use a better
    // ability" features (TryRollSavingThrow's PriorityAbilityScore) and, v0.22.1, what the save is
    // against (school / condition / damage type - the same values the game passes for its spells).
    private static void RollSave(GameLocationCharacter c, Spec s, Entry entry, RuleDefinitions.AdvantageType advantage, bool visible)
    {
        var actor = c.RulesetCharacter;
        var ability = s.Ability;

        if (actor.IsAutomaticallyFailingSavingThrow(ability))
        {
            entry.Total = 0;
            entry.Pass = false;

            if (visible)
            {
                ConsoleLine($"{c.Name} automatically fails the {ability} save (DC {s.Dc}).");
            }

            return;
        }

        actor.EnumerateFeaturesToBrowse<ISavingThrowAffinityProvider>(actor.FeaturesToBrowse);

        foreach (var feature in actor.FeaturesToBrowse.ToList())
        {
            if (feature is not ISavingThrowAffinityProvider provider
                || string.IsNullOrEmpty(provider.PriorityAbilityScore) || provider.PriorityAbilityScore == ability)
            {
                continue;
            }

            var current = AttributeDefinitions.ComputeAbilityScoreModifier(actor.GetAttribute(ability).CurrentValue);

            if (AttributeDefinitions.ComputeAbilityScoreModifier(actor.GetAttribute(provider.PriorityAbilityScore).CurrentValue) > current)
            {
                actor.ReplacedAbilityScoreForSave?.Invoke(actor, feature, ability, provider.PriorityAbilityScore);
                ability = provider.PriorityAbilityScore;
            }
        }

        var modifier = new ActionModifier();
        var bonus = actor.ComputeBaseSavingThrowBonus(ability, modifier.SavingThrowModifierTrends);
        var context = (ServiceRepository.GetService<IRulesetImplementationService>() as RulesetImplementationManager)?.ComputeCharacterSavingThrowContext(actor) ?? 0;
        var school = s.Magic ? s.School ?? string.Empty : string.Empty;
        var accounted = new List<ISavingThrowAffinityProvider>();

        SaveActive = true;
        SaveSpec = s;

        try
        {
            // One call per "form", like the game's TryRollSavingThrow (shared accounted list).
            var any = false;

            if (!string.IsNullOrEmpty(s.Damage))
            {
                actor.ComputeSavingThrowModifier(ability, EffectForm.EffectFormType.Damage, string.Empty, school, s.Damage,
                    string.Empty, string.Empty, modifier, accounted, context);
                any = true;
            }

            if (!string.IsNullOrEmpty(s.Condition))
            {
                actor.ComputeSavingThrowModifier(ability, EffectForm.EffectFormType.Condition, string.Empty, school, string.Empty,
                    s.Condition, string.Empty, modifier, accounted, context);
                any = true;
            }

            if (!any)
            {
                actor.ComputeSavingThrowModifier(ability, EffectForm.EffectFormType.Damage, string.Empty, school, string.Empty,
                    string.Empty, string.Empty, modifier, accounted, context);
            }
        }
        finally
        {
            SaveActive = false;
            SaveSpec = null;
        }

        if (advantage != RuleDefinitions.AdvantageType.None)
        {
            // The same trend the game adds for a check's base affinity (PrepareActionModifier).
            modifier.SavingThrowAdvantageTrends.Add(new RuleDefinitions.TrendInfo(
                advantage == RuleDefinitions.AdvantageType.Advantage ? 1 : -1, RuleDefinitions.FeatureSourceType.CharacterFeature, "Unknown", null));
        }

        actor.RollSavingThrow(bonus, ability, null, modifier.SavingThrowModifierTrends, modifier.SavingThrowAdvantageTrends,
            modifier.GetSavingThrowModifier(ability), s.Dc, false, out var outcome, out var delta);

        entry.Total = s.Dc + delta;
        entry.Pass = outcome is RuleDefinitions.RollOutcome.Success or RuleDefinitions.RollOutcome.CriticalSuccess;
    }

    internal static void ConsoleLine(string text)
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

    internal static void ResetLocal() => Current = null;

    // ============================================================================================
    // "Never rolls" heroes (the DM's placeholder), by hero name.
    // v0.26.3 (Pyrae 12-11): kept in the save like the favorites (game variable, synced command), ready
    // for adding and removing heroes later. The old list on the DM's PC (PlayerPrefs) is dropped.
    // ============================================================================================

    private const string NeverKey = "SolastaDMMod.Rolls.Never";   // pre-0.26.3 PC copy - deleted
    private const string NeverVariable = "DmMod_RollNever";
    private static HashSet<string> _never;
    private static string _neverRaw;
    private static bool _oldNeverDropped;

    private static HashSet<string> NeverSet()
    {
        if (!_oldNeverDropped)
        {
            _oldNeverDropped = true;

            if (PlayerPrefs.HasKey(NeverKey))
            {
                PlayerPrefs.DeleteKey(NeverKey);
                PlayerPrefs.Save();
                Main.Log("Rolls: old \"never rolls\" list on this PC dropped (kept in each save now).");
            }
        }

        string raw;

        try
        {
            raw = ServiceRepository.GetService<IGameVariableService>() is { } service && service.TryFindVariable(NeverVariable, out var v)
                ? v.StringValue ?? string.Empty
                : string.Empty;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Rolls", "reading the \"never rolls\" list", ex);
            raw = string.Empty;
        }

        if (_never == null || raw != _neverRaw)
        {
            _neverRaw = raw;
            _never = new HashSet<string>(raw.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries));
        }

        return _never;
    }

    internal static bool IsNever(GameLocationCharacter c) => c != null && NeverSet().Contains(c.Name);

    // Every PC: the DM changed who never rolls - store it in this game's variable (kept in the save).
    internal static void OnNever(string raw)
    {
        var service = ServiceRepository.GetService<IGameVariableService>();

        if (service == null)
        {
            Main.Log("Rolls: the game's variable store isn't available - \"never rolls\" not saved.");
            return;
        }

        var variable = service.TryFindVariable(NeverVariable, out var v)
            ? v
            : service.RegisterVariable(NeverVariable, GameVariableDefinitions.Scope.Campaign, string.Empty);

        variable.StringValue = raw ?? string.Empty;
        Main.Log($"Rolls: never rolls saved with the game: {(string.IsNullOrEmpty(raw) ? "nobody" : raw.Replace("|", ", "))}");
    }

    internal static void SetNever(GameLocationCharacter c, bool never)
    {
        if (c == null)
        {
            return;
        }

        var set = NeverSet();

        if (never)
        {
            set.Add(c.Name);
        }
        else
        {
            set.Remove(c.Name);
        }

        // Every PC stores it on arrival (OnNever); the list here already shows the change.
        DmNetwork.Send(DmNetwork.DmCommand.RollNever, string.Join("|", set));
    }

    // ============================================================================================
    // Favorites (v0.22.1, Pyrae 11-27): up to 5, heroes included, rolled exactly as saved.
    // v0.26.2 (Pyrae 12-11: "favorites should go with the save and party in it"): kept in the save,
    // in a Campaign-scope string variable of the game's own variable system (like map notes), so each
    // save has its own. Changed through a synced command, so every PC's copy stays the same. The old
    // favorites on the DM's PC (PlayerPrefs) are dropped (Pyrae: not important). Heroes by name.
    // ============================================================================================

    private const string FavKey = "SolastaDMMod.Rolls.Favorites";   // pre-0.26.2 PC copy - deleted
    private const string FavVariable = "DmMod_RollFavorites";
    private const int MaxFavorites = 5;
    private static string _favRaw;
    private static bool _oldFavsDropped;

    internal sealed class Favorite
    {
        public Spec Spec;
        public List<string> Heroes;
        public string Text => string.Join(", ", Heroes) + " - " + FullText(Spec);
    }

    private static List<Favorite> _favorites;

    private static GameVariable FavoritesVariable(bool create)
    {
        var service = ServiceRepository.GetService<IGameVariableService>();

        if (service == null)
        {
            return null;
        }

        if (service.TryFindVariable(FavVariable, out var variable))
        {
            return variable;
        }

        return create ? service.RegisterVariable(FavVariable, GameVariableDefinitions.Scope.Campaign, string.Empty) : null;
    }

    private static List<Favorite> Favorites()
    {
        if (!_oldFavsDropped)
        {
            _oldFavsDropped = true;

            if (PlayerPrefs.HasKey(FavKey))
            {
                PlayerPrefs.DeleteKey(FavKey);
                PlayerPrefs.Save();
                Main.Log("Rolls: old favorites on this PC dropped (favorites are kept in each save now).");
            }
        }

        string raw;

        try
        {
            raw = FavoritesVariable(false)?.StringValue ?? string.Empty;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Rolls", "reading favorites", ex);
            raw = string.Empty;
        }

        if (_favorites != null && raw == _favRaw)
        {
            return _favorites;
        }

        _favRaw = raw;
        _favorites = new List<Favorite>();

        foreach (var line in raw.Split('\n'))
        {
            var f = line.Split('\t');

            if (f.Length < 11)
            {
                continue;
            }

            try
            {
                _favorites.Add(new Favorite
                {
                    Spec = new Spec
                    {
                        Save = f[0] == "1", Ability = f[1], Proficiency = f[2], Dc = int.Parse(f[3], CultureInfo.InvariantCulture),
                        Adv = int.Parse(f[4], CultureInfo.InvariantCulture), Vis = int.Parse(f[5], CultureInfo.InvariantCulture),
                        Magic = f[6] == "1", School = f[7], Condition = f[8], Damage = f[9]
                    },
                    Heroes = f[10].Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).ToList()
                });
            }
            catch (Exception ex)
            {
                DmErrors.Report("Rolls", "a damaged favorite was skipped", ex);
            }
        }

        return _favorites;
    }

    private static void SaveFavorites()
    {
        var lines = Favorites().Select(x => string.Join("\t",
            x.Spec.Save ? "1" : "0", x.Spec.Ability, x.Spec.Proficiency, x.Spec.Dc.ToString(CultureInfo.InvariantCulture),
            x.Spec.Adv.ToString(CultureInfo.InvariantCulture), x.Spec.Vis.ToString(CultureInfo.InvariantCulture),
            x.Spec.Magic ? "1" : "0", x.Spec.School, x.Spec.Condition, x.Spec.Damage, string.Join("|", x.Heroes)));

        // Every PC stores it on arrival (OnFavorites); the list here already shows the change.
        DmNetwork.Send(DmNetwork.DmCommand.RollFavorites, string.Join("\n", lines));
    }

    // Every PC: the DM's favorites changed - store them in this game's variable (kept in the save).
    internal static void OnFavorites(string raw)
    {
        var variable = FavoritesVariable(true);

        if (variable == null)
        {
            Main.Log("Rolls: the game's variable store isn't available - favorites not saved.");
            return;
        }

        variable.StringValue = raw ?? string.Empty;
        Main.Log($"Rolls: favorites saved with the game ({(string.IsNullOrEmpty(raw) ? 0 : raw.Split('\n').Length)})");
    }

    private static Favorite FindFavorite(Spec s, List<string> heroes) =>
        Favorites().FirstOrDefault(x => x.Spec.SameAs(s) && x.Heroes.SequenceEqual(heroes));

    // Rolled exactly as saved; v0.22.2 (Pyrae 11-27): the DM picks Roll now or Send to players.
    private static void RollFavorite(Favorite fav, bool rollNow)
    {
        var all = Heroes();
        var heroes = fav.Heroes.Select(n => all.FirstOrDefault(h => h.Name == n)).Where(h => h != null).ToList();

        if (heroes.Count < fav.Heroes.Count)
        {
            DmOverlay.Show("Favorite: some of its heroes aren't in the party - rolling for the rest.");
        }

        SendRequest(fav.Spec, heroes, rollNow);
    }

    // ============================================================================================
    // DM menu -> Rolls tab
    // ============================================================================================

    private static Spec _spec = new();
    private static string _dcText = "10";
    private static readonly HashSet<ulong> Picked = new();
    private static readonly int[] DmDice = new int[7];
    private static int _dmDiceMod;
    private static int _dmDiceVis = VisAll;
    private static int _dmDiceAdv;
    private static Vector2 _scroll;
    private static List<(string Name, string Title, string Ability)> _profs;

    private static List<(string Name, string Title, string Ability)> Proficiencies()
    {
        if (_profs != null)
        {
            return _profs;
        }

        _profs = new List<(string, string, string)>();

        try
        {
            foreach (var name in SkillDefinitions.AllSkillNames)
            {
                var skill = DatabaseRepository.GetDatabase<SkillDefinition>().GetElement(name);
                _profs.Add((name, Gui.Localize(skill.GuiPresentation.Title), skill.AbilityScore));
            }

            _profs.Sort((a, b) => string.Compare(a.Item2, b.Item2, StringComparison.CurrentCultureIgnoreCase));

            var tools = DatabaseRepository.GetDatabase<ToolTypeDefinition>()
                .Where(t => t != null && !t.GuiPresentation.Hidden)
                .Select(t => (t.Name, Gui.Localize(t.GuiPresentation.Title) + " (tool)", string.IsNullOrEmpty(t.MainAbilityScore) ? "Dexterity" : t.MainAbilityScore))
                .OrderBy(t => t.Item2)
                .ToList();

            _profs.AddRange(tools);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Rolls", "skill and tool list", ex);
        }

        return _profs;
    }

    private static GUIStyle _onStyle, _headStyle, _wrapStyle, _goStyle, _starStyle;

    // A button that shows as pressed (bold, "► ") when on.
    internal static bool Choice(string text, bool on, float width)
    {
        _onStyle ??= new GUIStyle(DmSpawnMenu.SmallButtonStyle) { fontStyle = FontStyle.Bold };
        return GUILayout.Button((on ? "► " : string.Empty) + text, on ? _onStyle : DmSpawnMenu.SmallButtonStyle,
            GUILayout.Width(width), GUILayout.Height(30));
    }

    // Roll now / Send to players / Roll dice: yellow tint + bold (Pyrae 11-27).
    internal static bool GoButton(string text, GUIStyle buttonStyle, float width)
    {
        _goStyle ??= new GUIStyle(buttonStyle) { fontStyle = FontStyle.Bold };
        var old = GUI.backgroundColor;
        GUI.backgroundColor = new Color(1f, 0.85f, 0.2f);
        var clicked = GUILayout.Button(text, _goStyle, GUILayout.Width(width), GUILayout.Height(34));
        GUI.backgroundColor = old;
        return clicked;
    }

    private static void ChoiceRow(string label, (string Name, string Title)[] list, string current, Action<string> set, float width)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(label, _headStyle, GUILayout.Width(110));

        if (Choice("None", string.IsNullOrEmpty(current), 80))
        {
            set(string.Empty);
        }

        foreach (var item in list)
        {
            if (Choice(item.Title, current == item.Name, width))
            {
                set(item.Name);
            }
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
    }

    private static void ResetTab()
    {
        _spec = new Spec();
        _dcText = "10";
        Picked.Clear();
    }

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        _headStyle ??= new GUIStyle(labelStyle) { fontStyle = FontStyle.Bold };
        _wrapStyle ??= new GUIStyle(labelStyle) { wordWrap = true };
        _starStyle ??= new GUIStyle(DmSpawnMenu.SmallButtonStyle) { fontSize = 20, padding = new RectOffset(2, 2, 0, 2) };

        if (Gui.GameLocation == null)
        {
            GUILayout.Label("Rolls work on a map.", labelStyle);
            return;
        }

        var s = _spec;
        _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));

        // --- What ---
        GUILayout.BeginHorizontal();
        GUILayout.Label("Roll:", _headStyle, GUILayout.Width(110));

        if (Choice("Check", !s.Save, 110))
        {
            s.Save = false;
        }

        if (Choice("Saving throw", s.Save, 150))
        {
            s.Save = true;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        GUILayout.Label("Ability:", _headStyle, GUILayout.Width(110));

        foreach (var ability in Abilities)
        {
            if (Choice(ability, s.Ability == ability, 150))
            {
                s.Ability = ability;
            }
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        if (!s.Save)
        {
            GUILayout.Label("Skill or tool (picking one sets its usual ability - change the ability after if needed):", labelStyle);

            var all = new List<(string Name, string Title, string Ability)> { (string.Empty, "None (ability only)", null) };
            all.AddRange(Proficiencies());
            const int perRow = 6;

            for (var row = 0; row * perRow < all.Count; row++)
            {
                GUILayout.BeginHorizontal();

                foreach (var p in all.Skip(row * perRow).Take(perRow))
                {
                    if (Choice(p.Title, s.Proficiency == p.Name, 186))
                    {
                        s.Proficiency = p.Name;

                        if (p.Ability != null && Array.IndexOf(Abilities, p.Ability) >= 0)
                        {
                            s.Ability = p.Ability;
                        }
                    }
                }

                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
            }
        }
        else
        {
            // --- Against (saves) ---
            GUILayout.BeginHorizontal();
            GUILayout.Label("Against:", _headStyle, GUILayout.Width(110));

            if (Choice("Magic", s.Magic, 100))
            {
                s.Magic = !s.Magic;
            }

            if (s.Magic)
            {
                if (Choice("Any school", string.IsNullOrEmpty(s.School), 120))
                {
                    s.School = string.Empty;
                }

                foreach (var school in Schools)
                {
                    if (Choice(school.Title, s.School == school.Name, 126))
                    {
                        s.School = school.Name;
                    }
                }
            }
            else
            {
                GUILayout.Label("  (off = not magic: a fall, a trap's blade, poison...)", labelStyle);
            }

            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            ChoiceRow("Condition:", Conditions, s.Condition, v => s.Condition = v, 116);
            ChoiceRow("Damage:", Damages, s.Damage, v => s.Damage = v, 100);
        }

        // --- DC, advantage, who sees it ---
        GUILayout.Space(4);
        GUILayout.BeginHorizontal();
        GUILayout.Label("DC:", _headStyle, GUILayout.Width(110));

        if (GUILayout.Button("-", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(34), GUILayout.Height(30)))
        {
            s.Dc = Mathf.Max(1, s.Dc - 1);
            _dcText = s.Dc.ToString(CultureInfo.InvariantCulture);
        }

        var text = GUILayout.TextField(_dcText, 3, GUILayout.Width(60), GUILayout.Height(30));

        if (text != _dcText)
        {
            _dcText = text;

            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0)
            {
                s.Dc = value;
            }
        }

        if (GUILayout.Button("+", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(34), GUILayout.Height(30)))
        {
            s.Dc = Mathf.Min(99, s.Dc + 1);
            _dcText = s.Dc.ToString(CultureInfo.InvariantCulture);
        }

        GUILayout.Space(30);
        GUILayout.Label("Advantage:", _headStyle, GUILayout.Width(120));

        if (Choice("Advantage", s.Adv > 0, 130))
        {
            s.Adv = 1;
        }

        if (Choice("Normal", s.Adv == 0, 110))
        {
            s.Adv = 0;
        }

        if (Choice("Disadvantage", s.Adv < 0, 150))
        {
            s.Adv = -1;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        GUILayout.Label("Who sees:", _headStyle, GUILayout.Width(110));

        if (Choice("Only me (I roll)", s.Vis == VisDm, 190))
        {
            s.Vis = VisDm;
        }

        if (Choice("Me + player", s.Vis == VisPlayer, 160))
        {
            s.Vis = VisPlayer;
        }

        if (Choice("Everyone", s.Vis == VisAll, 130))
        {
            s.Vis = VisAll;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        // --- Heroes ---
        GUILayout.Space(4);
        var heroes = Heroes();
        var rollers = heroes.Where(h => !IsNever(h)).ToList();
        Picked.RemoveWhere(g => rollers.All(h => h.Guid != g));

        GUILayout.BeginHorizontal();
        GUILayout.Label("Heroes:", _headStyle, GUILayout.Width(110));

        if (GUILayout.Button("Whole party", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(140), GUILayout.Height(30)))
        {
            Picked.Clear();
            Picked.UnionWith(rollers.Select(h => h.Guid));
        }

        if (GUILayout.Button("None", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(80), GUILayout.Height(30)))
        {
            Picked.Clear();
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        foreach (var hero in heroes)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(110);

            if (IsNever(hero))
            {
                GUILayout.Label("     " + hero.Name + "  - never rolls", labelStyle, GUILayout.Width(420));

                if (GUILayout.Button("Allow rolls", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(130), GUILayout.Height(28)))
                {
                    SetNever(hero, false);
                }
            }
            else
            {
                var picked = Picked.Contains(hero.Guid);
                var who = LocalControls(hero) ? "your PC - you roll" : "player: " + PlayerName(hero);

                if (Choice(hero.Name + "  (" + who + ")", picked, 420))
                {
                    if (picked)
                    {
                        Picked.Remove(hero.Guid);
                    }
                    else
                    {
                        Picked.Add(hero.Guid);
                    }
                }

                if (GUILayout.Button("Never rolls", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(130), GUILayout.Height(28)))
                {
                    SetNever(hero, true);
                    Picked.Remove(hero.Guid);
                }
            }

            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        // --- Reset | roll line + star | Roll now | Send to players (Pyrae 11-27) ---
        GUILayout.Space(8);
        var chosen = rollers.Where(h => Picked.Contains(h.Guid)).ToList();
        var send = s.Clone();

        if (send.Save)
        {
            send.Proficiency = string.Empty;
        }
        else
        {
            send.Magic = false;
            send.School = send.Condition = send.Damage = string.Empty;
        }

        GUILayout.BeginHorizontal();

        if (GUILayout.Button("Reset", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(100), GUILayout.Height(34)))
        {
            ResetTab();
        }

        GUILayout.Space(10);
        GUILayout.Label(FullText(send), _wrapStyle, GUILayout.Width(560));

        var names = chosen.Select(h => h.Name).ToList();
        var fav = names.Count > 0 ? FindFavorite(send, names) : null;
        GUI.enabled = names.Count > 0 && (fav != null || Favorites().Count < MaxFavorites);

        if (GUILayout.Button(fav != null ? "★" : "☆", _starStyle, GUILayout.Width(36), GUILayout.Height(34)))
        {
            if (fav != null)
            {
                Favorites().Remove(fav);
            }
            else
            {
                Favorites().Add(new Favorite { Spec = send.Clone(), Heroes = names });
            }

            SaveFavorites();
        }

        GUI.enabled = true;
        GUILayout.Space(10);

        if (GoButton("Roll now", buttonStyle, 160))
        {
            SendRequest(send, chosen, rollNow: true);
        }

        GUI.enabled = s.Vis != VisDm;

        if (GoButton("Send to players", buttonStyle, 210))
        {
            SendRequest(send, chosen, rollNow: false);
        }

        GUI.enabled = true;
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        if (names.Count > 0 && fav == null && Favorites().Count >= MaxFavorites)
        {
            GUILayout.Label("Favorites are full (5) - remove one to add another.", labelStyle);
        }

        // --- Results ---
        GUILayout.Space(8);
        DrawResults(labelStyle);

        // --- DM's plain dice ---
        GUILayout.Space(10);
        GUILayout.Label("Dice roller", _headStyle);
        DrawDicePool(DmDice, ref _dmDiceMod, labelStyle);
        GUILayout.BeginHorizontal();
        GUILayout.Space(110);

        if (Choice("Only me", _dmDiceVis == VisDm, 120))
        {
            _dmDiceVis = VisDm;
        }

        if (Choice("Everyone", _dmDiceVis == VisAll, 120))
        {
            _dmDiceVis = VisAll;
        }

        GUILayout.Space(20);
        DrawDiceAdvantage(ref _dmDiceAdv);
        GUILayout.Space(20);

        if (GoButton("Roll dice", buttonStyle, 150))
        {
            SendDice("DM", (int[])DmDice.Clone(), _dmDiceMod, _dmDiceVis, _dmDiceAdv);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        // --- Favorites (below the Only me button) ---
        GUILayout.Space(10);
        GUILayout.Label("Favorites", _headStyle);

        if (Favorites().Count == 0)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(110);
            GUILayout.Label("none yet - click ☆ after a roll line to save it (up to 5)", labelStyle);
            GUILayout.EndHorizontal();
        }

        foreach (var f in Favorites().ToList())
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(110);
            GUILayout.Label(f.Text, _wrapStyle, GUILayout.Width(560));

            if (GoButton("Roll now", buttonStyle, 140))
            {
                RollFavorite(f, rollNow: true);
            }

            GUI.enabled = f.Spec.Vis != VisDm;

            if (GoButton("Send to players", buttonStyle, 200))
            {
                RollFavorite(f, rollNow: false);
            }

            GUI.enabled = true;

            if (GUILayout.Button("★", _starStyle, GUILayout.Width(36), GUILayout.Height(34)))
            {
                Favorites().Remove(f);
                SaveFavorites();
            }

            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        GUILayout.EndScrollView();
    }

    private static void DrawResults(GUIStyle labelStyle)
    {
        var request = Current;

        // Clear sits at a fixed spot, like the Dice roller's Clear (Pyrae 11-27).
        GUILayout.BeginHorizontal();
        GUILayout.Label("Results:", _headStyle, GUILayout.Width(110));
        GUILayout.Label(request == null ? "no roll yet" : request.Title + " - " + VisText(request.Spec.Vis), _wrapStyle, GUILayout.Width(488));

        if (request != null && GUILayout.Button("Clear", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(80), GUILayout.Height(30)))
        {
            SendClear();
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        if (request == null)
        {
            return;
        }

        if (request.Done)
        {
            // Pyrae 11-26: once everyone has rolled, one line each - "name - pass".
            foreach (var entry in request.Entries.Where(e => e.State == 1))
            {
                GUILayout.BeginHorizontal();
                GUILayout.Space(110);
                GUILayout.Label(entry.Name + " - " + (entry.Pass ? "pass" : "fail"), _headStyle);
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
            }

            return;
        }

        foreach (var entry in request.Entries.ToList())
        {
            var c = Find(entry.Guid);
            GUILayout.BeginHorizontal();
            GUILayout.Space(110);

            var status = entry.State switch
            {
                1 => $"{entry.Total} vs DC {request.Spec.Dc} - {(entry.Pass ? "pass" : "fail")}",
                2 => "skipped",
                _ => DmRollsFor(c) ? "waiting for you" : "waiting for " + PlayerName(c)
            };

            GUILayout.Label(entry.Name + " - " + status, labelStyle, GUILayout.Width(520));

            if (entry.State == 0)
            {
                if (DmRollsFor(c) && GUILayout.Button("Roll", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(80), GUILayout.Height(28)))
                {
                    SendRoll(entry);
                }

                if (GUILayout.Button("Skip", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(80), GUILayout.Height(28)))
                {
                    SendSkip(entry);
                }
            }

            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }
    }

    // Dice buttons (each click adds one), the pool, a modifier and Clear. Shared with the PC Menu.
    internal static void DrawDicePool(int[] counts, ref int modifier, GUIStyle labelStyle, float indent = 110f, float dieWidth = 70f)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Space(indent);

        for (var i = 0; i < DiceNames.Length; i++)
        {
            if (GUILayout.Button("+" + DiceNames[i], DmSpawnMenu.SmallButtonStyle, GUILayout.Width(dieWidth), GUILayout.Height(30)))
            {
                counts[i] = Mathf.Min(counts[i] + 1, 20);
            }
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        GUILayout.Space(indent);
        var pool = string.Join(" + ", Enumerable.Range(0, DiceNames.Length).Where(i => counts[i] > 0)
            .Select(i => counts[i].ToString(CultureInfo.InvariantCulture) + DiceNames[i]));
        GUILayout.Label("Dice: " + (pool.Length == 0 ? "none" : pool), labelStyle, GUILayout.Width(300));
        GUILayout.Label("Modifier", labelStyle, GUILayout.Width(80));

        if (GUILayout.Button("-", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(34), GUILayout.Height(30)))
        {
            modifier--;
        }

        GUILayout.Label(modifier.ToString("+0;-#;0", CultureInfo.InvariantCulture), labelStyle, GUILayout.Width(40));

        if (GUILayout.Button("+", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(34), GUILayout.Height(30)))
        {
            modifier++;
        }

        if (GUILayout.Button("Clear", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(80), GUILayout.Height(30)))
        {
            Array.Clear(counts, 0, counts.Length);
            modifier = 0;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
    }

    // Advantage / Normal / Disadvantage for plain dice - every die (Pyrae 11-27, v0.22.2). Shared with the PC Menu.
    internal static void DrawDiceAdvantage(ref int adv)
    {
        if (Choice("Advantage", adv > 0, 120))
        {
            adv = 1;
        }

        if (Choice("Normal", adv == 0, 100))
        {
            adv = 0;
        }

        if (Choice("Disadvantage", adv < 0, 140))
        {
            adv = -1;
        }
    }
}

// A secret roll on a PC that may not see it: the game's display handlers for checks and saves
// (log lines, the die, captions) do nothing while DmRolls.Hiding. Display only - the roll itself and
// everything it changes in the game still happen identically on every PC.
[HarmonyPatch]
internal static class DmRollsHideDisplayPatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        var names = new[]
        {
            "AbilityCheckRolled", "SaveRolled", "AdditionalAbilityCheckDieRolled", "AdditionalSaveDieRolled",
            "AdditionalDieRolled", "ReplacedAbilityScoreForSave", "BardicInspirationDieUsed",
            "BardicInspirationNegativeDieRolled", "BardicInspirationUninspired"
        };

        foreach (var type in new[] { typeof(GameConsole), typeof(CharacterLabel) })
        {
            foreach (var name in names)
            {
                var method = AccessTools.Method(type, name);

                if (method != null)
                {
                    yield return method;
                }
            }
        }
    }

    private static bool Prefix() => !DmRolls.Hiding;
}

// v0.22.1 (Pyrae 11-27): a DM save "against" something, on the game's own save features.
//   * Gnome Cunning is unlimited in the game's data (5e: only against magic) -> only with Magic on.
//   * Antitoxin is unlimited in the game's data (5e: only against poison) -> only with poison
//     (poison damage or the poisoned condition).
//   * "Magic, any school": the game's "against magic" features list all 8 schools; the save then
//     names one of them so they apply (features limited to one school need that school picked).
// Only while a DM save is being worked out - the game's own saves are untouched.
[HarmonyPatch(typeof(FeatureDefinitionSavingThrowAffinity), nameof(FeatureDefinitionSavingThrowAffinity.ComputeSavingThrowModifier))]
internal static class DmRollsSaveFeaturePatch
{
    private static bool Prefix(FeatureDefinitionSavingThrowAffinity __instance, string abilityType, ref string schoolOfMagic)
    {
        try
        {
            var spec = DmRolls.SaveSpec;

            if (!DmRolls.SaveActive || spec == null)
            {
                return true;
            }

            switch (__instance.Name)
            {
                case "SavingThrowAffinityGnomeCunning" when !spec.Magic:
                    return false;
                case "SavingThrowAffinityAntitoxin" when spec.Damage != "DamagePoison" && spec.Condition != "ConditionPoisoned":
                    return false;
            }

            if (spec.Magic && string.IsNullOrEmpty(spec.School))
            {
                foreach (var group in __instance.AffinityGroups)
                {
                    if (group.abilityScoreName == abilityType && group.restrictedSchools is { Count: >= 8 })
                    {
                        schoolOfMagic = group.restrictedSchools[0];
                        break;
                    }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Rolls", "save against something", ex);
            return true;
        }
    }
}

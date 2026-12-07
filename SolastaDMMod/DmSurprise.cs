using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// DM decides surprise when monsters start a fight on their own (Pyrae, 2026-11-07).
//
// The moment an aggressive monster sees an active party member, the game pauses on every PC and
// the DM picks: Nobody surprised / Party surprised / Monsters surprised / Let the game decide.
// The first three start the fight right there (so monsters don't walk up first); "Let the game
// decide" resumes and the game plays it out its own way. Unpausing during the choice = Let the
// game decide. Fights a player starts keep the game's own rules.
//
// Two ways in:
// When the choice appears every hostile monster stops where it is. The fight then starts with the
// spotter's own group (the game's rule; Pyrae 2026-11-07: "until I play more").
//
//   1. Spotted: the game works out who sees whom on each PC separately (not in lockstep), so only
//      the host watches, and it sends a synced "spotted" command so every PC pauses on the same tick.
//   2. Backstop: a monster's own "start the fight" action (which normally gives it a surprise
//      attack and initiative 99) runs in lockstep on every PC; we hold it there the same way.
// The DM's choice is a synced command; every PC then starts the same fight the same way.
internal static class DmSurprise
{
    internal enum Choice
    {
        LetGameDecide = 0,
        NobodySurprised = 1,
        PartySurprised = 2,
        MonstersSurprised = 3,
        NoFightWary = 4         // v0.24.7 (Pyrae 12-07): the group turns wary (Control's Wary) - no fight
    }

    // Pending choice (same on every PC)
    internal static bool Pending { get; private set; }
    private static ulong _monsterId, _heroId;
    private static bool _fromAction;            // held a monster's own start-the-fight action
    private static GameLocationCharacter _heldAttacker, _heldDefender;
    private static bool _heldSurprised;
    private static string _what = string.Empty;

    // After "Let the game decide": stop watching until that fight starts (or the map changes).
    private static bool _letGameDecide;

    // Our own fight starts must not be held.
    internal static bool OwnStart;

    // Host only
    private static float _spottedSentAt = -100f;
    private static bool _decisionSent;

    // ============================================================================================
    // Host: watch for a monster seeing the party (called every frame from DmOverlay.Update)
    // ============================================================================================

    internal static void Update()
    {
        var battle = ServiceRepository.GetService<IGameLocationBattleService>();

        if (battle is { IsBattleInProgress: true })
        {
            _letGameDecide = false;
            return;
        }

        if (!DmNetwork.IsMultiplayer || !DmNetwork.IsHost || Gui.GameLocation == null
            || Pending || _letGameDecide || DmPause.IsPaused || DmWipe.Pending
            || Time.realtimeSinceStartup - _spottedSentAt < 5f)
        {
            return;
        }

        var characters = ServiceRepository.GetService<IGameLocationCharacterService>();
        var players = ServiceRepository.GetService<IPlayerControllerService>();

        if (characters == null)
        {
            return;
        }

        foreach (var monster in characters.ValidCharacters)
        {
            // Any hostile, computer-controlled monster. (v0.11.0 also required the AI to have a
            // "start a fight" decision - goblins don't: they walk up and the attack starts the fight.)
            if (monster?.RulesetCharacter == null || monster.Side != RuleDefinitions.Side.Enemy
                || monster.RulesetCharacter.IsDeadOrDyingOrUnconscious
                || (players?.IsHumanControlled(monster) ?? false))
            {
                continue;
            }

            var hero = monster.PerceivedFoes.FirstOrDefault(c =>
                c?.RulesetCharacter != null
                && characters.PartyHasCharacter(c, checkGuest: true)
                && !DmSideline.IsSidelined(c.RulesetCharacter));

            if (hero == null)
            {
                continue;
            }

            _spottedSentAt = Time.realtimeSinceStartup;
            Main.Log($"Surprise: {monster.Name} sees {hero.Name} - asking the DM");
            DmNetwork.Send(DmNetwork.DmCommand.SurpriseSpotted, (long)monster.RulesetCharacter.Guid, (long)hero.RulesetCharacter.Guid);
            return;
        }
    }

    // ============================================================================================
    // Every PC: a choice becomes pending
    // ============================================================================================

    internal static IEnumerator SpottedAsync(long monsterId, long heroId)
    {
        var battle = ServiceRepository.GetService<IGameLocationBattleService>();

        if (Pending || DmWipe.Pending || battle is { IsBattleInProgress: true })
        {
            yield break;
        }

        var monster = Find((ulong)monsterId);
        var hero = Find((ulong)heroId);

        if (monster == null || hero == null)
        {
            Main.Log("Surprise: spotted message ignored (character not found)");
            yield break;
        }

        _fromAction = false;
        StartPending(monster, hero, $"{monster.Name} spotted {hero.Name}.");
    }

    // Backstop: a monster's own start-the-fight action (lockstep on every PC). Returns true to hold it.
    internal static bool OnGameStartsFight(GameLocationCharacter attacker, GameLocationCharacter defender, bool surprised, bool fromAction)
    {
        if (OwnStart || !DmNetwork.IsMultiplayer || !fromAction || attacker == null || defender == null)
        {
            return false;
        }

        // Only fights a monster starts; player-started fights keep the game's rules.
        var players = ServiceRepository.GetService<IPlayerControllerService>();

        if (attacker.Side != RuleDefinitions.Side.Enemy || (players?.IsHumanControlled(attacker) ?? false))
        {
            return false;
        }

        if (_letGameDecide)
        {
            _letGameDecide = false;
            return false;
        }

        if (Pending)
        {
            return true;
        }

        _fromAction = true;
        _heldAttacker = attacker;
        _heldDefender = defender;
        _heldSurprised = surprised;
        StartPending(attacker, defender,
            $"{attacker.Name} is attacking {defender.Name}" + (surprised ? " (the game says: party surprised)." : "."));
        return true;
    }

    private static void StartPending(GameLocationCharacter monster, GameLocationCharacter hero, string what)
    {
        Pending = true;
        _decisionSent = false;
        _monsterId = monster.RulesetCharacter.Guid;
        _heroId = hero.RulesetCharacter.Guid;
        _what = what;

        Main.Log("SURPRISE CHOICE: " + what + " Game paused.");
        DmPause.PauseFor("surprise choice");
        FreezeMonsters(_fromAction ? _heldAttacker : null);

        if (DmNetwork.IsHost)
        {
            DmSpawnMenu.OpenKeepTab();
        }
    }

    // Every hostile monster stops where it is (cuts runs short), the way the game halts a walking
    // NPC for a dialog. Runs on every PC at the same point, so they stay in sync. The monster whose
    // own attack is being held is left alone (its action is what we are holding).
    private static void FreezeMonsters(GameLocationCharacter skip)
    {
        var characters = ServiceRepository.GetService<IGameLocationCharacterService>();
        var actions = ServiceRepository.GetService<IGameLocationActionService>();
        var players = ServiceRepository.GetService<IPlayerControllerService>();

        if (characters == null || actions == null)
        {
            return;
        }

        foreach (var monster in characters.ValidCharacters.ToList())
        {
            if (monster == null || monster == skip || monster.RulesetCharacter == null
                || monster.Side != RuleDefinitions.Side.Enemy || (players?.IsHumanControlled(monster) ?? false))
            {
                continue;
            }

            try
            {
                actions.StopCharacterActions(monster, CharacterAction.InterruptionType.Abort);
            }
            catch (Exception ex)
            {
                Main.Log($"Surprise: could not stop {monster.Name}: {ex.Message}");
            }
        }
    }

    // ============================================================================================
    // DM side: the choice
    // ============================================================================================

    internal static void RequestChoice(Choice choice)
    {
        if (!DmNetwork.IsHost || !Pending || _decisionSent)
        {
            return;
        }

        _decisionSent = DmNetwork.Send(DmNetwork.DmCommand.SurpriseChoice, (int)choice);
    }

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        GUILayout.BeginVertical(GUI.skin.box);
        GUILayout.Label("MONSTERS SPOTTED - the game is paused. " + _what, labelStyle);
        GUILayout.Label("Pick who is surprised - the fight starts right away. \"Let the game decide\" (or unpausing) " +
                        "lets the game play it out its own way.", labelStyle);

        GUILayout.BeginHorizontal();
        GUI.enabled = !_decisionSent;

        if (GUILayout.Button("Nobody surprised", buttonStyle, GUILayout.Width(220), GUILayout.Height(40)))
        {
            RequestChoice(Choice.NobodySurprised);
        }

        if (GUILayout.Button("Party surprised", buttonStyle, GUILayout.Width(200), GUILayout.Height(40)))
        {
            RequestChoice(Choice.PartySurprised);
        }

        if (GUILayout.Button("Monsters surprised", buttonStyle, GUILayout.Width(230), GUILayout.Height(40)))
        {
            RequestChoice(Choice.MonstersSurprised);
        }

        GUILayout.Space(16);

        if (GUILayout.Button("Let the game decide", buttonStyle, GUILayout.Width(230), GUILayout.Height(40)))
        {
            RequestChoice(Choice.LetGameDecide);
        }

        GUILayout.Space(16);

        if (GUILayout.Button("No fight - make them wary", buttonStyle, GUILayout.Width(300), GUILayout.Height(40)))
        {
            RequestChoice(Choice.NoFightWary);
        }

        GUI.enabled = true;
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
        GUILayout.EndVertical();
    }

    // ============================================================================================
    // Every PC: apply the choice (same tick, same result)
    // ============================================================================================

    internal static IEnumerator ChoiceAsync(string sender, int choiceValue)
    {
        if (!Pending)
        {
            yield break;
        }

        try
        {
            Apply(sender, (Choice)choiceValue);
        }
        catch (Exception ex)
        {
            Main.Log("Surprise choice failed: " + ex);
        }
    }

    // Also used when the DM unpauses during the choice (= Let the game decide).
    internal static void Apply(string sender, Choice choice)
    {
        Pending = false;
        var startsFight = choice != Choice.LetGameDecide && choice != Choice.NoFightWary;

        // Starting the fight now: commands held during the pause (monsters walking up) are stale.
        DmPause.ResumeAfter("surprise choice", sendHeld: !startsFight);
        Main.Log($"SURPRISE: {sender} chose {choice}");

        var battle = ServiceRepository.GetService<IGameLocationBattleService>();

        if (choice == Choice.NoFightWary)
        {
            // Its own attack (if that's what was held) is dropped and stopped; then the whole group
            // turns wary the same way Control -> Release -> Wary does. "Make hostile" in Control's
            // Neutral groups starts the fight later.
            var spotter = Find(_monsterId);

            if (spotter != null)
            {
                try
                {
                    ServiceRepository.GetService<IGameLocationActionService>()?.StopCharacterActions(spotter, CharacterAction.InterruptionType.Abort);
                }
                catch (Exception ex)
                {
                    Main.Log($"Surprise: could not stop {spotter.Name}: {ex.Message}");
                }

                DmControl.MakeWary(sender, _monsterId);
            }

            if (DmNetwork.IsHost)
            {
                DmOverlay.Show("No fight - they're wary now (Control tab -> Make hostile to start the fight).");
            }

            Clear();
            return;
        }

        if (choice == Choice.LetGameDecide)
        {
            if (_fromAction)
            {
                StartFight(battle, () => battle.TriggerBattleStart(_heldAttacker, _heldDefender, _heldSurprised, fromAction: true));
            }
            else
            {
                _letGameDecide = true;
            }

            Clear();
            return;
        }

        var monster = Find(_monsterId);
        var hero = Find(_heroId) ?? FirstHero();

        if (monster == null || hero == null || battle == null)
        {
            Main.Log("Surprise: could not start the fight (character not found)");
            Clear();
            return;
        }

        // A monster's own surprise attack gave it initiative 99 - undo that.
        monster.ForceNextInitiativeRoll(-1);

        StartFight(battle, () =>
        {
            switch (choice)
            {
                case Choice.PartySurprised:
                    battle.TriggerBattleStart(monster, hero, surprised: true);
                    break;
                case Choice.MonstersSurprised:
                    battle.TriggerBattleStart(hero, monster, surprised: true);
                    break;
                default:
                    battle.TriggerBattleStart(hero, monster, surprised: false);
                    break;
            }
        });

        var text = choice switch
        {
            Choice.PartySurprised => "party surprised",
            Choice.MonstersSurprised => "monsters surprised",
            _ => "nobody surprised"
        };

        if (DmNetwork.IsHost)
        {
            DmOverlay.Show("Fight started - " + text + ".");
        }

        Clear();
    }

    private static void StartFight(IGameLocationBattleService battle, Action start)
    {
        if (battle == null || battle.IsBattleInProgress)
        {
            return;
        }

        OwnStart = true;

        try
        {
            start();
        }
        finally
        {
            OwnStart = false;
        }
    }

    // Leaving the map forgets everything.
    internal static void ResetLocal()
    {
        if (Pending)
        {
            Main.Log("Surprise choice reset (left the map).");
        }

        Pending = false;
        _letGameDecide = false;
        Clear();
    }

    private static void Clear()
    {
        _heldAttacker = null;
        _heldDefender = null;
        _fromAction = false;
        _what = string.Empty;
    }

    private static GameLocationCharacter Find(ulong guid)
    {
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();

        return service?.PartyCharacters.Concat(service.GuestCharacters).Concat(service.AllValidEntities)
            .FirstOrDefault(c => c?.RulesetCharacter != null && c.RulesetCharacter.Guid == guid);
    }

    private static GameLocationCharacter FirstHero()
    {
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();

        return service?.PartyCharacters.FirstOrDefault(c =>
            GameLocationCharacter.IsValidCharacter(c) && !DmSideline.IsSidelined(c.RulesetCharacter));
    }
}

// Backstop: holds a monster's own start-the-fight (see DmSurprise).
[HarmonyPatch(typeof(GameLocationBattleManager), nameof(GameLocationBattleManager.TriggerBattleStart))]
internal static class DmSurpriseHoldFightStartPatch
{
    private static bool Prefix(GameLocationBattleManager __instance, GameLocationCharacter attacker,
        GameLocationCharacter defender, bool surprised, bool fromAction)
    {
        try
        {
            if (__instance.IsBattleInProgress)
            {
                return true;
            }

            return !DmSurprise.OnGameStartsFight(attacker, defender, surprised, fromAction);
        }
        catch (Exception ex)
        {
            Main.Log("Surprise hold failed (letting the fight start): " + ex);
            return true;
        }
    }
}

// v0.24.8 (Pyrae 12-07): after "No fight - make them wary" the monster still made ONE attack outside
// combat (combat log 06:50: "LookTest Kobold attacks Grenn with Poisonous Spine") - its AI had already
// picked the attack while it was hostile. Outside combat, a computer-run monster that is NOT on the enemy
// side (wary / neutral) never attacks a party member: the attack does nothing and ends at once (so the
// AI isn't left waiting). If the party attacks a wary group, it turns hostile and fights back as before.
// Same on every PC (actions and sides are in lockstep).
[HarmonyPatch]
internal static class DmNoFightAttackGuardPatch
{
    private static void Prepare(System.Reflection.MethodBase original)
    {
        if (original != null)
        {
            Main.Log($"No fight guard: watching {original.DeclaringType?.Name}.{original.Name}");
        }
    }

    private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(CharacterActionAttack), "ExecuteImpl");
        yield return AccessTools.Method(typeof(CharacterActionCharge), "ExecuteImpl");
    }

    // v0.24.10: must run BEFORE Unfinished Business's prefix - UB replaces CharacterActionAttack.ExecuteImpl
    // with its own copy (its prefix returns false), and a prefix after that never runs (v0.24.8/9 tests:
    // no guard log line at all).
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(CharacterAction __instance, ref IEnumerator __result)
    {
        try
        {
            var attacker = __instance.ActingCharacter;
            var battle = ServiceRepository.GetService<IGameLocationBattleService>();

            if (attacker?.RulesetCharacter == null || battle == null || battle.IsBattleInProgress
                || (ServiceRepository.GetService<IPlayerControllerService>()?.IsHumanControlled(attacker) ?? false))
            {
                return true;
            }

            var characters = ServiceRepository.GetService<IGameLocationCharacterService>();
            var targets = __instance.ActionParams?.TargetCharacters;

            if (targets == null || !targets.Any(t => t != null && characters.PartyHasCharacter(t, checkGuest: true)))
            {
                return true;
            }

            // v0.24.9: not only by side (v0.24.8 used the side alone and the attack still went
            // through, with no log line) - also the wary mark and the neutral faction, unless the
            // party attacked them.
            var faction = attacker.RulesetCharacter.CurrentFaction?.Name ?? "none";
            var wary = DmControl.IsWary(attacker);
            var peaceful = !attacker.IsAggressedByPlayers
                           && (attacker.Side != RuleDefinitions.Side.Enemy || wary || faction == "NeutralMonsters");
            var what = $"{attacker.Name} (side {attacker.Side}, faction {faction}, wary {wary}, attacked by party {attacker.IsAggressedByPlayers}, "
                       + $"battle starting {battle.BattleWillStartSoon}) attacks {string.Join(", ", targets.Where(t => t != null).Select(t => t.Name))} outside combat";

            if (!peaceful)
            {
                Main.Log("Attack outside combat allowed: " + what);
                return true;
            }

            Main.Log("No fight: " + what + " - stopped.");
            __result = Nothing();
            return false;
        }
        catch (Exception ex)
        {
            Main.Log("No fight guard failed (attack allowed): " + ex.Message);
            return true;
        }
    }

    private static IEnumerator Nothing()
    {
        yield break;
    }
}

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
        MonstersSurprised = 3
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

    internal static IEnumerator SpottedAsync(string sender, long monsterId, long heroId)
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

        var frozen = 0;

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
                frozen++;
            }
            catch (Exception ex)
            {
                Main.Log($"Surprise: could not stop {monster.Name}: {ex.Message}");
            }
        }

        Main.Log($"Surprise: {frozen} monster(s) stopped in place");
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
        var startsFight = choice != Choice.LetGameDecide;

        // Starting the fight now: commands held during the pause (monsters walking up) are stale.
        DmPause.ResumeAfter("surprise choice", sendHeld: !startsFight);
        Main.Log($"SURPRISE: {sender} chose {choice}");

        var battle = ServiceRepository.GetService<IGameLocationBattleService>();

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

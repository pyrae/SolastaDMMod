using System;
using System.Collections;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// Party wipe: instead of jumping to the defeat screen, the game pauses right there on the map and
// the DM decides what happens.
//
// Every way the game can end in defeat (everyone down in combat, a hero dead with nobody able to
// revive them, a scripted defeat from a map gadget, the revive screen running out of options)
// goes through one call: GameLocation.FiniteStateMachine.RequestStateChange(LocationState_Defeat).
// We hold that call. It happens on every PC at the same point in the game (lockstep), so every PC
// holds it and pauses together.
//
// Then the DM, in the DM menu (opens by itself on the host):
//   * Continue (party rescued): resumes the game. If the party is still wiped, the game notices
//     again and it pauses again.
//   * Game over: lets the held defeat through -> the normal defeat screen on every PC.
//   * Unpausing with Ctrl+Shift+H during a wipe also means Game over (Pyrae, 2026-11-06).
// Both are synced DM commands, so they run on the same tick everywhere.
internal static class DmWipe
{
    private static bool _allowDefeat;
    private static object[] _defeatParameters;
    private static bool _decisionSent;

    internal static bool Pending { get; private set; }

    private static int _deadAtLastNotice = -1;

    private static int DeadCount()
    {
        var party = ServiceRepository.GetService<IGameLocationCharacterService>()?.PartyCharacters;
        var n = 0;

        if (party != null)
        {
            foreach (var c in party)
            {
                if (c?.RulesetCharacter is { IsDead: true })
                {
                    n++;
                }
            }
        }

        return n;
    }

    private static bool SomeoneStillStanding(out string names)
    {
        names = string.Empty;
        var party = ServiceRepository.GetService<IGameLocationCharacterService>()?.PartyCharacters;

        if (party == null)
        {
            return false;
        }

        foreach (var c in party)
        {
            if (c?.RulesetCharacter != null && !c.RulesetCharacter.IsDeadOrDyingOrUnconscious)
            {
                names += (names.Length > 0 ? ", " : string.Empty) + c.Name;
            }
        }

        return names.Length > 0;
    }

    // --- Every PC: called by the patch below when the game asks for the defeat screen ---------

    // Returns true to let the defeat through, false to hold it.
    internal static bool OnDefeatRequested(object[] parameters)
    {
        if (_allowDefeat || !DmNetwork.IsMultiplayer)
        {
            return true;
        }

        // Already holding one. In combat the game re-checks every frame, so this repeats - ignore.
        if (Pending)
        {
            return false;
        }

        // Solasta also ends the game when ONE hero dies and nobody can revive them. Pyrae
        // (2026-11-08): only the whole party down is a wipe. While anyone in the party is still
        // conscious, drop the defeat (the dead hero stays dead; the DM can raise them with a DM
        // spell). Scripted defeats (map gadgets, with a message) still count. Party state is the
        // same on every PC (lockstep), so every PC decides the same.
        var scriptedDefeat = parameters is { Length: > 0 } && parameters[0] is string msg && !string.IsNullOrEmpty(msg);

        if (!scriptedDefeat && SomeoneStillStanding(out var standing))
        {
            // The game asks again every frame in combat: tell the DM once per new death.
            var dead = DeadCount();

            if (dead != _deadAtLastNotice)
            {
                _deadAtLastNotice = dead;
                Main.Log($"Defeat dropped - not a party wipe ({standing} still standing)");

                if (DmNetwork.IsHost)
                {
                    DmOverlay.Show("A hero died - not a party wipe, the others are still standing. (Raise them with a DM spell if you like.)");
                }
            }

            return false;
        }

        _deadAtLastNotice = -1;

        Pending = true;
        _decisionSent = false;
        _defeatParameters = parameters ?? Array.Empty<object>();

        var scripted = parameters is { Length: > 0 } && parameters[0] is string text && !string.IsNullOrEmpty(text)
            ? $" (scripted defeat, message '{text}')"
            : string.Empty;

        Main.Log("PARTY WIPE: defeat held, game paused" + scripted);
        DmPause.PauseForWipe();
        DmOverlay.Show("Party wipe! The DM is deciding what happens.");

        if (DmNetwork.IsHost)
        {
            DmSpawnMenu.OpenOnTab(1);
        }

        return false;
    }

    // --- DM side ---------------------------------------------------------------------------

    internal static void RequestDecision(bool gameOver)
    {
        if (!DmNetwork.IsHost || !Pending || _decisionSent)
        {
            return;
        }

        _decisionSent = DmNetwork.Send(DmNetwork.DmCommand.WipeDecision, gameOver);
    }

    // --- Every PC: runs at the scheduled tick ---------------------------------------------------

    internal static IEnumerator DecideAsync(string sender, bool gameOver)
    {
        if (!Pending)
        {
            Main.Log($"Wipe decision from {sender} ignored: no party wipe pending.");
            yield break;
        }

        if (gameOver)
        {
            GameOver(sender);
        }
        else
        {
            Pending = false;
            Main.Log($"PARTY WIPE: {sender} chose Continue - game resumed.");
            DmOverlay.Show("The DM rescued the party - game resumed.");
            DmPause.ResumeAfterWipe(sendHeld: true);
        }
    }

    // Also used when the DM unpauses during a wipe (see DmPause.SetPausedAsync).
    internal static void GameOver(string sender)
    {
        Pending = false;
        Main.Log($"PARTY WIPE: {sender} chose Game over - showing the defeat screen.");
        DmPause.ResumeAfterWipe(sendHeld: false);

        _allowDefeat = true;

        try
        {
            ServiceRepository.GetService<IGameLocationService>()?.GameLocation?.FiniteStateMachine?
                .RequestStateChange(typeof(LocationState_Defeat), _defeatParameters ?? Array.Empty<object>());
        }
        finally
        {
            _allowDefeat = false;
            _defeatParameters = null;
        }
    }

    // Leaving the map (loading a save, quitting) forgets any wipe.
    internal static void ResetLocal()
    {
        if (!Pending)
        {
            return;
        }

        Main.Log("Party wipe reset (left the map).");
        Pending = false;
        _defeatParameters = null;
    }

    // --- DM menu panel (shown at the top of the menu while a wipe is pending) -----------------

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        GUILayout.BeginVertical(GUI.skin.box);
        GUILayout.Label("PARTY WIPE - the game is paused.", labelStyle);
        GUILayout.Label("Rescue the party if you can, then press Continue. Game over shows the normal " +
                        "defeat screen. Unpausing (Ctrl+Shift+H) also means Game over.", labelStyle);

        GUILayout.BeginHorizontal();
        GUI.enabled = !_decisionSent;

        if (GUILayout.Button("Continue (party rescued)", buttonStyle, GUILayout.Width(320), GUILayout.Height(40)))
        {
            RequestDecision(gameOver: false);
        }

        GUILayout.Space(16);

        if (GUILayout.Button("Game over", buttonStyle, GUILayout.Width(200), GUILayout.Height(40)))
        {
            RequestDecision(gameOver: true);
        }

        GUI.enabled = true;
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
        GUILayout.EndVertical();
    }
}

// Holds the game's request for the defeat screen (see DmWipe).
[HarmonyPatch(typeof(FiniteStateMachine), nameof(FiniteStateMachine.RequestStateChange), typeof(Type), typeof(object[]))]
internal static class DmWipeHoldDefeatPatch
{
    private static bool Prefix(Type type, object[] parameters)
    {
        if (type != typeof(LocationState_Defeat))
        {
            return true;
        }

        try
        {
            return DmWipe.OnDefeatRequested(parameters);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Party wipe", "holding the defeat (letting it through)", ex);
            return true;
        }
    }
}

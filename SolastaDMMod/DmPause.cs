using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace SolastaDMMod;

// DM pause: the current action finishes, then nobody (players or monsters) can start anything
// new until the DM unpauses.
//
// How it works:
//   * Players' map clicks (move, attack, target, select) are thrown away at the mouse level while
//     paused, before the game turns them into a command. Nothing half-starts, so no cursor or
//     screen is left waiting. (v0.5.0 instead held commands and replayed them on unpause; the game
//     re-uses the click's command object and keeps updating it as the mouse moves, so a held move
//     went wherever the mouse was at unpause time - Pyrae's bug.)
//   * Every command still leaves a PC through a handful of NetworkingManager methods. While paused:
//       - Player commands with nothing waiting on them (End Turn key/button, weapon swap, simple
//         moves) are thrown away, with a notice.
//       - Player commands that something IS waiting on (a map script or menu that waits for the
//         action's result) are held and sent on unpause, because throwing them away could leave
//         that script or screen waiting forever. These are rare and are built fresh, not from
//         the mouse, so the v0.5.0 bug doesn't apply to them.
//       - Monster AI decisions (sent by the host) are held and sent on unpause; the monster simply
//         waits. Monster AI runs on every PC but waits for the host to "commit" each decision.
//       - Reaction answers are not blocked: a reaction prompt is part of an action already in
//         progress, and that action must be allowed to finish.
//   * Nothing is frozen and the game clock keeps ticking, so the network stays healthy and the
//     unpause command can still arrive. Actions already sent before the pause finish normally.
//   * Blocking only affects whether a command is SENT, never how it runs, so PCs can't desync.
//
// The pause itself is a synced DM command (host only), so it starts on the same tick everywhere.
internal static class DmPause
{
    // Player commands: thrown away while paused (or held, if something waits on their result).
    internal static readonly string[] PlayerCommands =
    {
        "ExecuteActionChain",
        "ExecuteAction",
        "ExecuteInstantSingleAction",
        "MoveCharacter",
        "EndTurn",
        "SwitchWeaponConfiguration"
    };

    // Monster AI commands (sent by the host): held while paused, sent on unpause.
    internal static readonly string[] MonsterCommands =
    {
        "CommitDecision",
        "SignalSelectedLegendaryAction"
    };

    internal static IEnumerable<string> AllBlockedCommands => PlayerCommands.Concat(MonsterCommands);

    private static readonly Queue<(string Name, Action Send)> Held = new();
    private static bool _sendingHeld;

    internal static bool IsPaused { get; private set; }

    // --- DM side ------------------------------------------------------------

    internal static void RequestToggle()
    {
        // Practice mode (single player, v0.26.0): pause works in multiplayer only - in single player
        // the game's commands don't pass through the NetworkingManager methods held below.
        if (!DmNetwork.IsMultiplayer)
        {
            DmOverlay.Show("DM pause works in multiplayer only (not in practice mode).");
            return;
        }

        if (!DmNetwork.IsHost)
        {
            DmOverlay.Show("DM pause: only the host (DM) can pause.");
            return;
        }

        DmNetwork.Send(DmNetwork.DmCommand.SetPause, !IsPaused);
    }

    // --- Every PC: runs at the scheduled tick ------------------------------

    internal static IEnumerator SetPausedAsync(string sender, bool paused)
    {
        // Unpausing during a party wipe means Game over (Pyrae, 2026-11-06).
        // Unpausing during a surprise choice means "Let the game decide".
        if (!paused && DmSurprise.Pending)
        {
            Main.Log($"{sender} unpaused during a surprise choice - the game decides");
            DmSurprise.Apply(sender, DmSurprise.Choice.LetGameDecide);
            yield break;
        }

        if (!paused && DmWipe.Pending)
        {
            Main.Log($"{sender} unpaused during a party wipe - treated as Game over");
            DmWipe.GameOver(sender);
            yield break;
        }

        IsPaused = paused;
        DmCues.CueText = null;        // a button pause / unpause ends any DM-cue banner (v0.23.0)
        DmCues.PlayerBanner = null;

        if (paused)
        {
            Main.Log($"PAUSED by {sender}");
        }
        else
        {
            Main.Log($"RESUMED by {sender}; sending {Held.Count} held command(s)");
            SendHeld();
        }

        yield break;
    }

    // Surprise choice (DmSurprise): every PC reaches it on the same tick, so each pauses itself.
    internal static void PauseFor(string reason)
    {
        IsPaused = true;
        Main.Log($"PAUSED ({reason})");
    }

    internal static void ResumeAfter(string reason, bool sendHeld)
    {
        IsPaused = false;
        Main.Log($"RESUMED after {reason}; {(sendHeld ? "sending" : "dropping")} {Held.Count} held command(s)");

        if (sendHeld)
        {
            SendHeld();
        }
        else
        {
            Held.Clear();
        }
    }

    // Party wipe (DmWipe): pause on this PC right away. Every PC reaches the wipe at the same
    // point in the game, so they all pause together without a network message.
    internal static void PauseForWipe()
    {
        IsPaused = true;
        Main.Log("PAUSED (party wipe)");
    }

    // Party wipe decided: Continue sends the held commands; Game over drops them.
    internal static void ResumeAfterWipe(bool sendHeld)
    {
        IsPaused = false;
        Main.Log($"RESUMED after party wipe; {(sendHeld ? "sending" : "dropping")} {Held.Count} held command(s)");

        if (sendHeld)
        {
            SendHeld();
        }
        else
        {
            Held.Clear();
        }
    }

    // Called when leaving a map: held commands belong to the old map, so drop them.
    internal static void ResetLocal()
    {
        if (!IsPaused && Held.Count == 0)
        {
            return;
        }

        Main.Log($"Pause reset (left the map); dropped {Held.Count} held command(s)");
        IsPaused = false;
        Held.Clear();
    }

    // --- Mouse level ---------------------------------------------------------

    // Returns true if a click on the map must be ignored.
    internal static bool ShouldIgnoreClick(Cursor cursor)
    {
        if (!IsPaused || cursor is not CursorLocation)
        {
            return false;
        }

        DmOverlay.Show("Paused by the DM - click ignored. Try again after the game resumes.");
        return true;
    }

    // --- Command level -------------------------------------------------------

    // Decides what to do with a command about to be sent. Returns true if it must NOT be sent now.
    internal static bool TryBlock(string name, object[] args, Action send)
    {
        if (!IsPaused || _sendingHeld)
        {
            return false;
        }

        if (MonsterCommands.Contains(name))
        {
            Held.Enqueue((name, send));
            return true;
        }

        // End Turn: the button hides the hero's action panel as it sends this, so throwing it away
        // left the hero stuck with no panel (Pyrae, 2026-11-07). The button is now blocked while paused
        // (patch below); if one still gets here, hold it and end the turn on unpause.
        if (name == "EndTurn")
        {
            Held.Enqueue((name, send));
            DmOverlay.Show("Paused by the DM - the turn will end when the game resumes.");
            return true;
        }

        // Something is waiting for this action's result (a callback was passed): hold it.
        if (args.Any(arg => arg is Delegate))
        {
            Held.Enqueue((name, send));
            DmOverlay.Show("Paused by the DM - that will happen when the game resumes.");
            return true;
        }

        DmOverlay.Show("Paused by the DM - that action was ignored. Try again after the game resumes.");
        return true;
    }

    private static void SendHeld()
    {
        _sendingHeld = true;

        try
        {
            while (Held.Count > 0)
            {
                var (name, send) = Held.Dequeue();

                try
                {
                    send();
                }
                catch (Exception ex)
                {
                    Main.Log($"Could not send held '{name}': {ex}");
                }
            }
        }
        finally
        {
            _sendingHeld = false;
        }
    }
}

// (Map clicks are routed through DmInput.cs, which calls ShouldIgnoreClick.)

// Harmony patch: runs before each blocked NetworkingManager method. If paused, the call is
// thrown away or saved and replayed on unpause (see DmPause.TryBlock).
[HarmonyPatch]
internal static class DmPauseBlockCommandsPatch
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        DmPause.AllBlockedCommands
            .Select(name => AccessTools.Method(typeof(NetworkingManager), name))
            .Where(method => method != null);

    // v0.30.0: before Finishing Business, which would open its "every player approves" vote for a ritual
    // or another long cast while the game is paused.
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(NetworkingManager __instance, MethodBase __originalMethod, object[] __args)
    {
        try
        {
            var args = (object[])__args.Clone();
            var blocked = DmPause.TryBlock(__originalMethod.Name, args, () => __originalMethod.Invoke(__instance, args));

            // false = skip the original (don't send now); true = send as normal.
            return !blocked;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Pause", "holding a command", ex);
            return true;
        }
    }
}

// Outside combat, monster AI is not sent as commands: every PC runs it itself, in lockstep, each
// game step (AiLocationManager). So the command hold above never stopped patrols or monsters
// walking up (Pyrae's v0.11.1 test: goblins moved and attacked during the surprise choice).
// While paused and not in combat, skip that AI step on every PC. Pauses start and end on the same
// game tick everywhere, so every PC skips the same steps. Actions already under way still finish.
// In combat nothing changes (monster turns are held as before).
[HarmonyPatch(typeof(AiLocationManager), "UpdateImpl")]
internal static class DmPauseFreezeExplorationAiPatch
{
    private static bool Prefix()
    {
        if (!DmPause.IsPaused)
        {
            return true;
        }

        var battle = ServiceRepository.GetService<IGameLocationBattleService>();
        return battle is { IsBattleInProgress: true };
    }
}

// End Turn button / hotkey while paused: do nothing (the panel stays, try again after unpausing).
// The game hides the action panel in the same click that sends End Turn, so the click must be
// stopped before that, not at the command.
[HarmonyPatch(typeof(CharacterControlPanelBattle), nameof(CharacterControlPanelBattle.OnEndTurnCb))]
internal static class DmPauseBlockEndTurnButtonPatch
{
    private static bool Prefix()
    {
        if (!DmPause.IsPaused)
        {
            return true;
        }

        DmOverlay.Show("Paused by the DM - End Turn ignored. Try again after the game resumes.");
        return false;
    }
}

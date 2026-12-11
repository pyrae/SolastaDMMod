using System;
using System.Collections;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;

namespace SolastaDMMod;

// Sends and receives DM commands so every PC runs them on the same game tick.
//
// How it works (same pattern the game uses for its own commands):
//   1. The sender reads the game's CommandTick (a game tick a little in the future).
//   2. It broadcasts a Photon event with that tick. Photon's server relays it to
//      every PC, including the sender.
//   3. Each PC receives it and queues the command with NetworkingManager.AddDelayedCommand,
//      so the game runs it at exactly that tick, in order with all other commands.
//
// Message layout: [0] command id, [1] tick, [2] sender name, [3...] command-specific values.
internal sealed class DmNetwork : IOnEventCallback
{
    // Photon event number for our messages. The game uses 10; Photon reserves 200+.
    internal const byte DmEventCode = 77;

    internal enum DmCommand
    {
        // 1 was Ping (a network test from the start of the project; removed v0.20.3) - not reused.
        SpawnMonster = 2,
        SetPause = 3,
        SetSidelined = 4,
        WipeDecision = 5,
        CastSpell = 6,
        TeleportCharacters = 7,
        DisplaySettings = 8,
        SurpriseSpotted = 9,
        SurpriseChoice = 10,
        ControlTake = 11,
        ControlReactions = 12,
        ControlRelease = 13,
        ItemGive = 14,
        ItemTake = 15,
        Coins = 16,
        EndTurn = 17,
        SkipTurn = 18,
        InitiativeMove = 19,
        SetHidden = 20,
        ResetFog = 21,
        CastTrap = 22,
        CastAs = 23,
        TravelHold = 24,
        TravelFight = 25,
        TravelCancel = 26,
        Vote = 27,
        RollRequest = 28,   // v0.22.0 rolls for the player characters (DmRolls)
        RollCheck = 29,
        RollSkip = 30,
        RollDice = 31,
        RollClear = 32,
        TimeSkip = 33,      // v0.23.0 advance time (DmTime)
        CueBanner = 34,     // v0.23.0 players' banner text for a DM-cue pause (DmCues) - display only
        NoteAdd = 35,       // v0.24.0 map notes (DmNotes) - applied on arrival, same order on every PC
        NoteEdit = 36,
        NoteDelete = 37,
        LookLive = 38,      // v0.24.3 Looks panel: one monster's live look - display only, applied on arrival
        LookSave = 39,      // v0.24.3 Looks panel: make a saved monster (+ swap) - game state, on a tick
        LookEdit = 40,      // v0.25.0 Edit Spawn: change a saved monster (+ replace copies on the map) - on a tick
        RollFavorites = 41, // v0.26.2 Rolls favorites kept in the save (DmRolls) - applied on arrival
        RollNever = 42      // v0.26.3 Rolls "never rolls" heroes kept in the save (DmRolls) - applied on arrival
    }

    private static readonly DmNetwork Instance = new();
    private static bool _registered;

    internal static void Register()
    {
        if (_registered)
        {
            return;
        }

        PhotonNetwork.AddCallbackTarget(Instance);
        _registered = true;
    }

    internal static NetworkingManager Net =>
        ServiceRepository.GetService<INetworkingService>() as NetworkingManager;

    internal static bool IsMultiplayer => Net is { IsMultiplayerGame: true };

    // The DM's PC: the original host. If the DM leaves, the new Photon master is NOT the DM (DmSession).
    internal static bool IsHost => DmSession.IsDmPc;

    // Practice mode (v0.26.0, Pyrae 2026-12-11): single player is the game's own offline room
    // (Photon offline mode, one player; NetworkingManager.CreateOfflineRoomIfNeeded). The DM's tools
    // then work on this PC alone, so a DM can learn them - or set up the players' heroes before a
    // multiplayer game - without a second player. Commands still go through Send below: offline,
    // Photon hands the event straight back to this PC, and the game's tick keeps running, so they
    // run the same way as in multiplayer. Pause, the auto-pause on DM cues and the party-wipe hold
    // stay multiplayer only (in single player the game's commands don't pass through the
    // NetworkingManager methods the pause holds). If every player leaves a multiplayer game, the
    // game itself drops to single player (offline), and practice mode follows.
    internal static bool IsPractice => Net != null && PhotonNetwork.OfflineMode && PhotonNetwork.InRoom;

    // The DM's tools are on: multiplayer (full DM mode) or single player (practice mode).
    internal static bool DmTools => IsMultiplayer || IsPractice;

    // --- Sending ---------------------------------------------------------

    // Broadcasts a command to every PC (including this one). Returns false if not sent.
    internal static bool Send(DmCommand command, params object[] args)
    {
        var net = Net;

        if (net == null || !(net.IsMultiplayerGame || IsPractice))
        {
            DmOverlay.Show($"DM {command}: not in a game, nothing sent.");
            return false;
        }

        var tick = net.CommandTick;
        var sender = PhotonNetwork.LocalPlayer?.NickName;

        if (string.IsNullOrEmpty(sender))
        {
            sender = "DM";   // single player (practice mode) has no player name
        }
        var content = new object[3 + args.Length];

        content[0] = (int)command;
        content[1] = tick;
        content[2] = sender;
        Array.Copy(args, 0, content, 3, args.Length);

        PhotonNetwork.RaiseEvent(
            DmEventCode,
            content,
            new RaiseEventOptions { Receivers = ReceiverGroup.All },
            SendOptions.SendReliable);

        return true;
    }

    // --- Receiving -------------------------------------------------------

    public void OnEvent(EventData photonEvent)
    {
        if (photonEvent.Code != DmEventCode)
        {
            return;
        }

        var command = (DmCommand)0;

        try
        {
            var data = (object[])photonEvent.CustomData;
            command = (DmCommand)(int)data[0];
            var tick = (long)data[1];
            var sender = (string)data[2];
            var net = Net;

            if (net == null)
            {
                Main.Log("Received DM event but NetworkingManager is missing; ignored.");
                return;
            }


            // Display settings only change how messages look - applied at once, not on a game tick.
            if (command == DmCommand.DisplaySettings)
            {
                DmSettings.OnReceived((float[])data[3], (bool)data[4]);
                return;
            }

            // DM-cue pause banner text for players (v0.23.0): display only - applied at once.
            if (command == DmCommand.CueBanner)
            {
                DmCues.OnBanner((string)data[3]);
                return;
            }

            // Map notes (v0.24.0): change only the notes variable - applied on arrival, from any PC.
            if (command == DmCommand.NoteAdd)
            {
                DmNotes.OnAdd(sender, (string)data[3], (string)data[4], (int[])data[5], (long)data[6], (string)data[7], (int)data[8], (string)data[9],
                    data.Length > 10 ? data[10] as int[] : null, data.Length > 11 ? data[11] as float[] : null);
                return;
            }

            if (command == DmCommand.NoteEdit)
            {
                DmNotes.OnEdit(sender, (string)data[3], (string)data[4], (int)data[5]);
                return;
            }

            if (command == DmCommand.NoteDelete)
            {
                DmNotes.OnDelete(sender, (string)data[3]);
                return;
            }

            // Rolls favorites (v0.26.2): the DM's list, stored in the save's variable - applied on arrival.
            if (command == DmCommand.RollFavorites)
            {
                DmRolls.OnFavorites((string)data[3]);
                return;
            }

            if (command == DmCommand.RollNever)
            {
                DmRolls.OnNever((string)data[3]);
                return;
            }

            if (command == DmCommand.LookLive)
            {
                DmLooksLive.OnSet(sender, (string)data[3], (string)data[4]);
                return;
            }

            // Players' votes (v0.21.1) change nothing in the game - counted at once, from any PC.
            if (command == DmCommand.Vote)
            {
                DmVote.OnReceived(photonEvent.Sender, (string)data[3], (string)data[4]);
                return;
            }

            IEnumerator work = command switch
            {
                DmCommand.SpawnMonster => DmSpawn.SpawnAsync(
                    sender, (string)data[3], (int[])data[4], (long)data[5],
                    (DmSpawn.SurpriseMode)(int)data[6], (int)data[7], (bool)data[8], data.Length > 9 && (bool)data[9]),
                DmCommand.SetPause => DmPause.SetPausedAsync(sender, (bool)data[3]),
                DmCommand.SetSidelined => DmSideline.SetAsync(sender, (long)data[3], (bool)data[4]),
                DmCommand.WipeDecision => DmWipe.DecideAsync(sender, (bool)data[3]),
                DmCommand.CastSpell => DmSpellTool.CastAsync(sender, (string)data[3], (int)data[4], (int)data[5],
                    (bool)data[6], (int)data[7], (string[])data[8], (float[])data[9]),
                DmCommand.TeleportCharacters => DmTeleport.TeleportAsync(sender, (string[])data[3], (int[])data[4], (int)data[5],
                    data.Length > 6 && (bool)data[6]),
                DmCommand.SurpriseSpotted => DmSurprise.SpottedAsync((long)data[3], (long)data[4]),
                DmCommand.SurpriseChoice => DmSurprise.ChoiceAsync(sender, (int)data[3]),
                DmCommand.ControlTake => DmControl.TakeAsync(sender, (string[])data[3]),
                DmCommand.ControlReactions => DmControl.ReactionsAsync((string)data[3], (bool)data[4]),
                DmCommand.ControlRelease => DmControl.ReleaseAsync(sender, (string)data[3], (int)data[4], (int)data[5], (int)data[6]),
                DmCommand.ItemGive => DmItems.GiveAsync(sender, (string)data[3], (int)data[4], (bool)data[5], (string)data[6], (int[])data[7]),
                DmCommand.ItemTake => DmItems.TakeAsync(sender, (string)data[3], (string)data[4], (int)data[5], (int)data[6], (string)data[7], (int[])data[8]),
                DmCommand.Coins => DmItems.CoinsAsync(sender, (int[])data[3], (bool)data[4]),
                DmCommand.EndTurn => DmTurns.EndTurnAsync(sender, (string)data[3]),
                DmCommand.SkipTurn => DmTurns.SkipTurnAsync(sender, (string)data[3], (bool)data[4]),
                DmCommand.InitiativeMove => DmTurns.MoveAsync(sender, (string)data[3], (int)data[4]),
                DmCommand.SetHidden => DmHide.SetHiddenAsync(sender, (string)data[3], (bool)data[4]),
                DmCommand.ResetFog => DmFogReset.ResetAsync(sender),
                DmCommand.CastTrap => DmTraps.FireAsync(sender, (string)data[3], (int)data[4], (int)data[5], (string[])data[6], (int[])data[7]),
                DmCommand.CastAs => DmCastAs.CastAsync(sender, (string)data[3], (string)data[4], (int)data[5], (int)data[6], (int)data[7],
                    (string[])data[8], (int[])data[9]),
                DmCommand.TravelHold => DmTravel.HoldAsync(sender),
                DmCommand.TravelFight => DmTravel.FightAsync(sender, (int)data[3], (string)data[4], (string[])data[5], (int[])data[6],
                    (string)data[7], (int)data[8]),
                DmCommand.TravelCancel => DmTravel.CancelAsync(sender),
                DmCommand.RollRequest => DmRolls.RequestAsync(sender, (int)data[3], new DmRolls.Spec
                {
                    Save = (bool)data[4], Ability = (string)data[5], Proficiency = (string)data[6], Dc = (int)data[7], Adv = (int)data[8],
                    Vis = (int)data[9], Magic = data.Length > 12 && (bool)data[12], School = data.Length > 13 ? (string)data[13] : string.Empty,
                    Condition = data.Length > 14 ? (string)data[14] : string.Empty, Damage = data.Length > 15 ? (string)data[15] : string.Empty
                }, (string[])data[10], (bool)data[11]),
                DmCommand.RollCheck => DmRolls.CheckAsync(sender, (int)data[3], (string)data[4]),
                DmCommand.RollSkip => DmRolls.SkipAsync(sender, (int)data[3], (string)data[4]),
                DmCommand.RollDice => DmRolls.DiceAsync(sender, (string)data[3], (int[])data[4], (int)data[5], (int)data[6], data.Length > 7 ? (int)data[7] : 0),
                DmCommand.RollClear => DmRolls.ClearAsync(sender, (int)data[3]),
                DmCommand.TimeSkip => DmTime.SkipAsync(sender, (int)data[3]),
                DmCommand.LookEdit => DmLooksPanel.EditAsync(sender, (string)data[3], (string)data[4], (long)data[5], (bool)data[6]),
                DmCommand.LookSave => DmLooksPanel.SaveAsync(sender, (string)data[3], (string)data[4], (string)data[5], (long)data[6], (bool)data[7]),
                _ => null
            };

            if (work == null)
            {
                Main.Log($"Unknown DM command {command}; ignored.");
                return;
            }

            net.AddDelayedCommand(work, tick);
        }
        catch (Exception ex)
        {
            Main.Log($"Error handling DM command {command}: " + ex);
        }
    }
}

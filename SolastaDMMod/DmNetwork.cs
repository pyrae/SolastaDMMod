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
internal sealed class DmNetwork : IOnEventCallback
{
    // Photon event number for our messages. The game uses 10; Photon reserves 200+.
    internal const byte DmEventCode = 77;

    internal enum DmCommand
    {
        Ping = 1
    }

    private static readonly DmNetwork Instance = new();
    private static bool _registered;
    private static int _pingCounter;

    internal static void Register()
    {
        if (_registered)
        {
            return;
        }

        PhotonNetwork.AddCallbackTarget(Instance);
        _registered = true;
    }

    private static NetworkingManager Net =>
        ServiceRepository.GetService<INetworkingService>() as NetworkingManager;

    // --- Sending ---------------------------------------------------------

    internal static void SendPing()
    {
        var net = Net;

        if (net == null || !net.IsMultiplayerGame)
        {
            DmOverlay.Show("DM ping: not in a multiplayer game, nothing sent.");
            return;
        }

        _pingCounter++;
        var tick = net.CommandTick;
        var sender = PhotonNetwork.LocalPlayer?.NickName ?? "?";
        object[] content = { (int)DmCommand.Ping, tick, sender, _pingCounter };

        PhotonNetwork.RaiseEvent(
            DmEventCode,
            content,
            new RaiseEventOptions { Receivers = ReceiverGroup.All },
            SendOptions.SendReliable);

        Main.Log($"SENT ping #{_pingCounter} for tick {tick} (local tick now {net.Tick.LocalTick})");
    }

    // --- Receiving -------------------------------------------------------

    public void OnEvent(EventData photonEvent)
    {
        if (photonEvent.Code != DmEventCode)
        {
            return;
        }

        try
        {
            var data = (object[])photonEvent.CustomData;
            var command = (DmCommand)(int)data[0];
            var tick = (long)data[1];
            var net = Net;

            if (net == null)
            {
                Main.Log("Received DM event but NetworkingManager is missing; ignored.");
                return;
            }

            Main.Log($"RECEIVED {command} for tick {tick} (local tick now {net.Tick.LocalTick})");

            switch (command)
            {
                case DmCommand.Ping:
                    net.AddDelayedCommand(PingAsync(net, tick, (string)data[2], (int)data[3]), tick);
                    break;
                default:
                    Main.Log($"Unknown DM command {command}; ignored.");
                    break;
            }
        }
        catch (Exception ex)
        {
            Main.Log("Error handling DM event: " + ex);
        }
    }

    // --- Commands (run by the game at the scheduled tick on every PC) -----

    private static IEnumerator PingAsync(NetworkingManager net, long tick, string sender, int number)
    {
        var ranAt = net.Tick.LocalTick;
        var text = $"DM ping #{number} from {sender}: scheduled tick {tick}, ran at tick {ranAt}";

        Main.Log(text);
        DmOverlay.Show(text);

        yield break;
    }
}

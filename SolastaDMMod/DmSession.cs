using System.Collections.Generic;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;

namespace SolastaDMMod;

// Who the DM is, and what happens when the DM leaves (Pyrae, 2026-11-08):
//   - The DM is the PC that hosted the room (the master when this PC joined). If the DM leaves,
//     Photon makes another PC the master - that PC must NOT become the DM.
//   - When the DM leaves, every player's PC shows a message and goes back to the main menu
//     (without the DM the game would carry on, or drop to single player when only one is left).
//   - Only the DM can save: players' PCs can't save at all (buttons greyed, quick save and
//     autosaves blocked).
internal sealed class DmSession : IInRoomCallbacks, IMatchmakingCallbacks
{
    private static readonly DmSession Instance = new();
    private static int _dmActor;     // the DM's Photon actor number (0 = not in a room)
    private static bool _dmLeft;
    private static bool _loggedBlock;

    internal static void Register() => PhotonNetwork.AddCallbackTarget(Instance);

    // True on the DM's PC (the original host).
    internal static bool IsDmPc =>
        PhotonNetwork.IsMasterClient && !_dmLeft &&
        (_dmActor == 0 || PhotonNetwork.LocalPlayer?.ActorNumber == _dmActor);

    // Players' PCs can't save; nor can anyone once the DM has left.
    internal static bool BlockSaves => _dmLeft || (DmNetwork.IsMultiplayer && !DmNetwork.IsHost);

    // v0.26.0 (practice mode): "the DM left" is no longer cleared when entering or leaving a room,
    // only back at the main menu (Update). When the DM leaves and one player is left, the game drops
    // that PC to single player (an offline room, where this PC is the master) - without this, practice
    // mode would switch the DM's tools on there under the "The DM has left" message.
    private static void Remember()
    {
        _dmActor = PhotonNetwork.MasterClient?.ActorNumber ?? 0;
        _loggedBlock = false;
        Main.Log($"Room entered: {(PhotonNetwork.OfflineMode ? "single player (practice mode)" : "online")}, host actor {_dmActor}, this PC {PhotonNetwork.LocalPlayer?.ActorNumber}, DM left before: {_dmLeft}");
    }

    public void OnJoinedRoom() => Remember();

    public void OnCreatedRoom() => Remember();

    public void OnLeftRoom()
    {
        _dmActor = 0;
    }

    public void OnPlayerLeftRoom(Player otherPlayer)
    {
        if (otherPlayer == null || _dmActor == 0 || otherPlayer.ActorNumber != _dmActor)
        {
            return;
        }

        _dmLeft = true;
        Main.Log("The DM left the game.");

        // Only matters during a game; in the lobby the game handles the host leaving itself.
        if (ServiceRepository.GetService<IGameService>()?.Game == null)
        {
            return;
        }

        Gui.GuiService.ShowMessage(MessageModal.Severity.Attention2, "The DM has left",
            "The game can't continue without the DM. Returning to the main menu (nothing is saved).",
            "Message/&MessageOkTitle", null, QuitToMainMenu, null, cannotBeOverriden: true);
    }

    // Every frame (DmOverlay.Update): once back at the main menu, forget that the DM left, so this
    // PC can save again in a later single-player game.
    internal static void Update()
    {
        if (_dmLeft && ServiceRepository.GetService<IGameService>()?.Game == null)
        {
            _dmLeft = false;
        }
    }

    private static void QuitToMainMenu()
    {
        // The game's own "Quit" from the Esc menu.
        ServiceRepository.GetService<ISessionService>()?.Session?.FiniteStateMachine.RequestStateChange(typeof(SessionState_ExitingGame));
    }

    internal static void LogBlockedSave()
    {
        if (_loggedBlock)
        {
            return;
        }

        _loggedBlock = true;
        Main.Log("Saving is blocked on this PC (only the DM saves).");
    }

    // Unused callbacks.
    public void OnPlayerEnteredRoom(Player newPlayer) { }
    public void OnRoomPropertiesUpdate(ExitGames.Client.Photon.Hashtable propertiesThatChanged) { }
    public void OnPlayerPropertiesUpdate(Player targetPlayer, ExitGames.Client.Photon.Hashtable changedProps) { }
    public void OnMasterClientSwitched(Player newMasterClient) { }
    public void OnFriendListUpdate(List<FriendInfo> friendList) { }
    public void OnCreateRoomFailed(short returnCode, string message) { }
    public void OnJoinRoomFailed(short returnCode, string message) { }
    public void OnJoinRandomFailed(short returnCode, string message) { }
}

// Players' PCs: saving looks unavailable (greys Save / Quick save, stops autosaves).
[HarmonyPatch(typeof(GameSerializationManager), nameof(GameSerializationManager.CanSave), MethodType.Getter)]
internal static class DmSessionCanSavePatch
{
    private static void Postfix(ref bool __result)
    {
        if (__result && DmSession.BlockSaves)
        {
            __result = false;
        }
    }
}

// Players' PCs: every save (manual, quick, auto) ends here - never written.
[HarmonyPatch(typeof(GameSerializationManager), nameof(GameSerializationManager.SaveGame))]
internal static class DmSessionSaveGamePatch
{
    private static bool Prefix()
    {
        if (!DmSession.BlockSaves)
        {
            return true;
        }

        DmSession.LogBlockedSave();
        return false;
    }
}

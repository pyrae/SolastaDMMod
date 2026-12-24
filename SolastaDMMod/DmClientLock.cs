using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace SolastaDMMod;

// While the DM has paused the game, players' PCs are locked down (Pyrae, 2026-11-07):
//   * Keys: only Esc (game menu), I (character / inventory), M (map), J (journal) and the camera
//     keys (move, rotate, zoom) work. They follow the player's key bindings.
//   * Clicks: no on-screen clicking at all (buttons, inventory, portraits), except while the Esc menu,
//     its Settings window or a confirmation box is open - and in the Esc menu only Settings and Quit
//     do anything (plus Resume, which only closes the menu; Esc uses the same button).
//   * Map clicks were already ignored while paused (DmPause / DmInput).
// The DM's PC (the host) is never locked.
internal static class DmClientLock
{
    internal static bool Active => DmPause.IsPaused && DmNetwork.IsMultiplayer && !DmNetwork.IsHost;

    private static readonly HashSet<InputCommands.Id> AllowedKeys = new()
    {
        InputCommands.Id.Cancel,            // Esc
        InputCommands.Id.InspectCharacter,  // I
        InputCommands.Id.ToggleMap,         // M
        InputCommands.Id.PartyJournal,      // J
        InputCommands.Id.Left,
        InputCommands.Id.Right,
        InputCommands.Id.Forward,
        InputCommands.Id.Backward,
        InputCommands.Id.RotateCW,
        InputCommands.Id.RotateCCW,
        InputCommands.Id.ZoomIn,
        InputCommands.Id.ZoomOut,
        InputCommands.Id.HeldZoom
    };

    internal static bool KeyAllowed(int command) => AllowedKeys.Contains((InputCommands.Id)command);

    // On-screen clicking is allowed only while the Esc menu (or what it opens) is up.
    internal static bool ClicksAllowed()
    {
        var gui = Gui.GuiService;

        if (gui == null)
        {
            return true;
        }

        return IsVisible(gui.GetScreen<GameMenuModal>())
               || IsVisible(gui.GetScreen<SettingsModal>())
               || IsVisible(gui.GetScreen<MessageModal>());
    }

    private static bool IsVisible(GuiScreen screen) => screen != null && screen.Visible;

    internal static void Notice() => DmOverlay.Show("Paused by the DM - only Esc, I, M, J and the camera work right now.");
}

// Keys: every key command goes through GuiManager.OnCommandJustActivated. Not handling it makes
// the game drop it.
[HarmonyPatch(typeof(GuiManager), "OnCommandJustActivated")]
internal static class DmClientLockKeysPatch
{
    private static bool Prefix(Queue<int> commandsQueue)
    {
        try
        {
            if (!DmClientLock.Active || commandsQueue == null || commandsQueue.Count == 0)
            {
                return true;
            }

            if (DmClientLock.KeyAllowed(commandsQueue.Peek()))
            {
                return true;
            }

            DmClientLock.Notice();
            return false;
        }
        catch (System.Exception ex)
        {
            DmErrors.Report("Pause", "locking a player's keys", ex);
            return true;
        }
    }
}

// Clicks: the game's on-screen UI input module. Skipping it means no button, slot or portrait gets
// the mouse. (Camera rotate / zoom are handled by the map view, not this module.) Skipped:
//   * on players' PCs while paused (above), and
//   * on the DM's PC while the mouse is over the DM menu or toolbar, so a click on them doesn't
//     also press a game button underneath (Pyrae, 2026-11-07: the journal opened).
[HarmonyPatch]
internal static class DmClientLockClicksPatch
{
    private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("InputPointerModule"), "Process");

    private static bool Prefix()
    {
        try
        {
            return (!DmClientLock.Active || DmClientLock.ClicksAllowed())
                && !DmSpawnMenu.IsMouseOverMenu() && !DmToolbar.IsMouseOver() && !DmMonitor.MouseOnMonitor;
        }
        catch (System.Exception ex)
        {
            DmErrors.Report("DM menu", "keeping clicks off the game", ex);
            return true;
        }
    }
}

// Esc menu: everything except Settings, Quit and Resume (closing the menu) does nothing while paused.
[HarmonyPatch]
internal static class DmClientLockGameMenuPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var name in new[]
                 {
                     "OnQuickSaveGameCb", "OnQuickLoadGameCb", "OnSaveGameCb", "OnLoadGameCb", "OnSkipCb",
                     "OnKickCb", "OnCheatsCb", "OnDungeonMakerCb", "OnGamepadControlsCb"
                 })
        {
            var method = AccessTools.Method(typeof(GameMenuModal), name);

            if (method != null)
            {
                yield return method;
            }
        }
    }

    private static bool Prefix()
    {
        if (!DmClientLock.Active)
        {
            return true;
        }

        DmOverlay.Show("Paused by the DM - only Settings and Quit work in this menu right now.");
        return false;
    }
}

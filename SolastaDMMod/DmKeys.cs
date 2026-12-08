using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// Typing in the DM menu must not trigger the game's keys (Pyrae, 2026-11-08: typing "goblin" in the
// spawn search on the second monitor opened the journal bestiary ('b') and the debug overlay
// ('o')). The game reads its key commands straight from the keyboard every frame (InputManager
// -> OnCommandJustActivated on several managers), so switching off its action map alone doesn't stop
// them. While a DM menu text box has the keyboard, every one of those handlers is skipped (the game
// then drops the command), and the debug overlay can't be toggled.
//
// Esc (Pyrae, 2026-11-09): while a DM tool is waiting for map clicks (casting, a trap, placing
// monsters, teleport, control, hide, items, returning a hero, turn picks) or the DM menu has the
// screen, Esc cancels / closes that only - the game's own Esc (its main menu) is held back for that
// press. The next Esc opens the game's menu as usual.
internal static class DmKeys
{
    // A DM menu text box has the keyboard (IMGUI keyboard focus while the menu is open).
    internal static bool Typing => (DmSpawnMenu.IsOpen || DmPlayerMenu.IsOpen) && GUIUtility.keyboardControl != 0;

    private static int _escFrame = -10;

    // A DM tool or the DM menu would take an Esc pressed now.
    private static bool WantsEsc =>
        DmSpawnMenu.IsPlacing || DmSpellTool.IsTargeting || DmTeleport.IsTargeting || DmControl.IsTargeting
        || DmItems.IsTargeting || DmTurns.IsTargeting || DmHide.IsTargeting || DmSideline.IsTargeting || DmNotes.IsTargeting || DmLooksPanel.IsTargeting
        || DmSpawnMenu.CoversMap || (DmSpawnMenu.IsOpen && DmMonitor.MouseOnMonitor);

    // Every frame, before the DM tools handle Esc (they cancel in their own Update).
    internal static void Update()
    {
        if (Input.GetKeyDown(KeyCode.Escape) && WantsEsc)
        {
            _escFrame = Time.frameCount;
        }

        // v0.25.1 check (Pyrae, 12-07: letters typed in a note on the campaign map seemed to move the
        // map): while a DM menu is open, log the typed keys and whether the typing guard was on,
        // at most one line per second.
        if ((DmSpawnMenu.IsOpen || DmPlayerMenu.IsOpen) && !string.IsNullOrEmpty(Input.inputString))
        {
            _typed += Input.inputString;

            if (Time.unscaledTime >= _nextTypedLog)
            {
                _nextTypedLog = Time.unscaledTime + 1f;
                Main.Log($"Keys typed '{_typed.Replace("\r", "").Replace("\n", "")}' with a DM menu open: typing guard {(Typing ? "ON (game keys held back)" : "OFF")}, "
                    + $"text box focus {GUIUtility.keyboardControl}, {(DmTravel.OnCampaignMap ? "campaign map" : "location")}.");
                _typed = string.Empty;
            }
        }
    }

    private static string _typed = string.Empty;
    private static float _nextTypedLog;

    // This frame's Esc belongs to the DM tools. The game may read its keys before or after our
    // Update, so both "still busy" and "just cancelled" (this frame or the one before) count.
    internal static bool EscForDm => Input.GetKeyDown(KeyCode.Escape) && (WantsEsc || Time.frameCount - _escFrame <= 1);
}

[HarmonyPatch]
internal static class DmKeysCommandsPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var type in new[]
                 {
                     typeof(GuiManager), typeof(GameLocationSelectionManager), typeof(GameCampaignManager),
                     typeof(GameSerializationManager), typeof(ViewLocation)
                 })
        {
            var method = AccessTools.Method(type, "OnCommandJustActivated", new[] { typeof(Queue<int>) });

            if (method != null)
            {
                yield return method;
            }
        }
    }

    // Skipping every handler drops the command (InputManager dequeues what nobody took).
    // v0.25.0: runs BEFORE Unfinished Business - UB replaces GameLocationSelectionManager's handler
    // (its prefix always returns false) and ViewLocation's for the hero 5/6 keys, so a prefix after
    // UB's never ran there (12-07 startup check). When not typing, ours returns true and UB runs as before.
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(Queue<int> __0) =>
        !DmKeys.Typing && !(__0 != null && __0.Count > 0 && __0.Peek() == (int)InputCommands.Id.Cancel && DmKeys.EscForDm);
}

// Held keys (camera W A S D, rotate...) are read through InputManager.IsCommandActive every frame.
[HarmonyPatch(typeof(InputManager), nameof(InputManager.IsCommandActive))]
internal static class DmKeysHeldPatch
{
    private static bool Prefix(ref bool __result)
    {
        if (!DmKeys.Typing)
        {
            return true;
        }

        __result = false;
        return false;
    }
}

[HarmonyPatch(typeof(DebugOverlayManager), nameof(DebugOverlayManager.ToggleActivation))]
internal static class DmKeysDebugOverlayPatch
{
    private static bool Prefix() => !DmKeys.Typing;
}

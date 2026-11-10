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
internal static class DmKeys
{
    // A DM menu text box has the keyboard (IMGUI keyboard focus while the menu is open).
    internal static bool Typing => DmSpawnMenu.IsOpen && GUIUtility.keyboardControl != 0;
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

    private static bool Prefix() => !DmKeys.Typing;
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

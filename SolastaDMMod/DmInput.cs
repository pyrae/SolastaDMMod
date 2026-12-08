using UnityEngine;
using HarmonyLib;

namespace SolastaDMMod;

// Mouse clicks on the map pass through the game's CursorManager to the current map cursor.
// These patches let the DM mod see clicks first:
//   * the spawn menu (clicks on the menu, and the "place here" click) - DmSpawnMenu
//   * the pause (clicks ignored while paused) - DmPause
// Returning false from a prefix stops the game from handling the click.
[HarmonyPatch(typeof(CursorManager), nameof(CursorManager.OnClickMainPointer))]
internal static class DmInputMainClickPatch
{
    private static bool Prefix(CursorManager __instance) =>
        !DmToolbar.IsMouseOver()
        && !DmSpellTool.HandleMapClick(__instance.CurrentCursor, isMainClick: true)
        && !DmTeleport.HandleMapClick(__instance.CurrentCursor, isMainClick: true)
        && !DmControl.HandleMapClick(__instance.CurrentCursor, isMainClick: true)
        && !DmItems.HandleMapClick(__instance.CurrentCursor, isMainClick: true)
        && !DmTurns.HandleMapClick(isMainClick: true)
        && !DmHide.HandleMapClick(isMainClick: true)
        && !DmSideline.HandleMapClick(__instance.CurrentCursor, isMainClick: true)
        && !DmNotes.HandleMapClick(__instance.CurrentCursor, isMainClick: true)
        && !DmLooksPanel.HandleMapClick(isMainClick: true)
        && !DmSpawnMenu.HandleMapClick(__instance.CurrentCursor, isMainClick: true)
        && !DmPause.ShouldIgnoreClick(__instance.CurrentCursor);
}

[HarmonyPatch(typeof(CursorManager), nameof(CursorManager.OnDisarmMainPointer))]
internal static class DmInputMainReleasePatch
{
    private static bool Prefix(CursorManager __instance) =>
        !DmToolbar.IsMouseOver()
        && !DmSpellTool.HandleMapClick(__instance.CurrentCursor, isMainClick: false)
        && !DmTeleport.HandleMapClick(__instance.CurrentCursor, isMainClick: false)
        && !DmControl.HandleMapClick(__instance.CurrentCursor, isMainClick: false)
        && !DmItems.HandleMapClick(__instance.CurrentCursor, isMainClick: false)
        && !DmTurns.HandleMapClick(isMainClick: false)
        && !DmHide.HandleMapClick(isMainClick: false)
        && !DmSideline.HandleMapClick(__instance.CurrentCursor, isMainClick: false)
        && !DmNotes.HandleMapClick(__instance.CurrentCursor, isMainClick: false)
        && !DmLooksPanel.HandleMapClick(isMainClick: false)
        && !DmSpawnMenu.HandleMapClick(__instance.CurrentCursor, isMainClick: false)
        && !DmPause.ShouldIgnoreClick(__instance.CurrentCursor);
}

[HarmonyPatch(typeof(CursorManager), nameof(CursorManager.OnClickSecondaryPointer))]
internal static class DmInputRightClickPatch
{
    private static bool Prefix(CursorManager __instance) =>
        !DmToolbar.IsMouseOver()
        && !DmSpellTool.HandleRightClick()
        && !DmTeleport.HandleRightClick()
        && !DmControl.HandleRightClick()
        && !DmItems.HandleRightClick()
        && !DmTurns.HandleRightClick()
        && !DmHide.HandleRightClick()
        && !DmSideline.HandleRightClick()
        && !DmNotes.HandleRightClick()
        && !DmLooksPanel.HandleRightClick()
        && !DmSpawnMenu.HandleRightClick()
        && !DmPause.ShouldIgnoreClick(__instance.CurrentCursor);
}

// The mouse wheel zooms the camera through View.OnPointerZoom. While the mouse is over the
// spawn menu, skip that so the wheel only scrolls the monster list. Also skipped while the mouse is
// outside the game's window (Pyrae, 2026-11-09: scrolling another program on a side monitor zoomed
// the game - the game zooms on any wheel turn it is told about, wherever the mouse is).
[HarmonyPatch(typeof(View), "OnPointerZoom")]
internal static class DmInputScrollPatch
{
    private static bool Prefix() =>
        !DmSpawnMenu.IsMouseOverMenu() && !DmToolbar.IsMouseOver() && !DmMonitor.MouseOnMonitor && DmMonitor.MouseInGameWindow;
}

// Pressing and dragging the left button starts the game's selection box. While the spawn menu is
// open or the DM is placing monsters, swallow the press and the drag so no box starts (a box
// left the cursor's position stuck, so every later click read as the same "already marked" spot).
[HarmonyPatch(typeof(CursorManager), nameof(CursorManager.OnArmMainPointer))]
internal static class DmInputMainPressPatch
{
    private static bool Prefix() => !(DmSpawnMenu.CoversMap || DmSpawnMenu.IsPlacing || DmSpellTool.IsTargeting || DmTeleport.IsTargeting || DmControl.IsTargeting || DmItems.IsTargeting || DmTurns.IsTargeting || DmHide.IsTargeting || DmSideline.IsTargeting || DmNotes.IsTargeting || DmLooksPanel.IsTargeting || DmToolbar.IsMouseOver());
}

[HarmonyPatch(typeof(CursorManager), nameof(CursorManager.OnDragMainPointer))]
internal static class DmInputMainDragPatch
{
    private static bool Prefix() => !(DmSpawnMenu.CoversMap || DmSpawnMenu.IsPlacing || DmSpellTool.IsTargeting || DmTeleport.IsTargeting || DmControl.IsTargeting || DmItems.IsTargeting || DmTurns.IsTargeting || DmHide.IsTargeting || DmSideline.IsTargeting || DmNotes.IsTargeting || DmLooksPanel.IsTargeting || DmToolbar.IsMouseOver());
}

// v0.25.1: on the campaign map a left-button drag pans the map (View.OnDragMainPointer tells the
// camera before the cursor, so the cursor patch above didn't stop it). While placing a map note,
// skip it so a drag draws the note's rectangle instead (Pyrae, 12-07: moving the mouse moved the map).
//
// Also (Pyrae, 12-07): after clicking in a DM menu text box, moving the mouse without a button held
// moved the campaign map until he clicked the map - the game still thought the left button was held
// down from the click in the box. A drag with the left button not held is now dropped and the
// game's "button held" state cleared (logged, at most once every 5 s, to find out why it was stuck).
[HarmonyPatch(typeof(View), "OnDragMainPointer")]
internal static class DmInputViewDragPatch
{
    private static readonly AccessTools.FieldRef<View, bool> Armed = AccessTools.FieldRefAccess<View, bool>("primaryPointerArmed");
    private static readonly AccessTools.FieldRef<View, bool> Dragged = AccessTools.FieldRefAccess<View, bool>("primaryPointerDragged");
    private static float _nextLog;

    private static bool Prefix(View __instance)
    {
        if (!Input.GetMouseButton(0))
        {
            Armed(__instance) = false;
            Dragged(__instance) = false;

            if (Time.unscaledTime >= _nextLog)
            {
                _nextLog = Time.unscaledTime + 5f;
                Main.Log($"Stuck drag stopped: the game was moving the map with the left button not held "
                    + $"(mouse on second monitor {DmMonitor.MouseOnMonitor}, DM menu open {DmSpawnMenu.IsOpen}, typing {DmKeys.Typing}, "
                    + $"{(DmTravel.OnCampaignMap ? "campaign map" : "location")}).");
            }

            return false;
        }

        return !DmNotes.IsTargeting;
    }
}

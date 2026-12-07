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

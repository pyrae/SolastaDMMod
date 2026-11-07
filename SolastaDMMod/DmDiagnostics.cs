using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// Diagnostics for odd UI states.
// The camera only reads WASD while no visible game screen "grabs the camera controls"
// (GuiManager.GrabbedCameraControls; set by modals such as MultiplayerStatusModal,
// MultiplayerAnswerModal, DestinationSelectionModal, GameMenuModal...). After a map change with
// no active heroes on the DM's PC, WASD stopped working - so some screen was left grabbing.
// This lists every visible screen and flags the grabbing ones, in the mod log.
//   * Ctrl+Shift+L: report now.
//   * Automatically, 5 seconds after every map load.
internal static class DmDiagnostics
{
    private static float _reportAt = -1f;

    internal static void ScheduleReport(float delaySeconds) => _reportAt = Time.realtimeSinceStartup + delaySeconds;

    // Called every frame (from DmOverlay.Update).
    internal static void Update()
    {
        if (_reportAt > 0f && Time.realtimeSinceStartup >= _reportAt)
        {
            _reportAt = -1f;
            Report("5 s after map load");
        }
    }

    internal static void Report(string reason)
    {
        try
        {
            var gui = Gui.GuiService as GuiManager;

            if (gui == null)
            {
                Main.Log("Screen report: GUI service not available.");
                return;
            }

            var screens = Traverse.Create(gui).Field("screensByType").GetValue<Dictionary<Type, GuiScreen>>();
            var visible = screens?.Values.Where(s => s != null && s.Visible).ToList() ?? new List<GuiScreen>();
            var grabbing = visible.Where(s => s.GrabsCameraControl).ToList();

            var cameraMode = ServiceRepository.GetService<ICameraService>()?.CurrentCameraController?.CurrentCameraMode;

            Main.Log($"Screen report ({reason}): camera keys {(gui.GrabbedCameraControls ? "BLOCKED" : "free")}; " +
                     $"camera mode {(cameraMode == null ? "NONE" : cameraMode.GetType().Name)}; " +
                     $"{visible.Count} visible screen(s)");

            foreach (var screen in visible)
            {
                Main.Log($"   {(screen.GrabsCameraControl ? "[GRABS CAMERA] " : string.Empty)}{screen.GetType().Name}" +
                         $"{(screen.Showing ? " (showing)" : string.Empty)}{(screen.Hiding ? " (hiding)" : string.Empty)}");
            }

            // Pyrae, 2026-11-06: log only - no on-screen message for the automatic report.
            if (reason == "Ctrl+Shift+L")
            {
                DmOverlay.Show("Screen report written to the log.");
            }
        }
        catch (Exception ex)
        {
            Main.Log("Screen report failed: " + ex);
        }
    }
}

// Schedule the automatic report whenever a map finishes loading.
[HarmonyPatch(typeof(GameLocationManager), nameof(GameLocationManager.ReadyLocation))]
internal static class DmDiagnosticsOnMapReadyPatch
{
    private static void Postfix() => DmDiagnostics.ScheduleReport(5f);
}

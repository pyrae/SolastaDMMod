using System;
using UnityEngine;
using UnityModManagerNet;

namespace SolastaDMMod;

// v0.30.0 (Pyrae 12-18): the DM Mod runs with Finishing Business only. Unfinished Business and Finishing
// Business share one mod ID, so Info.json can't tell them apart (Unfinished Business's version 1.5.97.x even
// counts as newer than Finishing Business's 1.20.x). Info.json no longer lists it under "Requirements": the
// mod manager would then not start the DM Mod at all when it's missing, with no message anyone sees. It
// still loads after it ("LoadAfter"). Here, at startup: when it's missing, didn't load or is the old Unfinished
// Business, the DM Mod stays off (no patches, no DM tools) and the game's message window says why, once, at the
// main menu. The same when it's older than the version we tested the DM Mod with (TestedVersion, Pyrae 12-18).
internal sealed class DmStartupCheck : MonoBehaviour
{
    internal const string ModId = "SolastaUnfinishedBusiness";
    private const string FinishingBusinessRepository = "SolastaFinishingBusiness/SolastaFinishingBusiness";

    // The Finishing Business version this DM Mod was tested with. Set it at each release to the version tested
    // then. For now: 1.21.0, their next version (our test copies run 1.21.0-dev with our fix).
    internal static readonly Version TestedVersion = new(1, 21, 0);

    private const string Install =
        " Install the latest Finishing Business and the latest Unity Mod Manager. See the DM Mod's wiki for links.";

    private static string _message;
    private static bool _waitLogged;

    // null when Finishing Business is there, loaded and at least TestedVersion; otherwise the message to show.
    internal static string Problem()
    {
        var mod = UnityModManager.FindMod(ModId);

        if (mod == null)
        {
            return "Solasta DM Mod needs Finishing Business, but it isn't installed or didn't load." + Install;
        }

        if (mod.Info?.Repository == null || mod.Info.Repository.IndexOf(FinishingBusinessRepository, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return "Solasta DM Mod needs the latest Finishing Business. You have Unfinished Business." + Install;
        }

        if (!mod.Active || !mod.Started || mod.ErrorOnLoading)
        {
            return "Solasta DM Mod needs Finishing Business, but it isn't installed or didn't load." + Install;
        }

        if (ParseVersion(mod.Info.Version) < TestedVersion)
        {
            return "Solasta DM Mod needs the latest Finishing Business." + Install;
        }

        return null;
    }

    // "1.21.0-dev.0ef1f684" -> 1.21.0 (the numbers before any letters); unreadable -> 0.0.0
    internal static Version ParseVersion(string text)
    {
        var parts = (text ?? string.Empty).Split('.');
        var numbers = new int[3];

        for (var i = 0; i < 3 && i < parts.Length; i++)
        {
            var digits = 0;

            while (digits < parts[i].Length && char.IsDigit(parts[i][digits]))
            {
                digits++;
            }

            if (digits == 0 || !int.TryParse(parts[i].Substring(0, digits), out numbers[i]) || digits < parts[i].Length)
            {
                break;   // "0-dev": the rest is a label
            }
        }

        return new Version(numbers[0], numbers[1], numbers[2]);
    }

    // UnityModManager.UI.Instance.Opened (0.27.10 and 0.34.2), read by reflection: that class needs a game library the
    // DM Mod doesn't reference. False when it can't be read.
    private static bool ModManagerWindowOpen()
    {
        try
        {
            var ui = typeof(UnityModManager).GetNestedType("UI");
            var instance = ui?.GetProperty("Instance")?.GetValue(null, null);
            return instance != null && ui.GetProperty("Opened")?.GetValue(instance, null) is true;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Startup message", "finding the mod manager's window", ex);
            return false;
        }
    }

    internal static void ShowAtMainMenu(string message)
    {
        _message = message;
        var host = new GameObject("SolastaDMMod.StartupCheck");
        DontDestroyOnLoad(host);
        host.AddComponent<DmStartupCheck>();
    }

    private void Update()
    {
        try
        {
            var menu = Gui.GuiService?.GetScreen<MainMenuScreen>();
            var other = Gui.GuiService?.GetScreen<MessageModal>();

            if (menu == null || !menu.Visible || (other != null && other.Visible))
            {
                return;   // not at the main menu yet, or another message (e.g. Finishing Business's) is open
            }

            // The mod manager opens its own window by itself when a mod didn't load, and it covers the game's
            // screens (Pyrae's retest 12-18: no message seen). Wait until it's closed.
            if (ModManagerWindowOpen())
            {
                if (!_waitLogged)
                {
                    _waitLogged = true;
                    Main.Log("Startup message: waiting for the mod manager's window to close");
                }

                return;
            }

            Gui.GuiService.ShowMessage(MessageModal.Severity.Attention2, "Solasta DM Mod", _message,
                "Message/&MessageOkTitle", null, null, null);
            Main.Log("Startup message shown at the main menu");
        }
        catch (Exception ex)
        {
            DmErrors.Report("Startup message", null, ex);
        }

        enabled = false;   // once
    }
}

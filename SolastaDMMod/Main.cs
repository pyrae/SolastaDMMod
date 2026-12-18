using HarmonyLib;
using UnityEngine;
using UnityModManagerNet;

namespace SolastaDMMod;

// Entry point. Unity Mod Manager calls Main.Load once when the game starts
// (Info.json -> "EntryMethod": "SolastaDMMod.Main.Load").
public static class Main
{
    internal static UnityModManager.ModEntry ModEntry { get; private set; }

    public static bool Load(UnityModManager.ModEntry modEntry)
    {
        ModEntry = modEntry;

        // v0.30.0: Finishing Business missing, not loaded or older than tested, or Unfinished Business: the DM
        // Mod stays off and says why at the main menu (DmStartupCheck).
        var problem = DmStartupCheck.Problem();

        if (problem != null)
        {
            Log("DM mod v" + modEntry.Info.Version + " NOT started: " + problem);
            DmStartupCheck.ShowAtMainMenu(problem);

            // false: Unity Mod Manager marks the DM Mod as not loaded (Pyrae's test 12-18: with true, Ctrl+F10
            // listed it as active although nothing of it ran). The message object above still shows.
            return false;
        }

        // Install our patches to the game's code (every [HarmonyPatch] class in the mod).
        new Harmony(modEntry.Info.Id).PatchAll(typeof(Main).Assembly);

        // Listen for our DM network messages from now on.
        DmNetwork.Register();
        DmSession.Register();

        // A small invisible object that lives for the whole game session:
        // it runs the DM tools, watches the DM hotkeys and draws on-screen messages.
        var host = new GameObject("SolastaDMMod");
        Object.DontDestroyOnLoad(host);
        host.AddComponent<DmOverlay>();

        Log("DM mod loaded (v" + modEntry.Info.Version + ")");
        DmCues.ReportHook();
        Log(DmRestApprovalPatch.Active
            ? "Rests: the DM decides; Finishing Business's own rest vote is skipped."
            : "Rests: the DM decides; no Finishing Business rest vote found.");
        UnityEngine.Application.quitting += DmCombatLog.OnQuit;   // v0.23.4: "Session ended" line

        // Returning true tells UMM the mod loaded successfully.
        return true;
    }

    // v0.24.10: once, after every mod has loaded - for each game method we patch with a prefix, list the
    // other mods' prefixes that run BEFORE ours. If one of those skips the game's code (returns false),
    // ours never runs either (found 12-07: UB replaces the attack action, so our attack guard never ran).
    private static bool _patchOrderChecked;

    internal static void CheckPatchOrderOnce()
    {
        if (_patchOrderChecked || Time.realtimeSinceStartup < 30f)
        {
            return;
        }

        _patchOrderChecked = true;

        try
        {
            var id = ModEntry.Info.Id;
            var checkedCount = 0;
            var behind = 0;

            foreach (var method in Harmony.GetAllPatchedMethods())
            {
                var info = Harmony.GetPatchInfo(method);

                if (info == null || !System.Linq.Enumerable.Any(info.Prefixes, p => p.owner == id))
                {
                    continue;
                }

                checkedCount++;
                var ordered = System.Linq.Enumerable.ToList(System.Linq.Enumerable.ThenBy(
                    System.Linq.Enumerable.OrderByDescending(info.Prefixes, p => p.priority), p => p.index));
                var before = new System.Collections.Generic.List<string>();

                foreach (var p in ordered)
                {
                    if (p.owner == id)
                    {
                        break;
                    }

                    before.Add($"{p.owner} ({p.PatchMethod.DeclaringType?.Name})");
                }

                if (before.Count > 0)
                {
                    behind++;
                    Log($"Patch order: {method.DeclaringType?.Name}.{method.Name} - our prefix runs AFTER {string.Join(", ", before)}; if that one replaces the game's code, ours never runs.");
                }
            }

            Log($"Patch order check: {checkedCount} game methods with our prefixes; {behind} run after another mod's prefix.");
        }
        catch (System.Exception ex)
        {
            Log("Patch order check failed: " + ex.Message);
        }
    }

    // UMM's Log.txt and the game's Player.log start over at every game start (11-26: a test session's
    // lines were lost to two restarts). So every line also goes to the mod's own file, which keeps
    // earlier sessions: Mods\SolastaDMMod\Logs\DmMod.log (moved to DmMod.old.log past 2 MB).
    internal static void Log(string message)
    {
        ModEntry?.Logger.Log(message);
        WriteFile(message);
    }

    private static string _logFile;
    private static bool _logFailed;

    private static void WriteFile(string message)
    {
        if (_logFailed || ModEntry == null)
        {
            return;
        }

        try
        {
            if (_logFile == null)
            {
                var folder = System.IO.Path.Combine(ModEntry.Path, "Logs");
                System.IO.Directory.CreateDirectory(folder);
                _logFile = System.IO.Path.Combine(folder, "DmMod.log");

                if (System.IO.File.Exists(_logFile) && new System.IO.FileInfo(_logFile).Length > 2 * 1024 * 1024)
                {
                    var old = System.IO.Path.Combine(folder, "DmMod.old.log");
                    System.IO.File.Delete(old);
                    System.IO.File.Move(_logFile, old);
                }

                System.IO.File.AppendAllText(_logFile,
                    $"{System.Environment.NewLine}===== {System.DateTime.Now:yyyy-MM-dd HH:mm:ss}  game started, DM mod v{ModEntry.Info.Version} ====={System.Environment.NewLine}");
            }

            System.IO.File.AppendAllText(_logFile, $"{System.DateTime.Now:HH:mm:ss}  {message}{System.Environment.NewLine}");
        }
        catch (System.Exception ex)
        {
            _logFailed = true;
            ModEntry?.Logger.Log("DM mod log file unavailable: " + ex.Message);
        }
    }
}

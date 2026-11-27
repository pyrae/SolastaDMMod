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

        // Install our patches to the game's code (currently: holding commands while paused).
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
        UnityEngine.Application.quitting += DmCombatLog.OnQuit;   // v0.23.4: "Session ended" line

        // Returning true tells UMM the mod loaded successfully.
        return true;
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

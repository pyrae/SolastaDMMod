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

        // Returning true tells UMM the mod loaded successfully.
        return true;
    }

    internal static void Log(string message) => ModEntry?.Logger.Log(message);
}

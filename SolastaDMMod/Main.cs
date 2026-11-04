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
        modEntry.Logger.Log("DM mod loaded (v" + modEntry.Info.Version + ")");

        // Returning true tells UMM the mod loaded successfully.
        return true;
    }
}

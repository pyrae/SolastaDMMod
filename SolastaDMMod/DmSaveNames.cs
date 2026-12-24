using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;

namespace SolastaDMMod;

// Saves made on the game's own fight maps (travel fights), v0.21.3/v0.21.4 - replaces v0.21.2's list patch
// after Pyrae's test 11-26 (the laptop's lobby came up blank and the game could not start).
//
// How the game does it: a save's header carries the Dungeon Maker campaign name ("UserCampaignName")
// only when the save is on a Dungeon Maker map (GameSaveDescriptor.SerializeAttributes writes it only
// for location "UserLocationDB"). For a multiplayer load the host puts that header name in the room
// (NetworkingManager.FillRoomPropertiesFromSave, room setting "C3"); every PC then builds its session
// from the room settings (NewAdventurePanel), and the host uploads the campaign by that name
// (NetworkSessionFileSyncHandler.UploadCampaign). With no name the lobby has no campaign, so the
// laptop's lobby was blank. The game hides such saves from the multiplayer list for that reason
// (CanBeUsedInMultiplayer), and v0.21.2 forced them in without the name - wrong.
//
// The fix gives those saves the name the game expects, without changing the save file:
// - every save header read that has a name records "playthrough ID -> campaign name"
//   (the playthrough ID, CampaignGuid, is the same in every save of one playthrough),
// - every save made in a Dungeon Maker campaign records it too,
// - a header read without a name fills it in from that record.
// The record is kept in Mods\SolastaDMMod\campaign-names.txt.
internal static class DmSaveNames
{
    private const string FileName = "campaign-names.txt";
    private static Dictionary<string, string> _names;

    private static string FilePath => Path.Combine(Main.ModEntry.Path, FileName);

    private static Dictionary<string, string> Names
    {
        get
        {
            if (_names != null)
            {
                return _names;
            }

            _names = new Dictionary<string, string>();

            try
            {
                if (File.Exists(FilePath))
                {
                    foreach (var line in File.ReadAllLines(FilePath))
                    {
                        var tab = line.IndexOf('\t');

                        if (tab > 0 && tab < line.Length - 1)
                        {
                            _names[line.Substring(0, tab)] = line.Substring(tab + 1);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                DmErrors.Report("Save names", "reading the list", ex);
            }

            return _names;
        }
    }

    internal static void Record(string guid, string name)
    {
        if (string.IsNullOrEmpty(guid) || string.IsNullOrEmpty(name))
        {
            return;
        }

        if (Names.TryGetValue(guid, out var known) && known == name)
        {
            return;
        }

        Names[guid] = name;

        try
        {
            var lines = new List<string>();

            foreach (var pair in Names)
            {
                lines.Add(pair.Key + "\t" + pair.Value);
            }

            File.WriteAllLines(FilePath, lines.ToArray());
        }
        catch (Exception ex)
        {
            DmErrors.Report("Save names", "writing the list", ex);
        }
    }

    // True if the descriptor is a Dungeon Maker campaign save with no name in its header.
    private static bool MissingName(GameSaveDescriptor save)
    {
        if (save == null || !string.IsNullOrEmpty(save.UserCampaignName) || string.IsNullOrEmpty(save.CampaignGuid))
        {
            return false;
        }

        var db = DatabaseRepository.GetDatabase<CampaignDefinition>();

        return db != null && db.TryGetElement(save.CampaignDefinitionName, out var campaign) && campaign != null
               && campaign.IsUserCampaign;
    }

    // Returns true if a name was filled in.
    internal static bool Fill(GameSaveDescriptor save)
    {
        try
        {
            if (!MissingName(save) || !Names.TryGetValue(save.CampaignGuid, out var name))
            {
                return false;
            }

            save.UserCampaignName = name;

            // v0.21.5: the header also skipped the map name and environment (null, not ""). A null
            // room setting is simply absent, and a player's PC creates its lobby session only when the
            // campaign, map name and campaign name are all present (RuntimeState_Session.Begin) - so
            // the laptop had no session and a blank lobby (test 11-26 08:37). Empty strings are what
            // the game itself writes for a save made on a game map.
            save.UserLocationName ??= string.Empty;
            save.UserEnvironmentName ??= string.Empty;

            Main.Log("Save names: '" + save.Filename + "' gets campaign '" + name + "'");

            return true;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Save names", "filling in a name", ex);

            return false;
        }
    }
}

// Every save header read (save list, multiplayer room setup, loading). The header is read in two
// parts: SerializeAttributes (campaign, map, campaign name) then SerializeElements (characters, and
// the playthrough ID "cGuid" - GameSaveDescriptor.SerializeElements). v0.21.3 hooked the first part,
// where the ID is still empty, so nothing was ever recorded (Pyrae's test 11-26 08:31). The second
// part runs after both, so both values are known there.
[HarmonyPatch(typeof(GameSaveDescriptor), nameof(GameSaveDescriptor.SerializeElements))]
internal static class DmSaveNamesReadPatch
{
    private static void Postfix(GameSaveDescriptor __instance, IElementsSerializer serializer)
    {
        try
        {
            if (serializer == null || serializer.Mode != Serializer.SerializationMode.Read)
            {
                return;
            }

            if (!string.IsNullOrEmpty(__instance.UserCampaignName))
            {
                DmSaveNames.Record(__instance.CampaignGuid, __instance.UserCampaignName);
            }
            else
            {
                DmSaveNames.Fill(__instance);
            }
        }
        catch (Exception ex)
        {
            DmErrors.Report("Save names", "reading a save's header", ex);
        }
    }
}

// Every save made: record this playthrough's campaign name.
[HarmonyPatch(typeof(GameSerializationManager), nameof(GameSerializationManager.SaveGame))]
internal static class DmSaveNamesSavePatch
{
    private static void Postfix()
    {
        try
        {
            var name = ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaignName;
            var guid = ServiceRepository.GetService<IGameService>()?.Game?.GameCampaign?.CampaignGuid;

            DmSaveNames.Record(guid, name);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Save names", "recording a save", ex);
        }
    }
}

// The multiplayer save list is built after all headers are read, so a save read before its
// playthrough's other saves gets its name here. Once named, the game's own check decides.
[HarmonyPatch(typeof(GameSaveDescriptor), nameof(GameSaveDescriptor.CanBeUsedInMultiplayer))]
internal static class DmSaveNamesListPatch
{
    private static bool _again;

    private static void Postfix(GameSaveDescriptor __instance, bool allowEmptyGuidForBuiltInCampaign, ref bool __result)
    {
        if (__result || _again || !DmSaveNames.Fill(__instance))
        {
            return;
        }

        try
        {
            _again = true;
            __result = __instance.CanBeUsedInMultiplayer(allowEmptyGuidForBuiltInCampaign);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Save names", "checking a save again", ex);
        }
        finally
        {
            _again = false;
        }
    }
}

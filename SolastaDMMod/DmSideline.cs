using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// Sidelined characters (absent players): set aside without leaving the save.
//
// Built on two things the game already has:
//   * The INACTIVE PARTY list - the campaign uses it for story scenes where one hero goes on alone.
//     Characters on it are not party members for fights (so no initiative, no battle XP), party
//     wipes, or level exits. The list is saved with the map.
//   * The "REMOVED FROM THE GAME" state - what the Banishment spell uses (condition
//     "ConditionBanished"). A removed character is hidden, can't be targeted, and is out of the
//     world; removing the condition brings them back. Conditions are saved with the character.
// Plus our own tag "DMSidelined" on the character (also saved), used to block every XP grant.
//
// Sideline/return is a synced DM command (host only), so every PC changes the party at the same
// tick, in the same order - creating the condition uses the game's shared id counter.
internal static class DmSideline
{
    internal const string Tag = "DMSidelined";
    private const string RemovedCondition = "ConditionBanished";

    // --- DM side --------------------------------------------------------------

    internal static void RequestSet(GameLocationCharacter character, bool sidelined)
    {
        if (!DmNetwork.IsMultiplayer || !DmNetwork.IsHost)
        {
            DmOverlay.Show("Sideline: only the host (DM) can do this, in multiplayer.");
            return;
        }

        var battle = ServiceRepository.GetService<IGameLocationBattleService>();

        if (battle is { IsBattleInProgress: true })
        {
            DmOverlay.Show("Sideline / return: outside combat only, for now.");
            return;
        }

        var characters = ServiceRepository.GetService<IGameLocationCharacterService>();

        if (sidelined && characters.PartyCharacters.Count(c => c != character) == 0)
        {
            DmOverlay.Show("Can't sideline the last active party member.");
            return;
        }

        DmNetwork.Send(DmNetwork.DmCommand.SetSidelined, (long)character.RulesetCharacter.Guid, sidelined);
    }

    // --- Every PC: runs at the scheduled tick -----------------------------------

    internal static IEnumerator SetAsync(string sender, long guid, bool sidelined)
    {
        try
        {
            Apply((ulong)guid, sidelined, sender);
        }
        catch (Exception ex)
        {
            Main.Log("Sideline failed: " + ex);
            DmOverlay.Show("Sideline failed - see the mod log.");
        }

        yield break;
    }

    private static void Apply(ulong guid, bool sidelined, string sender)
    {
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();
        var character = service.PartyCharacters.Concat(service.InactivePartyCharacters)
            .FirstOrDefault(c => c?.RulesetCharacter != null && c.RulesetCharacter.Guid == guid);

        if (character == null)
        {
            Main.Log($"Sideline: no party member with id {guid}");
            return;
        }

        var ruleset = character.RulesetCharacter;
        var name = character.Name;

        if (sidelined)
        {
            if (service.InactivePartyCharacters.Contains(character))
            {
                return; // already sidelined
            }

            // Mark it (saved with the character) - blocks XP, and lets us re-apply after a map change.
            if (!ruleset.Tags.Contains(Tag))
            {
                ruleset.Tags.Add(Tag);
            }

            SetAside(service, character);
            Main.Log($"SIDELINED {name} (id {guid}) by {sender}");
            DmOverlay.Show($"{name} is sidelined.");
        }
        else
        {
            if (!service.InactivePartyCharacters.Contains(character))
            {
                return; // already active
            }

            // Undo in reverse order: back into the world, unmark, back into the party.
            foreach (var condition in ruleset.ConditionsByCategory.Values.SelectMany(list => list).ToList())
            {
                if (condition.ConditionDefinition != null
                    && condition.ConditionDefinition.Name == RemovedCondition
                    && condition.EffectDefinitionName == Tag)
                {
                    ruleset.RemoveCondition(condition);
                }
            }

            ruleset.Tags.Remove(Tag);
            service.InactivePartyCharacters.Remove(character);
            service.AddPartyMember(character);
            service.SortPartyMembers();

            service.PartyCompositionChanged?.Invoke();
            Main.Log($"RETURNED {name} (id {guid}) by {sender}");
            DmOverlay.Show($"{name} is back in the party.");
        }
    }

    // Out of the active party, out of the world, and out of the local selection.
    // Same calls the game's own FunctorPartySetup uses for story scenes.
    private static void SetAside(IGameLocationCharacterService service, GameLocationCharacter character)
    {
        var ruleset = character.RulesetCharacter;

        if (service.PartyCharacters.Contains(character))
        {
            var stayActive = service.PartyCharacters.Where(c => c != character).ToList();
            service.ClearPartyMembers();
            service.AddPartyMembers(stayActive);
        }

        if (!service.InactivePartyCharacters.Contains(character))
        {
            service.InactivePartyCharacters.Add(character);
        }

        // Hidden and untargetable (the Banishment state), permanent - unless already there
        // (the condition is saved with the character and survives map changes).
        if (!HasOurCondition(ruleset))
        {
            ruleset.InflictCondition(RemovedCondition, RuleDefinitions.DurationType.Permanent, 0,
                RuleDefinitions.TurnOccurenceType.EndOfTurn, AttributeDefinitions.TagEffect, ruleset.Guid,
                ruleset.CurrentFaction?.Name ?? string.Empty, 1, Tag, 0, 0, 0);
        }

        // v0.7.0 bug: the hero stayed SELECTED, so moving the group tried to move it too
        // ("can't move" + an extra move circle). Selection is per PC, so this is local only.
        ServiceRepository.GetService<IGameLocationSelectionService>()?.DeselectCharacter(character, allowEmptySelection: true);

        service.PartyCompositionChanged?.Invoke();
    }

    private static bool HasOurCondition(RulesetCharacter ruleset) =>
        ruleset.ConditionsByCategory.Values.SelectMany(list => list).Any(condition =>
            condition.ConditionDefinition != null
            && condition.ConditionDefinition.Name == RemovedCondition
            && condition.EffectDefinitionName == Tag);

    // Called when a map finishes loading, on every PC (see DmSidelineOnMapReadyPatch).
    // A new map rebuilds the active party from the full roster, so sidelined heroes came back as
    // "active but banished" (v0.7.0 bug). Our tag is saved with the hero, so put them aside again.
    // Every PC has the same tags, so every PC makes the same change.
    internal static void ReapplyAfterMapLoad()
    {
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();

        if (service == null)
        {
            return;
        }

        foreach (var character in service.PartyCharacters.ToList())
        {
            if (character?.RulesetCharacter == null || !IsSidelined(character.RulesetCharacter))
            {
                continue;
            }

            if (service.PartyCharacters.Count <= 1)
            {
                Main.Log($"Map loaded: {character.Name} is tagged sidelined but is the only active member; leaving active.");
                break;
            }

            SetAside(service, character);
            Main.Log($"Map loaded: {character.Name} put back on the sidelines");
        }
    }

    internal static bool IsSidelined(RulesetCharacter character) =>
        character != null && character.Tags.Contains(Tag);

    // --- Return and place: click where the returning character appears (Pyrae, 2026-11-06/08) -------
    // Sends the return, then a quiet teleport (no Misty Step) to the clicked spot; both run on the
    // same tick on every PC, in that order. No room there -> they stay where they were sidelined.

    private static GameLocationCharacter _placing;
    private static bool _clickReady;

    internal static bool IsTargeting => _placing != null;

    private static void StartPlacing(GameLocationCharacter character)
    {
        if (!DmNetwork.IsMultiplayer || !DmNetwork.IsHost)
        {
            DmOverlay.Show("Only the host (DM) can return characters, in multiplayer.");
            return;
        }

        _placing = character;
        _clickReady = false;
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show($"Click where {character.Name} should appear (right-click or Esc cancels).");
    }

    internal static void CancelPlacing(string why)
    {
        if (_placing == null)
        {
            return;
        }

        _placing = null;

        if (why != null)
        {
            DmOverlay.Show(why);
        }
    }

    internal static void Update()
    {
        if (_placing == null)
        {
            return;
        }

        if (Gui.GameLocation == null)
        {
            CancelPlacing(null);
            return;
        }

        if (!_clickReady && !Input.GetMouseButton(0))
        {
            _clickReady = true;
        }

        if (Input.GetKeyDown(KeyCode.Escape))
        {
            CancelPlacing("Return cancelled.");
        }
    }

    internal static bool HandleMapClick(Cursor cursor, bool isMainClick)
    {
        if (_placing == null)
        {
            return false;
        }

        if (!isMainClick || !_clickReady)
        {
            return true;
        }

        if (cursor is not CursorLocation location || !location.HoveredLocationSectorID.IsValid)
        {
            DmOverlay.Show("No floor under the mouse - pick another spot.");
            return true;
        }

        var character = _placing;
        var cell = location.HoveredLocation;
        _placing = null;

        RequestSet(character, false);
        DmNetwork.Send(DmNetwork.DmCommand.TeleportCharacters,
            new[] { character.RulesetCharacter.Guid.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            new[] { cell.x, cell.y, cell.z },
            (int)character.Orientation,
            true);

        return true;
    }

    internal static bool HandleRightClick()
    {
        if (_placing == null)
        {
            return false;
        }

        CancelPlacing("Return cancelled.");
        return true;
    }

    // --- Party tab in the DM menu ---------------------------------------------

    private static Vector2 _scroll;

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();

        if (service == null)
        {
            GUILayout.Label("Not on a map.", labelStyle);
            return;
        }

        GUILayout.Label("Sideline a character whose player is absent: they leave the fights and the map and " +
                        "get no XP. Return them where they were, or click where they should appear. Outside combat only.",
            labelStyle);
        GUILayout.Space(8);

        _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));

        foreach (var character in service.PartyCharacters.ToList())
        {
            DrawRow(character, false, labelStyle, buttonStyle);
        }

        foreach (var character in service.InactivePartyCharacters.ToList())
        {
            DrawRow(character, true, labelStyle, buttonStyle);
        }

        GUILayout.EndScrollView();
    }

    private static void DrawRow(GameLocationCharacter character, bool sidelined, GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        if (character?.RulesetCharacter == null)
        {
            return;
        }

        GUILayout.BeginHorizontal(GUILayout.Height(36));
        GUILayout.Label(character.Name, labelStyle, GUILayout.Width(320));
        GUILayout.Label(sidelined ? "SIDELINED" : "Active", labelStyle, GUILayout.Width(160));

        if (GUILayout.Button(sidelined ? "Return where they were" : "Sideline", buttonStyle, GUILayout.Width(sidelined ? 270 : 160), GUILayout.Height(32)))
        {
            RequestSet(character, !sidelined);
        }

        if (sidelined && GUILayout.Button("Return and place...", buttonStyle, GUILayout.Width(230), GUILayout.Height(32)))
        {
            StartPlacing(character);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
    }
}

// A sidelined hero can't gain experience from any source (battle, quest scripts, anything).
// Every PC runs this the same way, so XP stays identical everywhere.
[HarmonyPatch(typeof(RulesetCharacterHero), nameof(RulesetCharacterHero.GrantExperience))]
internal static class DmSidelineNoExperiencePatch
{
    private static bool Prefix(RulesetCharacterHero __instance) => !DmSideline.IsSidelined(__instance);
}

// Runs on every PC when a map has finished loading, before its autosave and before any encounter
// on that map starts - re-applies sidelining that the map change undid.
[HarmonyPatch(typeof(GameLocationManager), nameof(GameLocationManager.ReadyLocation))]
internal static class DmSidelineOnMapReadyPatch
{
    private static void Prefix()
    {
        try
        {
            DmSideline.ReapplyAfterMapLoad();
        }
        catch (System.Exception ex)
        {
            Main.Log("Re-applying sideline after map load failed: " + ex);
        }
    }
}

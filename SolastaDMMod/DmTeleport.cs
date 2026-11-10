using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TA;
using UnityEngine;

namespace SolastaDMMod;

// DM teleport ("Teleport" tab of the DM menu).
//
// Within this map: pick characters on the map (heroes or monsters) or use "Whole party", then
// click the destination. They land in formation around that spot, the same way the game's own
// teleport traps place the party (never inside walls). Works in combat too. Each character gets
// Misty Step's effects as it leaves and arrives. A synced DM command: every PC moves the same
// characters to the same cells on the same tick.
//
// To another map: pick a map from this campaign and one of its entrances, then send the party.
// Uses the game's own synced exit command, exactly like walking through an exit (loading screen,
// whole party, ends any fight). Sidelined heroes stay sidelined on arrival.
internal static class DmTeleport
{
    private enum Mode { None, PickCharacters, PickDestination }

    private static Mode _mode;
    private static bool _clickReady;
    private static readonly List<GameLocationCharacter> Picked = new();
    private static GUIStyle _markStyle;

    // Other map
    private static Vector2 _mapScroll, _entranceScroll;
    private static string _selectedMap;
    private static int _selectedEntrance = -1;
    private static bool _confirming;

    internal static bool IsTargeting => _mode != Mode.None;

    // ============================================================================================
    // Panel
    // ============================================================================================

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        // --- Within this map ---
        GUILayout.Label("WITHIN THIS MAP", labelStyle);
        GUILayout.BeginHorizontal();

        if (GUILayout.Button("Pick characters on the map", buttonStyle, GUILayout.Width(330), GUILayout.Height(36)))
        {
            StartPicking();
        }

        GUILayout.Space(12);

        if (GUILayout.Button("Whole party", buttonStyle, GUILayout.Width(200), GUILayout.Height(36)))
        {
            Picked.Clear();
            Picked.AddRange(ActiveParty());
            StartDestination();
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
        GUILayout.Label("Pick: click characters to add/remove, right-click when done, then click where they go. " +
                        "Esc cancels.", labelStyle);

        GUILayout.Space(14);

        // --- To another map ---
        GUILayout.Label("TO ANOTHER MAP (whole party, ends any fight)", labelStyle);
        var campaign = ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaign;

        if (campaign == null)
        {
            GUILayout.Label("Only available in a custom campaign.", labelStyle);
            return;
        }

        var current = ServiceRepository.GetService<IGameLocationService>()?.UserLocationName;

        GUILayout.BeginHorizontal();

        // Maps
        GUILayout.BeginVertical(GUILayout.Width(420));
        GUILayout.Label("Map", labelStyle);
        _mapScroll = GUILayout.BeginScrollView(_mapScroll, GUI.skin.box, GUILayout.Height(170));

        foreach (var location in campaign.UserLocations)
        {
            var title = location.Title;
            var label = (title == _selectedMap ? "► " : "   ") + title + (title == current ? "   (party is here)" : string.Empty);

            if (GUILayout.Button(label, buttonStyle, GUILayout.Height(30)))
            {
                _selectedMap = title;
                _selectedEntrance = -1;
                _confirming = false;
            }
        }

        GUILayout.EndScrollView();
        GUILayout.EndVertical();
        GUILayout.Space(12);

        // Entrances
        GUILayout.BeginVertical(GUILayout.Width(260));
        GUILayout.Label("Entrance", labelStyle);
        _entranceScroll = GUILayout.BeginScrollView(_entranceScroll, GUI.skin.box, GUILayout.Height(170));

        var selected = campaign.UserLocations.FirstOrDefault(l => l.Title == _selectedMap);

        if (selected == null)
        {
            GUILayout.Label("Pick a map first.", labelStyle);
        }
        else
        {
            var entrances = Entrances(selected);

            if (entrances.Count == 0)
            {
                GUILayout.Label("This map has no entrances.", labelStyle);
            }

            foreach (var index in entrances)
            {
                if (GUILayout.Button((index == _selectedEntrance ? "► " : "   ") + "Entrance " + index, buttonStyle, GUILayout.Height(30)))
                {
                    _selectedEntrance = index;
                    _confirming = false;
                }
            }
        }

        GUILayout.EndScrollView();
        GUILayout.EndVertical();
        GUILayout.Space(12);

        // Send
        GUILayout.BeginVertical();
        GUILayout.Space(30);
        GUI.enabled = selected != null && _selectedEntrance >= 0;
        var text = !_confirming ? "Send the party there" : "Click again to confirm";

        if (GUILayout.Button(text, buttonStyle, GUILayout.Width(260), GUILayout.Height(44)))
        {
            if (!_confirming)
            {
                _confirming = true;
            }
            else
            {
                _confirming = false;
                SendToMap(_selectedMap, _selectedEntrance);
            }
        }

        GUI.enabled = true;
        GUILayout.EndVertical();

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
    }

    // Entrance numbers placed on a map (its "Entrance" gadgets).
    private static List<int> Entrances(UserLocation location)
    {
        var result = new SortedSet<int>();

        foreach (var room in location.UserRooms)
        {
            foreach (var gadget in room.UserGadgets)
            {
                if (gadget.GadgetBlueprint == null || gadget.GadgetBlueprint.Name != "Entrance")
                {
                    continue;
                }

                foreach (var value in gadget.ParameterValues)
                {
                    if (value.GadgetParameterDescription != null
                        && value.GadgetParameterDescription.Type == GadgetBlueprintDefinitions.Type.EntranceIndex)
                    {
                        result.Add(value.IntValue);
                    }
                }
            }
        }

        return result.ToList();
    }

    // ============================================================================================
    // To another map (the game's own exit command - already synced to every PC)
    // ============================================================================================

    private static void SendToMap(string mapTitle, int entrance)
    {
        if (!DmNetwork.IsMultiplayer || !DmNetwork.IsHost)
        {
            DmOverlay.Show("Teleport: only the host (DM) can do this, in multiplayer.");
            return;
        }

        var locationService = ServiceRepository.GetService<IGameLocationService>();
        var definition = locationService?.GameLocation?.LocationDefinition;

        if (definition == null || !definition.IsUserLocation)
        {
            DmOverlay.Show("Teleport to another map: only in a custom campaign map.");
            return;
        }

        Main.Log($"Teleport: sending the party to '{mapTitle}', entrance {entrance}");
        DmSpawnMenu.CloseForMap();
        ServiceRepository.GetService<ICommandService>().QuitLocation(definition, entrance, mapTitle, locationService.UserCampaignName);
    }

    // ============================================================================================
    // Within this map: picking
    // ============================================================================================

    private static IEnumerable<GameLocationCharacter> ActiveParty()
    {
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();

        return service == null
            ? Enumerable.Empty<GameLocationCharacter>()
            : service.PartyCharacters.Where(c => c?.RulesetCharacter != null && !DmSideline.IsSidelined(c.RulesetCharacter));
    }

    private static void StartPicking()
    {
        Picked.Clear();
        _mode = Mode.PickCharacters;
        _clickReady = false;
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show("Teleport: click characters to add/remove them, right-click when done (Esc cancels).");
    }

    private static void StartDestination()
    {
        if (Picked.Count == 0)
        {
            DmOverlay.Show("Teleport: nobody picked.");
            Cancel(null);
            return;
        }

        _mode = Mode.PickDestination;
        _clickReady = false;
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show($"Teleport {Picked.Count} character(s): click where they go (right-click or Esc cancels).");
    }

    internal static void Cancel(string why)
    {
        if (_mode == Mode.None)
        {
            return;
        }

        _mode = Mode.None;
        Picked.Clear();

        if (why != null)
        {
            DmOverlay.Show(why);
        }
    }

    // Called every frame (DmOverlay.Update).
    internal static void Update()
    {
        if (_mode == Mode.None)
        {
            return;
        }

        if (Gui.GameLocation == null)
        {
            Cancel(null);
            return;
        }

        if (!_clickReady && !Input.GetMouseButton(0))
        {
            _clickReady = true;
        }

        if (Input.GetKeyDown(KeyCode.Escape))
        {
            Cancel("Teleport cancelled.");
        }
    }

    // Left click on the map while teleporting. Returns true if used (it must not reach the game).
    internal static bool HandleMapClick(Cursor cursor, bool isMainClick)
    {
        if (_mode == Mode.None)
        {
            return false;
        }

        if (!isMainClick || !_clickReady)
        {
            return true;
        }

        if (_mode == Mode.PickCharacters)
        {
            var hovered = ServiceRepository.GetService<IGameLocationSelectionService>()?.HoveredCharacters;
            var character = hovered?.FirstOrDefault(c => c?.RulesetCharacter != null && !DmSideline.IsSidelined(c.RulesetCharacter));

            if (character == null)
            {
                DmOverlay.Show("No character under the mouse.");
                return true;
            }

            if (!Picked.Remove(character))
            {
                Picked.Add(character);
            }

            DmOverlay.Show($"{Picked.Count} picked - right-click when done, Esc to cancel.");
            return true;
        }

        // Destination
        if (cursor is not CursorLocation location || !location.HoveredLocationSectorID.IsValid)
        {
            DmOverlay.Show("No floor under the mouse - pick another spot.");
            return true;
        }

        var cell = location.HoveredLocation;
        var orientation = Picked[0].Orientation;

        DmNetwork.Send(DmNetwork.DmCommand.TeleportCharacters,
            Picked.Select(c => c.RulesetCharacter.Guid.ToString(CultureInfo.InvariantCulture)).ToArray(),
            new[] { cell.x, cell.y, cell.z },
            (int)orientation);

        Cancel(null);
        return true;
    }

    // Right click: picking -> choose destination; destination -> cancel.
    internal static bool HandleRightClick()
    {
        if (_mode == Mode.None)
        {
            return false;
        }

        if (_mode == Mode.PickCharacters)
        {
            StartDestination();
        }
        else
        {
            Cancel("Teleport cancelled.");
        }

        return true;
    }

    // Numbered markers over picked characters.
    internal static void OnGUI()
    {
        if (_mode == Mode.None || Picked.Count == 0)
        {
            return;
        }

        var camera = Camera.main;

        if (camera == null)
        {
            return;
        }

        _markStyle ??= new GUIStyle(GUI.skin.box) { fontSize = 22, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };

        for (var i = 0; i < Picked.Count; i++)
        {
            var cell = Picked[i].LocationPosition;
            var screen = camera.WorldToScreenPoint(new Vector3(cell.x + 0.5f, cell.y + 2.2f, cell.z + 0.5f));

            if (screen.z > 0)
            {
                GUI.Box(new Rect(screen.x - 18, Screen.height - screen.y - 18, 36, 36),
                    "T" + (i + 1).ToString(CultureInfo.InvariantCulture), _markStyle);
            }
        }
    }

    // ============================================================================================
    // Within this map: the move itself (every PC, at the scheduled tick)
    // ============================================================================================

    // quiet = no Misty Step effect and no "Teleported" message (a returning sidelined hero being placed).
    internal static IEnumerator TeleportAsync(string sender, string[] ids, int[] cell, int orientation, bool quiet = false)
    {
        try
        {
            Teleport(sender, ids, new int3(cell[0], cell[1], cell[2]), (LocationDefinitions.Orientation)orientation, quiet);
        }
        catch (Exception ex)
        {
            Main.Log("Teleport failed: " + ex);
            DmOverlay.Show("Teleport failed - see the log.");
        }

        yield break;
    }

    private static void Teleport(string sender, string[] ids, int3 destination, LocationDefinitions.Orientation orientation, bool quiet)
    {
        var characters = ServiceRepository.GetService<IGameLocationCharacterService>();
        var positioning = ServiceRepository.GetService<IGameLocationPositioningService>();
        var actions = ServiceRepository.GetService<IGameLocationActionService>();

        var all = characters.PartyCharacters.Concat(characters.GuestCharacters).Concat(characters.AllValidEntities)
            .Where(c => c?.RulesetCharacter != null)
            .Distinct()
            .ToList();

        // Keep the DM's pick order (same on every PC): the first lands on the clicked spot.
        var moving = ids
            .Select(id => ulong.Parse(id, CultureInfo.InvariantCulture))
            .Select(guid => all.FirstOrDefault(c => c.RulesetCharacter.Guid == guid))
            .Where(c => c != null)
            .ToList();

        foreach (var character in moving)
        {
            actions.StopCharacterActions(character, CharacterAction.InterruptionType.Kill);
        }

        var formation = characters.PartyFormation.FormationPositions;
        var moved = new List<string>();
        var failed = new List<string>();

        foreach (var character in moving)
        {
            if (!positioning.TryComputeFirstFormationPlacementPositions(character, destination, orientation, formation,
                    CellHelpers.PlacementMode.Station, out var position, 5, forceRealGround: true))
            {
                failed.Add(character.Name);
                continue;
            }

            if (!quiet)
            {
                PlayMistyStep(character);           // leaving
            }

            positioning.TeleportCharacter(character, position, orientation);

            if (!quiet)
            {
                PlayMistyStep(character);           // arriving
            }
            moved.Add(character.Name);
        }

        var text = $"Teleport by {sender} to {destination.x},{destination.y},{destination.z}: {string.Join(", ", moved)}" +
                   (failed.Count > 0 ? $"; no room for: {string.Join(", ", failed)}" : string.Empty);
        Main.Log(text);

        if (DmNetwork.IsHost && quiet)
        {
            DmOverlay.Show(failed.Count == 0
                ? $"{string.Join(", ", moved)} is back, where you clicked."
                : $"No room near that spot for {string.Join(", ", failed)} - they are back where they were sidelined.");
        }
        else if (DmNetwork.IsHost)
        {
            DmOverlay.Show(failed.Count == 0
                ? $"Teleported {moved.Count} character(s)."
                : $"Teleported {moved.Count}; no room near that spot for: {string.Join(", ", failed)}.");
        }
    }

    // Misty Step's own effect on the character (as when it casts the spell on itself).
    private static void PlayMistyStep(GameLocationCharacter character)
    {
        try
        {
            var misty = DatabaseRepository.GetDatabase<SpellDefinition>().GetElement("MistyStep", true);
            var particles = misty?.EffectDescription?.EffectParticleParameters;

            if (particles == null)
            {
                return;
            }

            var factory = ServiceRepository.GetService<IWorldLocationEntityFactoryService>();

            if (factory == null || !factory.TryFindWorldCharacter(character, out var world))
            {
                return;
            }

            var parameters = new ParticleSentParameters(world.GraphicsCharacter, "MistyStep");
            var center = Vector3.zero;
            var rotation = Quaternion.identity;
            ServiceRepository.GetService<IGameLocationPositioningService>().ComputeImpactCenterPositionAndRotation(character, ref center, ref rotation);
            parameters.ImpactPoint = center;
            parameters.ImpactRotation = rotation;
            parameters.Origin = center;
            parameters.Duration = 1f;

            GameObject prefab = null;

            foreach (var candidate in new[] { particles.CasterSelfParticle, particles.CasterParticle, particles.EffectParticle, particles.ImpactParticle })
            {
                if (candidate != null)
                {
                    prefab = candidate;
                    break;
                }
            }

            if (prefab != null)
            {
                WorldLocationPoolManager.GetElement(prefab, activeState: true).GetComponent<ParticleSetup>().Setup(parameters);
            }
        }
        catch (Exception ex)
        {
            Main.Log("Teleport visual failed (move still done): " + ex.Message);
        }
    }
}

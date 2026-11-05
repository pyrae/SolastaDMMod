using System;
using System.Collections;
using System.Collections.Generic;
using TA;
using TA.AI;

namespace SolastaDMMod;

// Spawning monsters in a way that stays in sync in multiplayer.
//
// Why UB's spawner desyncs (from reading the game code):
//   * It builds the monster object when you add it to the list in the UI. Building a monster
//     draws a number from the game's shared "deterministic" random generator, so the DM's PC
//     gets one draw ahead of everyone else, and every later die roll can differ.
//   * It then creates and places the monster on the DM's PC only, which gives it an ID the
//     other PCs never assign, so all later IDs differ too.
//
// What we do instead: the DM's PC only sends "spawn <monster> at <x,y,z>". Every PC then
// builds, creates and places the monster at the same game tick, in the same order, the same
// way the game's own "Spawn Encounter" gadget does it (FunctorSpawnEncounter), including the
// game's built-in multiplayer handshake for monsters that appear mid-game (runtimeSpawned).
// Outside combat it then starts the battle immediately with the DM's chosen surprise.
internal static class DmSpawn
{
    internal const string TestMonster = "Goblin";

    // How a fight starts when the DM spawns a monster outside combat.
    // (Inside combat the monster simply joins the battle; this setting is ignored.)
    internal enum SurpriseMode
    {
        NoSurprise = 0,
        PartySurprised = 1,
        MonstersSurprised = 2
    }

    // The DM's current choice. Only the DM's PC uses this; the choice is sent with each spawn.
    internal static SurpriseMode CurrentMode { get; private set; } = SurpriseMode.NoSurprise;

    internal static string Describe(SurpriseMode mode) => mode switch
    {
        SurpriseMode.PartySurprised => "party surprised",
        SurpriseMode.MonstersSurprised => "monsters surprised",
        _ => "no surprise"
    };

    internal static void CycleSurpriseMode()
    {
        CurrentMode = (SurpriseMode)(((int)CurrentMode + 1) % 3);
        DmOverlay.Show($"DM spawn surprise: {Describe(CurrentMode)} (Ctrl+Shift+U to spawn)");
    }

    // Our own encounter-id range so we never collide with the game's ids.
    private const long EncounterIdBase = 900000;
    private static long _spawnCounter;

    // --- DM side: decide what and where, then broadcast ----------------------

    internal static void RequestSpawn(string monsterName)
    {
        if (!DmNetwork.IsMultiplayer)
        {
            DmOverlay.Show("DM spawn: multiplayer only for now.");
            return;
        }

        if (!DmNetwork.IsHost)
        {
            DmOverlay.Show("DM spawn: only the host (DM) can spawn monsters.");
            return;
        }

        var locationService = ServiceRepository.GetService<IGameLocationService>();

        if (locationService?.GameLocation == null || !locationService.LocationIsReady)
        {
            DmOverlay.Show("DM spawn: not on a map.");
            return;
        }

        var monster = DatabaseRepository.GetDatabase<MonsterDefinition>()
            .GetElement(monsterName, allowFail: true);

        if (monster == null)
        {
            DmOverlay.Show($"DM spawn: monster '{monsterName}' not found.");
            return;
        }

        // Spot = where the DM's camera is looking (same choice as UB). Only the DM's PC
        // decides this; the numbers are sent to everyone so all PCs use the same spot.
        var camera = locationService.GameLocation.LastCameraPosition;
        var x = (int)camera.x;
        var z = (int)camera.z;

        _spawnCounter++;
        DmNetwork.Send(DmNetwork.DmCommand.SpawnMonster,
            monsterName, x, 0, z, EncounterIdBase + _spawnCounter, (int)CurrentMode);
    }

    // --- Every PC: runs at the scheduled tick ------------------------------

    internal static IEnumerator SpawnAsync(
        string sender, string monsterName, int x, int y, int z, long encounterId, SurpriseMode mode)
    {
        try
        {
            Spawn(sender, monsterName, new int3(x, y, z), encounterId, mode);
        }
        catch (Exception ex)
        {
            Main.Log("Spawn failed: " + ex);
            DmOverlay.Show("DM spawn failed - see the mod log.");
        }

        yield break;
    }

    private static void Spawn(string sender, string monsterName, int3 position, long encounterId, SurpriseMode mode)
    {
        var characterService = ServiceRepository.GetService<IGameLocationCharacterService>();
        var positioningService = ServiceRepository.GetService<IGameLocationPositioningService>();
        var battleService = ServiceRepository.GetService<IGameLocationBattleService>();
        var factionService = ServiceRepository.GetService<IGameFactionService>();

        var monsterDefinition = DatabaseRepository.GetDatabase<MonsterDefinition>()
            .GetElement(monsterName, allowFail: true);
        var hostile = DatabaseRepository.GetDatabase<FactionDefinition>()
            .GetElement("HostileMonsters", allowFail: true);
        var decisions = DatabaseRepository.GetDatabase<DecisionPackageDefinition>()
            .GetElement("GoblinCombatDecisions", allowFail: true)
            ?? DatabaseRepository.GetDatabase<DecisionPackageDefinition>()
                .GetElement("DefaultMeleeWithBackupRangeDecisions", allowFail: true);

        if (monsterDefinition == null || characterService == null || positioningService == null)
        {
            Main.Log($"Spawn skipped: monster or game services missing ({monsterName}).");
            return;
        }

        // 1. Build the monster. This is where the shared random generator is used, so it
        //    must happen here, on every PC, at the same tick - never earlier in the UI.
        var monster = new RulesetCharacterMonster(
            monsterDefinition, 0, new RuleDefinitions.SpawnOverrides(), GadgetDefinitions.CreatureSex.Male);

        if (hostile != null)
        {
            monster.SetBaseFaction(hostile);
        }

        var inBattle = battleService?.IsBattleInProgress ?? false;
        var side = factionService?.ComputeSide(monster.CurrentFaction, inBattle) ?? RuleDefinitions.Side.Enemy;

        // 2. Create it in the location. CreateCharacter assigns the monster's ID; because every
        //    PC does this at the same tick, every PC assigns the same ID.
        //    runtimeSpawned: true turns on the game's own multiplayer "everyone ready" handshake.
        var character = characterService.CreateCharacter(
            PlayerControllerManager.DmControllerId,
            monster,
            side,
            new GameLocationBehaviourPackage
            {
                BattleStartBehavior = GameLocationBehaviourPackage.BattleStartBehaviorType.DoNotRaiseAlarm,
                DecisionPackageDefinition = decisions,
                EncounterId = (ulong)encounterId
            },
            runtimeSpawned: true);

        // 3. Find a free spot near the requested position and place it there.
        var characters = new List<GameLocationCharacter> { character };
        var formation = new List<int3> { new(0, 0, 0) };
        var positions = new List<int3>();
        var sizes = new List<RulesetActor.SizeParameters>();

        positioningService.ComputeFormationPlacementPositions(
            characters, position, LocationDefinitions.Orientation.North, formation,
            CellHelpers.PlacementMode.Station, positions, sizes, 25);

        if (positions.Count == 0)
        {
            Main.Log($"Spawn: no free spot near {position}; {monsterName} (id {character.Guid}) was created but not placed.");
            DmOverlay.Show("DM spawn: no free spot near the camera - try another spot.");
            return;
        }

        positioningService.PlaceCharacter(characters[0], positions[0], LocationDefinitions.Orientation.North);
        character.RefreshActionPerformances();
        characterService.RevealCharacter(character);

        // 4. Outside combat: start the fight right now, with the DM's surprise choice, before
        //    the monster's AI can act on its own. (If the monster acts first, the game treats it
        //    as a surprise attack: party surprised and the monster forced to initiative 99.)
        //    This mirrors how the game starts its own placed encounters (GameLocationManager):
        //    everyone rolls initiative normally; surprise is decided up front.
        var fight = inBattle ? "joins the battle" : StartBattle(battleService, characterService, character, mode);

        // The log line both PCs should match on: same id, same cell.
        var text = $"DM spawn from {sender}: {monsterName} id {character.Guid} at {positions[0]} - {fight}";
        Main.Log(text);
        DmOverlay.Show(text);
    }

    private static string StartBattle(
        IGameLocationBattleService battleService,
        IGameLocationCharacterService characterService,
        GameLocationCharacter monster,
        SurpriseMode mode)
    {
        if (battleService == null || characterService == null)
        {
            return "no battle started (services missing)";
        }

        GameLocationCharacter hero = null;

        foreach (var partyCharacter in characterService.PartyCharacters)
        {
            if (GameLocationCharacter.IsValidCharacter(partyCharacter))
            {
                hero = partyCharacter;
                break;
            }
        }

        if (hero == null)
        {
            return "no battle started (no party member found)";
        }

        switch (mode)
        {
            case SurpriseMode.PartySurprised:
                battleService.TriggerBattleStart(monster, hero, surprised: true);
                break;
            case SurpriseMode.MonstersSurprised:
                battleService.TriggerBattleStart(hero, monster, surprised: true);
                break;
            default:
                battleService.TriggerBattleStart(hero, monster, surprised: false);
                break;
        }

        return $"battle started, {Describe(mode)}";
    }
}

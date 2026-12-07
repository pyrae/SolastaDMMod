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
    // How a fight starts when the DM spawns a monster outside combat.
    // (Inside combat the monster simply joins the battle; this setting is ignored.)
    internal enum SurpriseMode
    {
        NoSurprise = 0,
        PartySurprised = 1,
        MonstersSurprised = 2,
        NoFightYet = 3          // placed, no fight; it starts when they notice each other (surprise prompt)
    }

    // The DM's current choice. Only the DM's PC uses this; the choice is sent with each spawn.
    internal static SurpriseMode CurrentMode { get; private set; } = SurpriseMode.NoSurprise;

    internal static string Describe(SurpriseMode mode) => mode switch
    {
        SurpriseMode.PartySurprised => "party surprised",
        SurpriseMode.MonstersSurprised => "monsters surprised",
        SurpriseMode.NoFightYet => "no fight yet",
        _ => "no surprise"
    };

    internal static void SetMode(SurpriseMode mode) => CurrentMode = mode;

    // "Hidden (sneaking)": only with "No fight yet", outside combat (Pyrae, 2026-11-08).
    internal static bool Hidden { get; set; }

    // Our own encounter-id range so we never collide with the game's ids.
    private const long EncounterIdBase = 900000;
    private static long _spawnCounter;

    // --- DM side: decide what and where, then broadcast ----------------------

    // Called by the spawn menu.
    //   * "Place all": one cell, count N, exactCells = false -> the group spreads around that cell.
    //   * "One at a time": one cell per monster, exactCells = true -> each goes on its own cell
    //     (or the nearest free cell if that one is taken).
    internal static void RequestSpawn(string monsterName, int count, IList<int3> cells, bool exactCells)
    {
        if (!DmNetwork.IsMultiplayer || !DmNetwork.IsHost)
        {
            DmOverlay.Show("DM spawn: only the host (DM) can spawn monsters, in multiplayer.");
            return;
        }

        if (DatabaseRepository.GetDatabase<MonsterDefinition>().GetElement(monsterName, allowFail: true) == null)
        {
            DmOverlay.Show($"DM spawn: monster '{monsterName}' not found.");
            return;
        }

        if (cells == null || cells.Count == 0)
        {
            return;
        }

        count = Math.Max(1, Math.Min(DmSpawnMenu.MaxCount, exactCells ? cells.Count : count));
        _spawnCounter++;

        // Cells travel as one flat number list: x0, y0, z0, x1, y1, z1, ...
        var flat = new int[cells.Count * 3];

        for (var i = 0; i < cells.Count; i++)
        {
            flat[i * 3] = cells[i].x;
            flat[i * 3 + 1] = cells[i].y;
            flat[i * 3 + 2] = cells[i].z;
        }

        // Only the DM's PC decides what, how many and where; everyone gets the same numbers.
        DmNetwork.Send(DmNetwork.DmCommand.SpawnMonster,
            monsterName, flat, EncounterIdBase + _spawnCounter, (int)CurrentMode, count, exactCells,
            Hidden && CurrentMode == SurpriseMode.NoFightYet);
    }

    // --- Every PC: runs at the scheduled tick ------------------------------

    internal static IEnumerator SpawnAsync(
        string sender, string monsterName, int[] flatCells, long encounterId, SurpriseMode mode, int count, bool exactCells, bool hidden)
    {
        try
        {
            var cells = new List<int3>();

            for (var i = 0; i + 2 < flatCells.Length; i += 3)
            {
                cells.Add(new int3(flatCells[i], flatCells[i + 1], flatCells[i + 2]));
            }

            Spawn(sender, monsterName, cells, exactCells, encounterId, mode, count, hidden);
        }
        catch (Exception ex)
        {
            Main.Log("Spawn failed: " + ex);
            DmOverlay.Show("DM spawn failed - see the mod log.");
        }

        yield break;
    }

    // v0.24.3 Looks panel swap: one monster, at (or nearest free to) the spot, "No fight yet" outside combat
    // (in combat it joins the fight). Every PC, same tick.
    internal static void SpawnHere(string sender, string monsterName, int3 position, long encounterId, bool hidden) =>
        Spawn(sender, monsterName, new List<int3> { position }, true, encounterId, SurpriseMode.NoFightYet, 1, hidden);

    private static void Spawn(
        string sender, string monsterName, List<int3> cells, bool exactCells, long encounterId, SurpriseMode mode, int count, bool hidden)
    {
        var characterService = ServiceRepository.GetService<IGameLocationCharacterService>();
        var positioningService = ServiceRepository.GetService<IGameLocationPositioningService>();
        var battleService = ServiceRepository.GetService<IGameLocationBattleService>();
        var factionService = ServiceRepository.GetService<IGameFactionService>();

        var monsterDefinition = DatabaseRepository.GetDatabase<MonsterDefinition>()
            .GetElement(monsterName, allowFail: true);
        var hostile = DatabaseRepository.GetDatabase<FactionDefinition>()
            .GetElement("HostileMonsters", allowFail: true);
        // Each monster's own combat AI, chosen the way the game's "spawn encounter" gadget does
        // (custom maps prefer the monster's spawn override), with a generic fallback.
        var decisions = (Gui.GameLocation?.UserLocation != null ? monsterDefinition?.OverrideSpawnDecision : null)
            ?? monsterDefinition?.DefaultBattleDecisionPackage
            ?? DatabaseRepository.GetDatabase<DecisionPackageDefinition>()
                .GetElement("DefaultMeleeWithBackupRangeDecisions", allowFail: true);

        if (monsterDefinition == null || characterService == null || positioningService == null)
        {
            Main.Log($"Spawn skipped: monster or game services missing ({monsterName}).");
            return;
        }

        var inBattle = battleService?.IsBattleInProgress ?? false;
        var placed = new List<GameLocationCharacter>();
        var notPlaced = 0;

        // Every PC runs this same loop, in the same order, so every monster gets the same id
        // and the same cell everywhere. Each one takes the free cell nearest the clicked spot,
        // so a group spreads out around it.
        if (cells.Count == 0)
        {
            return;
        }

        for (var i = 0; i < count; i++)
        {
            // Where this monster should go: its own marked cell, or the group's clicked cell.
            var position = exactCells && i < cells.Count ? cells[i] : cells[0];

            // 1. Build the monster. This is where the shared random generator is used, so it
            //    must happen here, on every PC, at the same tick - never earlier in the UI.
            var monster = new RulesetCharacterMonster(
                monsterDefinition, 0, new RuleDefinitions.SpawnOverrides(), GadgetDefinitions.CreatureSex.Male);

            if (hostile != null)
            {
                monster.SetBaseFaction(hostile);
            }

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
                // Don't leave an invisible, unplaced monster in the game: remove it again.
                // Every PC reaches this same point for the same monster, so they all remove it.
                Main.Log($"Spawn: no free spot near {position}; removing {monsterName} (id {character.Guid}).");
                characterService.RemoveCharacterFromTheGame(character);
                notPlaced++;
                continue;
            }

            positioningService.PlaceCharacter(characters[0], positions[0], LocationDefinitions.Orientation.North);
            character.RefreshActionPerformances();
            characterService.RevealCharacter(character);
            placed.Add(character);
        }

        if (placed.Count > 0)
        {
            DmLooksPanel.LastPlaced = placed[placed.Count - 1].Guid;   // v0.24.3 Looks panel
        }

        if (placed.Count == 0)
        {
            DmOverlay.Show("DM spawn: no free spot there - try another spot.");
            return;
        }

        // 4. Outside combat: start the fight right now, with the DM's surprise choice, before
        //    the monster's AI can act on its own. (If the monster acts first, the game treats it
        //    as a surprise attack: party surprised and the monster forced to initiative 99.)
        //    This mirrors how the game starts its own placed encounters (GameLocationManager):
        //    everyone rolls initiative normally; surprise is decided up front.
        // Inside combat: join the fight at once (rolls initiative), the way summoned creatures do.
        // Otherwise the game only adds it when the current turn ends (Pyrae, 2026-11-08).
        if (inBattle)
        {
            JoinBattle(battleService.Battle, placed);
        }

        // "No fight yet" (outside combat): nothing starts; when monster and party notice each other the
        // DM gets the usual surprise prompt (DmSurprise). "Hidden": they spawn sneaking (DmHide).
        string fight;

        if (inBattle)
        {
            fight = placed.Count == 1 ? "joins the battle" : "join the battle";
        }
        else if (mode == SurpriseMode.NoFightYet)
        {
            if (hidden)
            {
                foreach (var monster in placed)
                {
                    monster.SetStealthy(true);
                }
            }

            fight = hidden ? "no fight yet, hidden (sneaking)" : "no fight yet";
        }
        else
        {
            fight = StartBattle(battleService, characterService, placed[0], mode);
        }

        var skipped = notPlaced > 0 ? $" ({notPlaced} had no room)" : string.Empty;
        var text = $"DM spawn from {sender}: {placed.Count} x {monsterName} - {fight}{skipped}";
        Main.Log(text);
        DmOverlay.Show(text);
    }

    private static readonly System.Reflection.MethodInfo IntroduceNewContender =
        HarmonyLib.AccessTools.Method(typeof(GameLocationBattle), "IntroduceNewContender");

    private static void JoinBattle(GameLocationBattle battle, List<GameLocationCharacter> monsters)
    {
        if (battle == null || IntroduceNewContender == null)
        {
            return;
        }

        foreach (var monster in monsters)
        {
            if (monster.Side == RuleDefinitions.Side.Enemy && !battle.InitiativeSortedContenders.Contains(monster))
            {
                IntroduceNewContender.Invoke(battle, new object[] { monster, null });
            }
        }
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

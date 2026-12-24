using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using TA.AI;
using UnityEngine;

namespace SolastaDMMod;

// Travel encounters on the campaign map (v0.21.0, Pyrae 2026-11-25).
//
// What the DM gets:
//   * Toolbar travel row (campaign map only): "Random encounters rolling / OFF" flips the game's own
//     "Disable random encounters" setting (the same setting as in the game's Settings screen; the
//     game saves it with the save and sends the host's change to every PC). "Fight now" starts an
//     encounter while the party travels.
//   * Every travel encounter - the game's own random roll or Fight now - first stops the party and
//     opens the DM menu's Travel tab, PRE-FILLED: the fight (the game's roll, or a roll of the road's
//     table), the fight map (one of the road's fight maps) and the surprise result. "Fight now" in the
//     panel goes with those; clicking an item changes it first: another fight from the road's table or
//     custom monsters, another of the road's fight maps, Party surprised / Monsters surprised / Normal
//     roll. "No fight" lets the party travel on. Players see "ENCOUNTER - DM" meanwhile.
//   * After Fight now the game's own encounter window appears for everyone as usual (Fight, or
//     Ambush / Avoid when the monsters are surprised; only the host can press them - game rule).
//
// How (game code read 2026-11-25, see claude/travel-encounters-research-1125.md):
//   * The game's encounter roll runs on every PC at the same travel hour with the shared random
//     numbers, then raises IGameService.GameEncounterRequested, which only the game's
//     EncounterRequestModal listens to. A prefix on that handler holds the encounter on every PC.
//   * Fight now: the host's own picks; one synced command (TravelHold) stops the party on every PC
//     (the game's own local "interrupt", as its Interrupt command does).
//   * The DM's final choice goes out as ONE synced command with names and the surprise result already
//     decided - the PCs draw no shared random numbers here, so they can't fall out of step. Every PC
//     builds the same encounter and hands it to the game's encounter window.
//   * Custom monsters: an encounter "DMEncounter_Custom" in the game's database (registered at
//     start-up so a save made during such a fight loads again), filled with the DM's monsters the way
//     the Dungeon Maker builds its own encounters (UserEncounter.CreateEncounterDefinition).
internal static class DmTravel
{
    internal const string CustomEncounterName = "DMEncounter_Custom";
    private const string PlacementDecision = "EncounterSpawn_PackMedium";   // Dungeon Maker's default

    private enum SurprisePick
    {
        PartySurprised = 0,
        MonstersSurprised = 1,
        NormalRoll = 2
    }

    // --- Every PC ---------------------------------------------------------------------------
    internal static bool Pending { get; private set; }
    private static bool _sawInterrupted;
    private static bool _releasing;   // our own hand-over to the game's encounter window

    // --- Host (DM) panel --------------------------------------------------------------------
    private static string _source = string.Empty;
    private static EncounterDefinition _encounter;                 // fight from the table (null when custom)
    private static bool _useCustom;
    private static readonly List<CustomLine> Custom = new();
    private static LocationDefinition _map;
    private static SurprisePick _surprise = SurprisePick.NormalRoll;
    private static EncounterDefinitions.SurpriseOutcome _rolled = EncounterDefinitions.SurpriseOutcome.NoSurprise;
    private static string _rollText = string.Empty;
    private static int _section;                                   // 0 none, 1 table, 2 custom, 3 fight maps
    private static Vector2 _scroll;
    private static bool _anyMap;                                   // fight map list: all fight maps, not just the road's
    private static bool _sent;

    private sealed class CustomLine
    {
        public string Name;
        public string Title;
        public int Count;
    }

    private static MethodInfo _modalHandler;

    // The custom monster picker is showing (the DM menu then draws the filter dropdowns).
    internal static bool PickerShown => Pending && _section == 2 && OnCampaignMap;

    // ========================================================================================
    // State helpers
    // ========================================================================================

    internal static bool OnCampaignMap
    {
        get
        {
            try
            {
                return Gui.Game != null && Gui.Game.FiniteStateMachine?.CurrentState is GameState_CampaignMap;
            }
            catch (Exception ex)
            {
                DmErrors.Report("Travel", "finding the campaign map", ex);
                return false;
            }
        }
    }

    private static GameCampaignParty Party => Gui.GameCampaign?.Party;

    private static bool Travelling => Party is { InTravel: true, CurrentSegment: not null };

    internal static bool CanFightNow =>
        DmNetwork.DmTools && DmNetwork.IsHost && OnCampaignMap && Travelling && !Pending && !_sent;

    internal static bool RollsOff => ServiceRepository.GetService<IGameSettingsService>()?.DisableRandomEncounters ?? false;

    // ========================================================================================
    // Roll switch (host): the game's own "Disable random encounters", changed the way the game's
    // Settings screen does it, so the game sends it to every PC and saves it with the game.
    // ========================================================================================

    internal static void ToggleRolls()
    {
        if (!DmNetwork.DmTools || !DmNetwork.IsHost)
        {
            return;
        }

        var settings = ServiceRepository.GetService<IGameSettingsService>();

        if (settings == null)
        {
            return;
        }

        var off = !settings.DisableRandomEncounters;

        try
        {
            settings.PrepareSettingsApplication();
            settings.DisableRandomEncounters = off;
            settings.SettingsChanged();
        }
        finally
        {
            settings.CompleteSettingsApplication();
        }

        Main.Log("Random travel encounters " + (off ? "OFF" : "rolling") + " (DM)");
        DmOverlay.Show(off ? "Random travel encounters: OFF (Fight now still works)." : "Random travel encounters: rolling.");
    }

    // ========================================================================================
    // Every PC: hold the game's own encounter (prefix on EncounterRequestModal.GameEncounterRequested)
    // ========================================================================================

    // Returns false to keep the game's encounter window shut (held for the DM).
    internal static bool OnGameEncounter(EncounterParametersDescription encounterParams)
    {
        if (_releasing || !DmNetwork.DmTools || encounterParams?.EncounterDefinition == null
            || encounterParams.EncounterDefinition.Type != EncounterDefinitions.Type.Battle)
        {
            return true;
        }

        if (Pending)
        {
            Main.Log("Travel encounter rolled while another waits for the DM - dropped");
            return false;
        }

        StartPending();

        if (DmNetwork.IsHost)
        {
            _encounter = encounterParams.EncounterDefinition;
            _useCustom = false;
            Custom.Clear();
            _map = encounterParams.LocationDefinition;
            _surprise = SurprisePick.NormalRoll;
            _rolled = encounterParams.SurpriseOutcome;
            _rollText = "the game's roll";
            _source = "The game rolled this encounter.";
            OpenPanel();
        }

        Main.Log("Travel encounter held for the DM: " + encounterParams.EncounterDefinition.Name);
        return false;
    }

    private static void StartPending()
    {
        Pending = true;
        _sawInterrupted = false;
        _sent = false;
        _section = 0;
    }

    private static void OpenPanel()
    {
        DmSpawnMenu.OpenOnTab(DmSpawnMenu.TravelTab);
    }

    // Called every frame (DmOverlay.Update).
    internal static void Update()
    {
        if (!OnCampaignMap)
        {
            if (Pending || _sent)
            {
                ResetLocal();
            }

            return;
        }

        if (!Pending)
        {
            return;
        }

        // The host pressed the game's own Resume while the choice was open: no fight.
        var scheduler = Party?.TravelScheduler;

        if (scheduler == null)
        {
            return;
        }

        if (scheduler.Interrupted)
        {
            _sawInterrupted = true;
        }
        else if (_sawInterrupted)
        {
            Main.Log("Travel resumed while an encounter waited for the DM - no fight");
            ResetLocal();
        }
    }

    internal static void ResetLocal()
    {
        Pending = false;
        _sent = false;
        _sawInterrupted = false;
    }

    // ========================================================================================
    // Host: Fight now (toolbar or panel while nothing waits)
    // ========================================================================================

    internal static void RequestFightNow()
    {
        if (!CanFightNow)
        {
            if (OnCampaignMap && !Travelling)
            {
                DmOverlay.Show("Fight now: only while the party travels on a road.");
            }

            return;
        }

        PrefillFromTable();
        _source = "You started this encounter (rolled from this road's table - change anything you like).";
        DmNetwork.Send(DmNetwork.DmCommand.TravelHold);
    }

    // Every PC: stop the party and wait for the DM (same as the game's own Interrupt command).
    internal static IEnumerator HoldAsync(string sender)
    {
        if (!OnCampaignMap || Pending || !Travelling)
        {
            yield break;
        }

        Party.TravelScheduler.SetInterrupted(true);
        StartPending();
        Main.Log($"Travel encounter started by {sender} - waiting for the DM");

        if (DmNetwork.IsHost)
        {
            OpenPanel();
        }
    }

    // Host: the road's table, a fight map and a surprise roll (own random numbers, host only).
    private static void PrefillFromTable()
    {
        _useCustom = false;
        Custom.Clear();
        _encounter = RollTable();
        _map = RollMap(_encounter);
        _surprise = SurprisePick.NormalRoll;
        RollSurprise();
    }

    private static List<EncounterOccurenceDescription> TableEntries()
    {
        var table = Party?.CurrentSegment?.BiomeDefinition?.EncounterTable;
        return table?.EncounterOccurences?.Where(o => o?.EncounterDefinition != null).ToList() ?? new List<EncounterOccurenceDescription>();
    }

    // The road's challenge range, worked out as the game does (GameTravelScheduler.ExecuteEncounter).
    private static (int Min, int Max) ChallengeRange()
    {
        var segment = Party.CurrentSegment;
        var partyCr = Mathf.RoundToInt(Party.ChallengeRating);
        var isStatic = segment.ChallengeRatingMode == GameCampaignDefinitions.ChallengeRatingMode.Static;
        return isStatic
            ? (segment.MinChallengeRating, segment.MaxChallengeRating)
            : (segment.MinChallengeRating + partyCr, segment.MaxChallengeRating + partyCr);
    }

    private static bool InRange(EncounterDefinition encounter)
    {
        var (min, max) = ChallengeRange();
        return encounter.ChallengeRating >= min && encounter.ChallengeRating <= max;
    }

    // Weighted roll like EncounterTableDefinition.RollEncounter; nothing in range -> the whole table.
    private static EncounterDefinition RollTable()
    {
        var entries = TableEntries();
        var pool = entries.Where(o => InRange(o.EncounterDefinition) && o.Weight > 0).ToList();

        if (pool.Count == 0)
        {
            pool = entries.Where(o => o.Weight > 0).ToList();
        }

        var total = pool.Sum(o => o.Weight);

        if (total <= 0)
        {
            return null;
        }

        var pick = UnityEngine.Random.Range(0, total);

        foreach (var entry in pool)
        {
            if (pick < entry.Weight)
            {
                return entry.EncounterDefinition;
            }

            pick -= entry.Weight;
        }

        return pool[pool.Count - 1].EncounterDefinition;
    }

    // The road's fight maps (biome encounter locations) minus the fight's blacklist.
    private static List<LocationDefinition> FightMaps(EncounterDefinition encounter)
    {
        var all = Party?.CurrentSegment?.BiomeDefinition?.EncounterLocations ?? new List<LocationDefinition>();
        var blacklist = encounter?.LocationBlacklist;
        return all.Where(l => l != null && (blacklist == null || !blacklist.Contains(l))).ToList();
    }

    private static LocationDefinition RollMap(EncounterDefinition encounter)
    {
        if (encounter?.LocationOverride != null)
        {
            return encounter.LocationOverride;
        }

        var maps = FightMaps(encounter);
        return maps.Count == 0 ? null : maps[UnityEngine.Random.Range(0, maps.Count)];
    }

    // The game's surprise roll (GameTravelScheduler.RollSurprise, RandomRoll): best party Perception
    // (+ travel pace modifier while moving) vs the monsters' best perception, d20 each; more than 5
    // apart decides. Party surprised only if every hero can be surprised. Host only, own dice.
    private static void RollSurprise()
    {
        var monsters = CurrentMonsters();

        if (monsters.Count == 0)
        {
            _rolled = EncounterDefinitions.SurpriseOutcome.NoSurprise;
            _rollText = "no monsters picked yet";
            return;
        }

        var monsterBest = monsters.Max(m => m.ComputePerceptionScore());
        var heroes = Heroes();
        var partyBest = heroes.Count == 0 ? 0 : heroes.Max(h => h.ComputeBaseAbilityCheckBonus("Wisdom", null, "Perception"));
        var canBeSurprised = heroes.All(CanBeSurprised);
        var scheduler = Party?.TravelScheduler;

        if (scheduler is { IsNavigating: true } && Party.TravelPace != null)
        {
            partyBest += Party.TravelPace.PerceptionModifier;
        }

        var partyRoll = UnityEngine.Random.Range(1, 21);
        var monsterRoll = UnityEngine.Random.Range(1, 21);
        var party = partyRoll + partyBest;
        var foes = monsterRoll + monsterBest;

        _rolled = party > foes + 5 ? EncounterDefinitions.SurpriseOutcome.EnemySurprised
            : canBeSurprised && foes > party + 5 ? EncounterDefinitions.SurpriseOutcome.PartySurprised
            : EncounterDefinitions.SurpriseOutcome.NoSurprise;
        _rollText = $"party {partyRoll}{Signed(partyBest)} = {party}  vs  monsters {monsterRoll}{Signed(monsterBest)} = {foes}";
    }

    private static string Signed(int value) => value >= 0 ? "+" + value.ToString(CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture);

    private static bool CanBeSurprised(RulesetCharacterHero hero)
    {
        hero.EnumerateFeaturesToBrowse<FeatureDefinitionPerceptionAffinity>(hero.FeaturesToBrowse);
        return !hero.FeaturesToBrowse.OfType<FeatureDefinitionPerceptionAffinity>().Any(f => f.CannotBeSurprised);
    }

    private static List<RulesetCharacterHero> Heroes() =>
        Party?.CharactersList?
            .Select(c => c?.RulesetCharacter as RulesetCharacterHero)
            .Where(h => h != null && !h.IsDeadOrDyingOrUnconscious)
            .ToList() ?? new List<RulesetCharacterHero>();

    private static List<MonsterDefinition> CurrentMonsters()
    {
        if (_useCustom)
        {
            var db = DatabaseRepository.GetDatabase<MonsterDefinition>();
            return Custom.Select(c => db.GetElement(c.Name, allowFail: true)).Where(m => m != null).ToList();
        }

        return _encounter?.MonsterOccurences?.Where(o => o?.MonsterDefinition != null).Select(o => o.MonsterDefinition).ToList()
               ?? new List<MonsterDefinition>();
    }

    // ========================================================================================
    // Host: send the DM's choice / no fight
    // ========================================================================================

    private static EncounterDefinitions.SurpriseOutcome ChosenOutcome => _surprise switch
    {
        SurprisePick.PartySurprised => EncounterDefinitions.SurpriseOutcome.PartySurprised,
        SurprisePick.MonstersSurprised => EncounterDefinitions.SurpriseOutcome.EnemySurprised,
        _ => _rolled
    };

    private static bool ReadyToFight =>
        Pending && !_sent && _map != null && (_useCustom ? Custom.Count > 0 : _encounter != null);

    private static void RequestFight()
    {
        if (!ReadyToFight)
        {
            return;
        }

        _sent = true;
        DmNetwork.Send(DmNetwork.DmCommand.TravelFight,
            _useCustom ? 1 : 0,
            _useCustom ? string.Empty : _encounter.Name,
            Custom.Select(c => c.Name).ToArray(),
            Custom.Select(c => c.Count).ToArray(),
            _map.Name,
            (int)ChosenOutcome);
    }

    private static void RequestNoFight()
    {
        if (!Pending || _sent)
        {
            return;
        }

        _sent = true;
        DmNetwork.Send(DmNetwork.DmCommand.TravelCancel);
    }

    // ========================================================================================
    // Every PC: the DM's choice (same tick, same result everywhere)
    // ========================================================================================

    internal static IEnumerator FightAsync(string sender, int kind, string encounterName, string[] monsters, int[] counts,
        string mapName, int outcome)
    {
        if (!Pending || !OnCampaignMap)
        {
            _sent = false;
            yield break;
        }

        try
        {
            var encounter = kind == 1
                ? BuildCustom(monsters, counts)
                : DatabaseRepository.GetDatabase<EncounterDefinition>().GetElement(encounterName, allowFail: true);
            var map = DatabaseRepository.GetDatabase<LocationDefinition>().GetElement(mapName, allowFail: true);

            if (encounter == null || map == null)
            {
                Main.Log($"Travel encounter: '{encounterName}' / map '{mapName}' not found - nothing started");
                _sent = false;

                if (DmNetwork.IsHost)
                {
                    DmOverlay.Show("Travel encounter: that fight or fight map wasn't found - pick again.");
                }

                yield break;
            }

            var parameters = new EncounterParametersDescription
            {
                EncounterDefinition = encounter,
                LocationDefinition = map,
                PartyNavigating = Party.TravelScheduler.IsNavigating,
                SurpriseOutcome = (EncounterDefinitions.SurpriseOutcome)outcome
            };

            FillStatuses(parameters);
            Pending = false;
            _sent = false;
            ShowGameWindow(parameters);
            Main.Log($"Travel encounter by {sender}: {encounter.Name} on {map.Name}, {(EncounterDefinitions.SurpriseOutcome)outcome}");
        }
        catch (Exception ex)
        {
            Main.Log("Travel encounter failed: " + ex);
            _sent = false;
        }
    }

    internal static IEnumerator CancelAsync(string sender)
    {
        if (!Pending)
        {
            _sent = false;
            yield break;
        }

        ResetLocal();

        if (OnCampaignMap)
        {
            Party?.TravelScheduler?.SetInterrupted(false);   // as the game's own Resume command
        }

        Main.Log($"Travel encounter: no fight ({sender}) - travel goes on");
    }

    // Hero statuses for the encounter window, decided without random numbers (the game's own
    // RollSurprise rules: surprised party -> sleepers Asleep, others Surprised; monsters surprised ->
    // the best-Perception hero spots them; otherwise everyone Aware).
    private static void FillStatuses(EncounterParametersDescription parameters)
    {
        var heroes = Heroes();
        var guests = Party.GuestCharactersList?
            .Select(c => c?.RulesetCharacter)
            .Where(c => c != null && !c.IsDeadOrDyingOrUnconscious)
            .ToList() ?? new List<RulesetCharacter>();
        RulesetCharacterHero spotter = null;

        if (parameters.SurpriseOutcome == EncounterDefinitions.SurpriseOutcome.EnemySurprised && heroes.Count > 0)
        {
            var best = int.MinValue;

            foreach (var hero in heroes)
            {
                var bonus = hero.ComputeBaseAbilityCheckBonus("Wisdom", null, "Perception");

                if (bonus > best)
                {
                    best = bonus;
                    spotter = hero;
                }
            }
        }

        foreach (var hero in heroes)
        {
            parameters.StatusByCharacter[hero] = parameters.SurpriseOutcome switch
            {
                EncounterDefinitions.SurpriseOutcome.PartySurprised => hero.RemainingSleepHours > 0
                    ? EncounterDefinitions.CharacterStatus.Asleep
                    : EncounterDefinitions.CharacterStatus.Surprised,
                _ => hero == spotter ? EncounterDefinitions.CharacterStatus.Spotter : EncounterDefinitions.CharacterStatus.Aware
            };
        }

        foreach (var guest in guests)
        {
            parameters.StatusByCharacter[guest] = parameters.SurpriseOutcome == EncounterDefinitions.SurpriseOutcome.PartySurprised
                ? EncounterDefinitions.CharacterStatus.Surprised
                : EncounterDefinitions.CharacterStatus.Aware;
        }
    }

    // The game's encounter window, exactly as the game's own encounters open it.
    private static void ShowGameWindow(EncounterParametersDescription parameters)
    {
        var modal = Gui.GuiService.GetScreen<EncounterRequestModal>();
        _modalHandler ??= AccessTools.Method(typeof(EncounterRequestModal), "GameEncounterRequested");

        _releasing = true;

        try
        {
            _modalHandler.Invoke(modal, new object[] { parameters });
        }
        finally
        {
            _releasing = false;
        }
    }

    // Custom monsters: our database encounter refilled with the DM's monsters (identical on every PC).
    private static EncounterDefinition BuildCustom(string[] monsters, int[] counts)
    {
        var encounter = RegisterCustom();
        var monsterDb = DatabaseRepository.GetDatabase<MonsterDefinition>();
        var placement = DatabaseRepository.GetDatabase<DecisionPackageDefinition>().GetElement(PlacementDecision, allowFail: true);
        var titles = new List<string>();

        encounter.MonsterOccurences.Clear();

        for (var i = 0; i < monsters.Length && i < counts.Length; i++)
        {
            var monster = monsterDb.GetElement(monsters[i], allowFail: true);

            if (monster == null || counts[i] < 1)
            {
                continue;
            }

            encounter.MonsterOccurences.Add(new MonsterOccurenceDescription
            {
                MonsterDefinition = monster,
                Number = counts[i],
                EncounterPlacementDecision = placement
            });
            titles.Add($"{counts[i]} x {LocalizedTitle(monster.GuiPresentation, monster.Name)}");
        }

        encounter.GuiPresentation.Title = string.Join(", ", titles);
        return encounter.MonsterOccurences.Count == 0 ? null : encounter;
    }

    // Registered once the game database is loaded (start-up), so a save made during a custom fight,
    // which names its encounter, loads again. Empty until the DM fills it.
    internal static EncounterDefinition RegisterCustom()
    {
        var db = DatabaseRepository.GetDatabase<EncounterDefinition>();

        if (db == null)
        {
            return null;
        }

        if (db.TryGetElement(CustomEncounterName, out var existing))
        {
            return existing;
        }

        var encounter = ScriptableObject.CreateInstance<EncounterDefinition>();
        encounter.name = CustomEncounterName;
        Traverse.Create(encounter).Field("guid").SetValue(MakeGuid(CustomEncounterName));

        if (encounter.GuiPresentation == null)
        {
            Traverse.Create(encounter).Field("guiPresentation").SetValue(new GuiPresentation());
        }

        encounter.Type = EncounterDefinitions.Type.Battle;
        encounter.GuiPresentation.Title = "Custom encounter";
        db.Add(encounter);
        return encounter;
    }

    private static string MakeGuid(string name)
    {
        using var md5 = MD5.Create();
        return new Guid(md5.ComputeHash(Encoding.UTF8.GetBytes("SolastaDMMod/" + name))).ToString();
    }

    private static string LocalizedTitle(GuiPresentation presentation, string fallback)
    {
        try
        {
            var title = presentation == null ? null : Gui.Localize(presentation.Title);
            return string.IsNullOrWhiteSpace(title) || title.Contains("/&") ? fallback : title.Trim();
        }
        catch
        {
            // Safe to ignore: only a name is missing, and the game's internal name is shown instead.
            return fallback;
        }
    }

    // ========================================================================================
    // Host: the Travel tab of the DM menu
    // ========================================================================================

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        if (!OnCampaignMap)
        {
            GUILayout.Label("Travel encounters work on the campaign map. On a map, use the other tabs.", labelStyle);
            GUILayout.FlexibleSpace();
            return;
        }

        if (!Pending)
        {
            DrawIdle(labelStyle, buttonStyle);
            return;
        }

        GUILayout.BeginVertical(GUI.skin.box);
        GUILayout.Label("ENCOUNTER - the party has stopped; players see \"ENCOUNTER - DM\". " + _source, labelStyle);
        GUILayout.Label("Fight now goes with what is shown. Click an item to change it first.", labelStyle);
        GUILayout.EndVertical();
        GUILayout.Space(6);

        GUI.enabled = !_sent;

        // 1. The fight
        GUILayout.BeginHorizontal();
        GUILayout.Label("Fight:", labelStyle, GUILayout.Width(120), GUILayout.Height(36));

        if (GUILayout.Button(FightText() + "  ▾", buttonStyle, GUILayout.ExpandWidth(true), GUILayout.Height(36)))
        {
            _section = _section == 1 ? 0 : 1;
        }

        if (GUILayout.Button(_section == 2 ? "Custom monsters ▴" : "Custom monsters...", buttonStyle, GUILayout.Width(220), GUILayout.Height(36)))
        {
            _section = _section == 2 ? 0 : 2;
        }

        GUILayout.EndHorizontal();

        // 2. The fight map
        GUILayout.BeginHorizontal();
        GUILayout.Label("Fight map:", labelStyle, GUILayout.Width(120), GUILayout.Height(36));

        if (GUILayout.Button((_map == null ? "(none - pick one)" : LocalizedTitle(_map.GuiPresentation, _map.Name)) + "  ▾",
                buttonStyle, GUILayout.ExpandWidth(true), GUILayout.Height(36)))
        {
            _section = _section == 3 && !_anyMap ? 0 : 3;   // this road's fight maps
            _anyMap = false;
            _scroll = Vector2.zero;
        }

        // Pyrae 11-26: beside the map, like "Custom monsters..." beside the fight.
        if (GUILayout.Button(_section == 3 && _anyMap ? "Any fight map ▴" : "Any fight map...", buttonStyle, GUILayout.Width(220), GUILayout.Height(36)))
        {
            _section = _section == 3 && _anyMap ? 0 : 3;
            _anyMap = true;
            _scroll = Vector2.zero;
        }

        GUILayout.EndHorizontal();

        // 3. Surprise
        GUILayout.BeginHorizontal();
        GUILayout.Label("Surprise:", labelStyle, GUILayout.Width(120), GUILayout.Height(36));
        var labels = new[] { "Party surprised", "Monsters surprised", "Normal roll: " + OutcomeText(_rolled) };
        var picked = GUILayout.Toolbar((int)_surprise, labels, buttonStyle, GUILayout.ExpandWidth(true), GUILayout.Height(36));

        if (picked != (int)_surprise)
        {
            _surprise = (SurprisePick)picked;
        }

        if (GUILayout.Button("Roll again", buttonStyle, GUILayout.Width(140), GUILayout.Height(36)))
        {
            RollSurprise();
            _surprise = SurprisePick.NormalRoll;
        }

        GUILayout.EndHorizontal();
        GUILayout.Label("     Normal roll: " + _rollText, labelStyle);

        GUILayout.Space(6);

        switch (_section)
        {
            case 1:
                DrawTableList(labelStyle, buttonStyle);
                break;
            case 2:
                DrawCustom(labelStyle, buttonStyle);
                break;
            case 3:
                DrawMapList(labelStyle);
                break;
            default:
                GUILayout.FlexibleSpace();
                break;
        }

        GUILayout.Space(6);
        GUILayout.BeginHorizontal();
        GUI.enabled = ReadyToFight;

        if (GUILayout.Button(_sent ? "Starting..." : "Fight now", buttonStyle, GUILayout.Width(220), GUILayout.Height(40)))
        {
            RequestFight();
        }

        GUI.enabled = !_sent;
        GUILayout.Space(16);

        if (GUILayout.Button("No fight - travel on", buttonStyle, GUILayout.Width(240), GUILayout.Height(40)))
        {
            RequestNoFight();
        }

        GUI.enabled = true;
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
    }

    private static void DrawIdle(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        GUILayout.Label("Random encounters: " + (RollsOff ? "OFF (the game does not roll; Fight now still works)." : "rolling (each one stops here for you first)."), labelStyle);
        GUILayout.Label(Travelling ? "The party is travelling." : "The party is not travelling - Fight now works on a road.", labelStyle);
        GUILayout.Space(8);
        GUILayout.BeginHorizontal();

        if (GUILayout.Button(RollsOff ? "Turn random encounters ON" : "Turn random encounters OFF", buttonStyle, GUILayout.Width(320), GUILayout.Height(40)))
        {
            ToggleRolls();
        }

        GUI.enabled = CanFightNow;

        if (GUILayout.Button("Fight now", buttonStyle, GUILayout.Width(220), GUILayout.Height(40)))
        {
            RequestFightNow();
        }

        GUI.enabled = true;
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
        GUILayout.FlexibleSpace();
    }

    private static string FightText()
    {
        if (_useCustom)
        {
            return Custom.Count == 0 ? "Custom: (no monsters yet)" : "Custom: " + string.Join(", ", Custom.Select(c => $"{c.Count} x {c.Title}"));
        }

        return _encounter == null ? "(none - pick one)" : EncounterText(_encounter);
    }

    private static string EncounterText(EncounterDefinition encounter)
    {
        var monsters = encounter.MonsterOccurences?
            .Where(o => o?.MonsterDefinition != null)
            .Select(o => $"{o.Number} x {LocalizedTitle(o.MonsterDefinition.GuiPresentation, o.MonsterDefinition.Name)}") ?? Enumerable.Empty<string>();
        return $"{LocalizedTitle(encounter.GuiPresentation, encounter.Name)}  (CR {encounter.ChallengeRating}: {string.Join(", ", monsters)})";
    }

    private static string OutcomeText(EncounterDefinitions.SurpriseOutcome outcome) => outcome switch
    {
        EncounterDefinitions.SurpriseOutcome.PartySurprised => "party surprised",
        EncounterDefinitions.SurpriseOutcome.EnemySurprised => "monsters surprised",
        _ => "no surprise"
    };

    private static void FightChanged()
    {
        if (_surprise == SurprisePick.NormalRoll)
        {
            RollSurprise();
        }

        // Keep the fight map unless the new fight can't use it.
        var maps = FightMaps(_useCustom ? null : _encounter);

        if (!_useCustom && _encounter?.LocationOverride != null)
        {
            _map = _encounter.LocationOverride;
        }
        else if (_map == null || (!maps.Contains(_map) && (_useCustom || _encounter?.LocationBlacklist == null || _encounter.LocationBlacklist.Contains(_map))))
        {
            _map = RollMap(_useCustom ? null : _encounter);
        }
    }

    private static void DrawTableList(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        var entries = TableEntries();
        var (min, max) = ChallengeRange();

        GUILayout.BeginHorizontal();
        GUILayout.Label($"This road's table (challenge {min}-{max}; weight = how often the game picks it):", labelStyle);
        GUILayout.FlexibleSpace();

        if (GUILayout.Button("Roll the table", buttonStyle, GUILayout.Width(180), GUILayout.Height(32)))
        {
            _useCustom = false;
            _encounter = RollTable();
            FightChanged();
            _section = 0;
        }

        GUILayout.EndHorizontal();
        _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));

        if (entries.Count == 0)
        {
            GUILayout.Label("This road has no encounter table - use Custom monsters.", labelStyle);
        }

        foreach (var entry in entries)
        {
            var selected = !_useCustom && entry.EncounterDefinition == _encounter;
            var note = InRange(entry.EncounterDefinition) ? string.Empty : "   (outside this road's challenge range)";

            // Button rows like the other DM lists (v0.21.6).
            if (DmSpawnMenu.ListRow(EncounterText(entry.EncounterDefinition) + note + $"   |  weight {entry.Weight}", selected, true, out _) > 0)
            {
                _useCustom = false;
                _encounter = entry.EncounterDefinition;
                FightChanged();
                _section = 0;
            }
        }

        GUILayout.EndScrollView();
    }

    private static void DrawCustom(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        GUILayout.Label("Custom monsters - click a monster below to add it; - / + change how many.", labelStyle);

        // The picked monsters (a line that drops to 0 is removed after drawing, so this pass draws
        // the same controls it laid out)
        CustomLine emptied = null;

        foreach (var line in Custom)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(line.Title, labelStyle, GUILayout.ExpandWidth(true));

            if (GUILayout.Button("-", buttonStyle, GUILayout.Width(40), GUILayout.Height(30)))
            {
                line.Count--;

                if (line.Count < 1)
                {
                    emptied = line;
                }

                CustomChanged();
            }

            GUILayout.Label(line.Count.ToString(CultureInfo.InvariantCulture), labelStyle, GUILayout.Width(40));

            if (GUILayout.Button("+", buttonStyle, GUILayout.Width(40), GUILayout.Height(30)))
            {
                line.Count = Math.Min(DmSpawnMenu.MaxCount, line.Count + 1);
                CustomChanged();
            }

            GUILayout.EndHorizontal();
        }

        if (emptied != null)
        {
            Custom.Remove(emptied);
            CustomChanged();
        }

        // The Spawn monsters tab's own search, filters and list (shared): a click adds the monster.
        DmSpawnMenu.DrawMonsterPicker(Event.current, (name, title) =>
        {
            var line = Custom.FirstOrDefault(c => c.Name == name);

            if (line == null)
            {
                Custom.Add(new CustomLine { Name = name, Title = title, Count = 1 });
            }
            else
            {
                line.Count = Math.Min(DmSpawnMenu.MaxCount, line.Count + 1);
            }

            CustomChanged();
        });
    }

    private static void CustomChanged()
    {
        _useCustom = true;
        FightChanged();
    }

    // Every fight map the Dungeon Maker's biome editor offers (same filter as the editor:
    // random-encounter maps marked for the Dungeon Maker and not hidden).
    private static List<LocationDefinition> _allFightMaps;

    private static List<LocationDefinition> AllFightMaps() =>
        _allFightMaps ??= DatabaseRepository.GetDatabase<LocationDefinition>()
            .Where(l => l != null && l.IsRandomEncounter && l.DungeonMakerPresence && (l.GuiPresentation == null || !l.GuiPresentation.Hidden))
            .OrderBy(l => LocalizedTitle(l.GuiPresentation, l.Name), StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static void DrawMapList(GUIStyle labelStyle)
    {
        GUILayout.Label(_anyMap ? "All fight maps (every one the Dungeon Maker offers):" : "This road's fight maps:", labelStyle);
        _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));

        if (!_useCustom && _encounter?.LocationOverride != null)
        {
            GUILayout.Label("This fight always uses its own map: " + LocalizedTitle(_encounter.LocationOverride.GuiPresentation, _encounter.LocationOverride.Name), labelStyle);
        }
        else
        {
            var blacklist = _useCustom ? null : _encounter?.LocationBlacklist;
            var maps = _anyMap
                ? AllFightMaps().Where(l => blacklist == null || !blacklist.Contains(l)).ToList()
                : FightMaps(_useCustom ? null : _encounter);
            var roadMaps = Party?.CurrentSegment?.BiomeDefinition?.EncounterLocations ?? new List<LocationDefinition>();

            foreach (var map in maps)
            {
                var notes = (_anyMap && roadMaps.Contains(map) ? "   (this road)" : string.Empty)
                            + (map.NotCompatibleWithHugeOrSpecialCreatures ? "   (no Huge creatures)" : string.Empty);

                // Button rows like the other DM lists (v0.21.6).
                if (DmSpawnMenu.ListRow(LocalizedTitle(map.GuiPresentation, map.Name) + notes + $"   |  {map.Name}", map == _map, true, out _) > 0)
                {
                    _map = map;
                    _section = 0;
                }
            }
        }

        GUILayout.EndScrollView();
    }
}

// Every PC: the game's own travel encounters wait for the DM before its encounter window opens.
[HarmonyPatch(typeof(EncounterRequestModal), "GameEncounterRequested")]
internal static class DmTravelHoldPatch
{
    private static bool Prefix(EncounterParametersDescription encounterParams)
    {
        try
        {
            return DmTravel.OnGameEncounter(encounterParams);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Travel", "holding an encounter (the game shows it as usual)", ex);
            return true;
        }
    }
}

// Our custom encounter must exist in the game's database before any save loads.
[HarmonyPatch(typeof(GameManager), nameof(GameManager.BindPostDatabase))]
internal static class DmTravelRegisterPatch
{
    private static void Postfix()
    {
        try
        {
            DmTravel.RegisterCustom();
        }
        catch (Exception ex)
        {
            DmErrors.Report("Travel", "registering the custom encounter", ex);
        }
    }
}

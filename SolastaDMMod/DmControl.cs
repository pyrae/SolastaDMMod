using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using TA;
using TA.AI;
using UnityEngine;

namespace SolastaDMMod;

// DM control of monsters ("Control" tab of the DM menu, and the toolbar's "Control" button).
//
// The DM clicks monsters on the map (any time, in or out of combat) to take them over. Until he
// releases them:
//   * Every PC treats them as human-controlled, so the AI stops for them everywhere (the game's own
//     check, PlayerControllerManager.IsHumanControlled). The list of held monsters only changes
//     through synced DM commands, so every PC always agrees.
//   * Only the DM's PC gets their controls. In combat, on a held monster's turn the DM gets the
//     game's normal action bar, End Turn and reactions; out of combat the DM moves them with
//     "Move ticked monsters" (the game's own synced move command).
//   * Players see nothing special.
// Releasing a monster asks: Hostile, Neutral or Join party (applied to its whole encounter group -
// the monster speaks for the group). If it's that monster's turn: the AI finishes the turn, or the
// turn ends. Its reactions while held: the DM answers them, or the AI does (per monster).
//
// How the DM's PC shows the controls: the game shows the action bar only for characters on "your
// side". On the DM's PC only, the DM's own side is switched to the monsters' side during a held
// monster's turn (and while answering its reactions). That side value is screen-only in the game's
// code, so nothing that has to stay in sync changes.
internal static class DmControl
{
    internal const int ReleaseHostile = 1, ReleaseNeutral = 2, ReleaseParty = 3, ReleaseWary = 4;
    private const string WaryTag = "DMWary";
    internal const int AfterAiFinishes = 0, AfterEndTurn = 1;

    // Synced state (same on every PC).
    private static readonly HashSet<ulong> Held = new();
    private static readonly HashSet<ulong> ReactionsByAi = new();
    private static readonly List<ulong> HeldOrder = new();        // order taken, for the list
    private static readonly HashSet<ulong> Wary = new();           // neutral, but the party can attack them

    // DM's PC only.
    private enum Mode { None, Pick, Move }

    private static Mode _mode;
    private static bool _clickReady;
    private static readonly List<GameLocationCharacter> Picked = new();
    private static readonly HashSet<ulong> NotMoving = new();     // unticked in "Move"
    private static ulong _releasing;                               // row whose Release choices are open
    private static int _releaseSide, _releasePlayer = int.MinValue, _turnAfter = AfterAiFinishes;
    private static bool _takeAfterRemove;
    private static Vector2 _scroll;
    private static GUIStyle _markStyle, _smallButton;
    private static bool _lastBattle;
    private static GameLocationCharacter _uiGivenFor;
    private static bool _sideFlipped;

    private static readonly AccessTools.FieldRef<PlayerController, RuleDefinitions.Side> ControllerSide =
        AccessTools.FieldRefAccess<PlayerController, RuleDefinitions.Side>("side");

    internal static bool IsTargeting => _mode != Mode.None;

    internal static bool IsHeld(GameLocationCharacter character) =>
        character != null && Held.Count > 0 && Held.Contains(character.Guid);

    // Wary: the game's own "can be murdered" status (ConditionCanBeMurdered) - kept in saves - plus
    // this list in case the status is missing from the database.
    internal static bool IsWary(GameLocationCharacter c) =>
        c != null && (Wary.Contains(c.Guid) || (c.RulesetCharacter?.HasConditionOfType(RuleDefinitions.ConditionCanBeMurdered) ?? false));

    internal static bool InWaryList(GameLocationCharacter c) => c != null && Wary.Count > 0 && Wary.Contains(c.Guid);

    internal static bool AiAnswersReactions(GameLocationCharacter character) =>
        character != null && ReactionsByAi.Contains(character.Guid);

    // ============================================================================================
    // Panel (DM menu -> Control)
    // ============================================================================================

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        _smallButton ??= new GUIStyle(buttonStyle) { fontSize = Mathf.Max(12, buttonStyle.fontSize - 4) };

        var inBattle = InBattle;

        GUILayout.BeginHorizontal();

        if (GUILayout.Button("Take control: click monsters on the map", buttonStyle, GUILayout.Width(440), GUILayout.Height(36)))
        {
            StartPicking();
        }

        GUILayout.Space(12);
        GUI.enabled = !inBattle && HeldCharacters().Any(c => !NotMoving.Contains(c.Guid));

        if (GUILayout.Button("Move ticked monsters", buttonStyle, GUILayout.Width(280), GUILayout.Height(36)))
        {
            StartMoving();
        }

        GUI.enabled = true;
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.Label(inBattle
            ? "In combat: on a held monster's turn you get the normal action bar and End Turn."
            : "Out of combat: tick the monsters to move, press Move, then click where they go (stays on until right-click / Esc).",
            labelStyle);
        GUILayout.Space(4);

        _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));

        // --- Turn order (combat only) ----------------------------------------------------------
        DmTurns.DrawTurnOrder(labelStyle, buttonStyle);

        // --- Hide / unhide monsters (any time) ---------------------------------------------------
        DmHide.DrawSection(labelStyle, buttonStyle);

        // --- Monsters the DM controls ---------------------------------------------------------
        var held = HeldCharacters().ToList();
        GUILayout.Label("MONSTERS YOU CONTROL", labelStyle);

        if (held.Count == 0)
        {
            GUILayout.Label("   (none)", labelStyle);
        }

        foreach (var c in held)
        {
            GUILayout.BeginHorizontal();

            if (!inBattle)
            {
                var ticked = !NotMoving.Contains(c.Guid);
                var now = GUILayout.Toggle(ticked, " Move", GUILayout.Width(80));

                if (now != ticked)
                {
                    if (now)
                    {
                        NotMoving.Remove(c.Guid);
                    }
                    else
                    {
                        NotMoving.Add(c.Guid);
                    }
                }
            }

            var name = c.Name;

            if (c.RulesetCharacter == null || c.RulesetCharacter.IsDeadOrDyingOrUnconscious)
            {
                name += "  (down)";
            }
            else if (inBattle && IsActiveContender(c))
            {
                name += "  - its turn";
            }

            GUILayout.Label(name, labelStyle, GUILayout.Width(360));

            var byAi = ReactionsByAi.Contains(c.Guid);

            if (GUILayout.Button(byAi ? "Reactions: AI" : "Reactions: me", _smallButton, GUILayout.Width(190), GUILayout.Height(30)))
            {
                DmNetwork.Send(DmNetwork.DmCommand.ControlReactions, Id(c), !byAi);
            }

            GUILayout.Space(8);
            ReleaseButton(c, "Release...");
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            if (_releasing == c.Guid)
            {
                DrawRelease(c, fromParty: false, labelStyle, buttonStyle);
            }
        }

        // --- Monsters in the party --------------------------------------------------------------
        var guests = PartyMonsters().ToList();
        GUILayout.Space(10);
        GUILayout.Label("MONSTERS IN THE PARTY", labelStyle);

        if (guests.Count == 0)
        {
            GUILayout.Label("   (none)", labelStyle);
        }

        foreach (var c in guests)
        {
            GUILayout.BeginHorizontal();
            // DmRolls.PlayerName: "?" while leaving a game, when the players are already gone (the game's own lookup throws)
            var player = DmRolls.PlayerName(c);
            GUILayout.Label($"{c.Name}  - played by {player}", labelStyle, GUILayout.Width(450));
            ReleaseButton(c, "Remove from party...");
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            if (_releasing == c.Guid)
            {
                DrawRelease(c, fromParty: true, labelStyle, buttonStyle);
            }
        }

        // --- Neutral groups ---------------------------------------------------------------------
        var neutral = NeutralGroups().ToList();
        GUILayout.Space(10);
        GUILayout.Label("NEUTRAL GROUPS ON THIS MAP  (wary = the party can attack them; they fight back)", labelStyle);

        if (neutral.Count == 0)
        {
            GUILayout.Label("   (none)", labelStyle);
        }

        foreach (var (leader, count, wary) in neutral)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{leader.Name}{(count > 1 ? $"  x{count}" : "")}{(wary ? "  (wary)" : "")}", labelStyle, GUILayout.Width(450));

            if (GUILayout.Button("Make hostile", _smallButton, GUILayout.Width(170), GUILayout.Height(30)))
            {
                DmNetwork.Send(DmNetwork.DmCommand.ControlRelease, Id(leader), ReleaseHostile, 0, AfterAiFinishes);
            }

            GUILayout.Space(8);

            if (GUILayout.Button(wary ? "Make plain neutral" : "Make wary", _smallButton, GUILayout.Width(210), GUILayout.Height(30)))
            {
                DmNetwork.Send(DmNetwork.DmCommand.ControlRelease, Id(leader), wary ? ReleaseNeutral : ReleaseWary, 0, AfterAiFinishes);
            }

            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        GUILayout.EndScrollView();
    }

    private static void ReleaseButton(GameLocationCharacter c, string text)
    {
        if (GUILayout.Button(_releasing == c.Guid ? text + " ▼" : text, _smallButton, GUILayout.Width(250), GUILayout.Height(30)))
        {
            _releasing = _releasing == c.Guid ? 0 : c.Guid;
            _releaseSide = 0;
            _releasePlayer = int.MinValue;
            _turnAfter = AfterAiFinishes;
            _takeAfterRemove = false;
        }
    }

    private static void DrawRelease(GameLocationCharacter c, bool fromParty, GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        GUILayout.BeginVertical(GUI.skin.box);

        var group = fromParty ? new List<GameLocationCharacter> { c } : Group(c);
        GUILayout.Label(fromParty
            ? $"REMOVE {c.Name} FROM THE PARTY"
            : group.Count > 1
                ? $"RELEASE {c.Name} - Hostile / Neutral / Wary: its whole group follows ({group.Count}). Join party: only {c.Name}."
                : $"RELEASE {c.Name}", labelStyle);

        GUILayout.BeginHorizontal();
        GUILayout.Label("Becomes:", labelStyle, GUILayout.Width(140));
        _releaseSide = Choice(_releaseSide, ReleaseHostile, "Hostile", buttonStyle);
        _releaseSide = Choice(_releaseSide, ReleaseNeutral, "Neutral", buttonStyle);
        _releaseSide = Choice(_releaseSide, ReleaseWary, "Wary", buttonStyle);

        if (!fromParty)
        {
            _releaseSide = Choice(_releaseSide, ReleaseParty, "Join party", buttonStyle);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        switch (_releaseSide)
        {
            case ReleaseNeutral:
                GUILayout.Label("Neutral: won't start a fight, and the party can't attack them.", labelStyle);
                break;
            case ReleaseWary:
                GUILayout.Label("Wary: neutral (won't start a fight), but the party can attack them - then the group turns hostile and fights back.", labelStyle);
                break;
        }

        if (_releaseSide == ReleaseParty)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Played by:", labelStyle, GUILayout.Width(140));

            foreach (var (id, nick) in Players())
            {
                if (GUILayout.Toggle(_releasePlayer == id, nick, buttonStyle, GUILayout.Width(170), GUILayout.Height(32)))
                {
                    _releasePlayer = id;
                }
            }

            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        if (fromParty)
        {
            _takeAfterRemove = GUILayout.Toggle(_takeAfterRemove, " ...and I take control of it");
        }

        var itsTurn = InBattle && IsActiveContender(c);

        if (itsTurn && !fromParty && _releaseSide != ReleaseParty)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Rest of its turn:", labelStyle, GUILayout.Width(140));
            _turnAfter = Choice(_turnAfter, AfterAiFinishes, "AI finishes it", buttonStyle);
            _turnAfter = Choice(_turnAfter, AfterEndTurn, "Turn ends", buttonStyle);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }
        else if (itsTurn)
        {
            GUILayout.Label("This ends its current turn.", labelStyle);
        }

        GUILayout.BeginHorizontal();
        GUI.enabled = _releaseSide != 0 && (_releaseSide != ReleaseParty || _releasePlayer != int.MinValue);

        if (GUILayout.Button(fromParty ? "Remove" : "Release", buttonStyle, GUILayout.Width(170), GUILayout.Height(36)))
        {
            DmNetwork.Send(DmNetwork.DmCommand.ControlRelease, Id(c), _releaseSide,
                _releasePlayer == int.MinValue ? 0 : _releasePlayer, _turnAfter);

            if (fromParty && _takeAfterRemove)
            {
                DmNetwork.Send(DmNetwork.DmCommand.ControlTake, (object)new[] { Id(c) });
            }

            _releasing = 0;
        }

        GUI.enabled = true;

        if (GUILayout.Button("Cancel", buttonStyle, GUILayout.Width(130), GUILayout.Height(36)))
        {
            _releasing = 0;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
        GUILayout.EndVertical();
        GUILayout.Space(4);
    }

    // Monsters that joined the party (not heroes, summons or wild shapes).
    private static IEnumerable<GameLocationCharacter> PartyMonsters()
    {
        var guests = ServiceRepository.GetService<IGameLocationCharacterService>()?.GuestCharacters;

        return guests == null
            ? Enumerable.Empty<GameLocationCharacter>()
            : guests.Where(g => g?.RulesetCharacter is RulesetCharacterMonster { IsSubstitute: false } && !g.IsSummonedCreature).ToList();
    }

    // Neutral monsters on the map, one row per encounter group.
    private static IEnumerable<(GameLocationCharacter leader, int count, bool wary)> NeutralGroups()
    {
        var all = ServiceRepository.GetService<IGameLocationCharacterService>()?.ValidCharacters;

        if (all == null)
        {
            yield break;
        }

        var seen = new HashSet<ulong>();

        foreach (var c in all)
        {
            if (c?.RulesetCharacter is not RulesetCharacterMonster || c.Side != RuleDefinitions.Side.Neutral || !CanTake(c) || IsHeld(c)
                || c.RulesetCharacter.IsDeadOrDyingOrUnconscious || seen.Contains(c.Guid))
            {
                continue;
            }

            var group = Group(c).Where(m => m.Side == RuleDefinitions.Side.Neutral).ToList();

            foreach (var m in group)
            {
                seen.Add(m.Guid);
            }

            yield return (c, group.Count, IsWary(c));
        }
    }

    private static int Choice(int current, int value, string text, GUIStyle style) =>
        GUILayout.Toggle(current == value, text, style, GUILayout.Width(170), GUILayout.Height(32)) ? value : current;

    // Every player (the DM too), from the game's own controllers.
    private static IEnumerable<(int id, string nick)> Players()
    {
        var players = ServiceRepository.GetService<IPlayerControllerService>();

        if (players == null)
        {
            yield break;
        }

        foreach (var id in players.HumanControllerIdsList)
        {
            var controller = players.GetPlayerController(id);
            yield return (id, controller?.Nickname ?? ("Player " + id));
        }
    }

    // ============================================================================================
    // Picking monsters / moving them (DM's PC)
    // ============================================================================================

    internal static void StartPicking()
    {
        if (!DmNetwork.DmTools || !DmNetwork.IsHost || Gui.GameLocation == null)
        {
            DmOverlay.Show("Control: only the host (DM), on a map.");
            return;
        }

        Picked.Clear();
        _mode = Mode.Pick;
        _clickReady = false;
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show("Control: click monsters to take (click again to unpick), then right-click or Done. Esc cancels.");
    }

    private static void StartMoving()
    {
        _mode = Mode.Move;
        _clickReady = false;
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show("Move: click where the ticked monsters go. Right-click or Esc stops moving.");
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

        if (_mode == Mode.Pick)
        {
            var hovered = ServiceRepository.GetService<IGameLocationSelectionService>()?.HoveredCharacters;
            var character = hovered?.FirstOrDefault(CanTake);

            if (character == null)
            {
                DmOverlay.Show(hovered != null && hovered.Count > 0
                    ? "That one can't be taken (party members and party guests stay with their players)."
                    : "Still picking monsters to control - click a monster, right-click (or Done) to finish, Esc to cancel.");
                return true;
            }

            if (IsHeld(character))
            {
                DmOverlay.Show($"You already control {character.Name}.");
                return true;
            }

            if (!Picked.Remove(character))
            {
                Picked.Add(character);
            }

            DmOverlay.Show($"{Picked.Count} picked - right-click when done, Esc to cancel.");
            return true;
        }

        // Move
        if (InBattle)
        {
            Cancel("Combat started - use the action bar on the monster's turn.");
            return true;
        }

        if (cursor is not CursorLocation location || !location.HoveredLocationSectorID.IsValid)
        {
            DmOverlay.Show("No floor under the mouse - pick another spot.");
            return true;
        }

        MoveTicked(location.HoveredLocation);
        return true;
    }

    internal static bool HandleRightClick()
    {
        if (_mode == Mode.None)
        {
            return false;
        }

        if (_mode == Mode.Pick)
        {
            FinishPicking();
            return true;
        }

        Cancel("Stopped moving monsters.");
        return true;
    }

    // Right-click, or the toolbar's "Done" button. The DM menu is NOT opened (it blocks map clicks,
    // so the held monster couldn't be moved until it was closed - Pyrae, 2026-11-07).
    internal static void FinishPicking()
    {
        if (Picked.Count == 0)
        {
            Cancel("Control: nobody picked.");
            return;
        }

        // (object) so the list goes as one value - a lone string[] would be spread out as the
        // params array itself.
        DmNetwork.Send(DmNetwork.DmCommand.ControlTake, (object)Picked.Select(Id).ToArray());
        Cancel(null);
    }

    internal static bool IsPicking => _mode == Mode.Pick;
    internal static int PickedCount => Picked.Count;

    private static bool CanTake(GameLocationCharacter c)
    {
        if (c?.RulesetCharacter == null || c.RulesetCharacter is RulesetCharacterEffectProxy || c.RulesetCharacter is RulesetCharacterHero)
        {
            return false;
        }

        var characters = ServiceRepository.GetService<IGameLocationCharacterService>();
        return characters != null && !characters.PartyHasCharacter(c, checkGuest: true, checkProxy: true);
    }

    // The game's own synced move command for each ticked monster, spread out around the spot.
    private static void MoveTicked(int3 destination)
    {
        var moving = HeldCharacters()
            .Where(c => !NotMoving.Contains(c.Guid) && c.RulesetCharacter != null && !c.RulesetCharacter.IsDeadOrDyingOrUnconscious)
            .ToList();

        if (moving.Count == 0)
        {
            DmOverlay.Show("No ticked monsters to move.");
            return;
        }

        var positioning = ServiceRepository.GetService<IGameLocationPositioningService>();
        var commands = ServiceRepository.GetService<ICommandService>();
        var orientation = moving[0].Orientation;
        var positions = new List<int3>();
        var sizes = new List<RulesetActor.SizeParameters>();

        positioning.ComputeFormationPlacementPositions(moving, destination, orientation, Spread(moving.Count),
            CellHelpers.PlacementMode.Station, positions, sizes, 10);

        var sent = 0;

        for (var i = 0; i < moving.Count && i < positions.Count; i++)
        {
            commands.MoveCharacter(moving[i], positions[i], orientation, 0f, ActionDefinitions.MoveStance.Walk, autoOrientation: true);
            sent++;
        }

        DmOverlay.Show(sent == moving.Count
            ? $"Moving {sent} monster(s). Click again to send them elsewhere; right-click to stop."
            : $"Moving {sent}; no room near that spot for {moving.Count - sent}.");
    }

    // Grid of offsets around the spot (2 cells apart so larger monsters fit).
    private static List<int3> Spread(int count)
    {
        var result = new List<int3> { new(0, 0, 0) };

        for (var ring = 1; result.Count < count; ring++)
        {
            for (var x = -ring; x <= ring && result.Count < count; x++)
            {
                for (var z = -ring; z <= ring && result.Count < count; z++)
                {
                    if (Math.Max(Math.Abs(x), Math.Abs(z)) == ring)
                    {
                        result.Add(new int3(x * 2, 0, z * 2));
                    }
                }
            }
        }

        return result;
    }

    // ============================================================================================
    // Every frame (DmOverlay.Update)
    // ============================================================================================

    internal static void Update()
    {
        if (Gui.GameLocation == null)
        {
            ResetLocal();
            return;
        }

        if (_mode != Mode.None)
        {
            if (!_clickReady && !Input.GetMouseButton(0))
            {
                _clickReady = true;
            }

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                Cancel(_mode == Mode.Pick ? "Control cancelled." : "Stopped moving monsters.");
            }
        }

        if (!DmNetwork.IsHost)
        {
            return;
        }

        // Held monsters are part of the DM's controlled characters only during combat.
        var battle = InBattle;

        if (battle != _lastBattle)
        {
            _lastBattle = battle;
            DirtyControllers();
        }

        UpdateHostSide();
        GiveTurnIfNeeded();
    }

    // DM's side: the monsters' side during a held monster's turn, otherwise the normal side.
    internal static void UpdateHostSide()
    {
        var controller = Gui.ActivePlayerController;

        if (controller == null || controller.Type != PlayerController.ControllerType.Human)
        {
            return;
        }

        var contender = InBattle ? ActiveContender : null;
        var want = IsHeld(contender);

        if (want && !_sideFlipped)
        {
            ControllerSide(controller) = contender.Side;
            _sideFlipped = true;
        }
        else if (!want && _sideFlipped)
        {
            ControllerSide(controller) = RuleDefinitions.Side.Ally;
            _sideFlipped = false;
        }
        else if (want && ControllerSide(controller) != contender.Side)
        {
            ControllerSide(controller) = contender.Side;   // its side changed (e.g. turned neutral)
        }
    }

    // A held monster's turn the game didn't hand to the DM (taken over mid-turn, or the AI was
    // finishing its current action): once the AI is done, show the action bar.
    private static void GiveTurnIfNeeded()
    {
        if (!InBattle)
        {
            _uiGivenFor = null;
            return;
        }

        var battleService = ServiceRepository.GetService<IGameLocationBattleService>();
        var state = battleService.Battle.FiniteStateMachine.CurrentState;
        var contender = battleService.Battle.ActiveContender;

        if (state is BattleState_TurnInitialize or BattleState_TurnEnd || contender != _uiGivenFor && _uiGivenFor != null)
        {
            _uiGivenFor = null;
        }

        if (state is not BattleState_TurnReady || !IsHeld(contender) || _uiGivenFor == contender || AiBusy())
        {
            return;
        }

        _uiGivenFor = contender;

        if (contender.RulesetCharacter == null || contender.RulesetCharacter.IsDeadOrDyingOrUnconscious)
        {
            return;
        }

        try
        {
            var cursors = ServiceRepository.GetService<ICursorService>();

            if (cursors.CurrentCursor is not CursorLocationBattleFriendlyTurn)
            {
                cursors.ActivateCursor<CursorLocationBattleFriendlyTurn>();
            }

            var screen = Gui.GuiService.GetScreen<GameLocationScreenBattle>();

            if (screen != null && screen.Visible && !screen.CharacterControlPanel.Visible)
            {
                screen.CharacterControlPanel.Bind(contender, screen.ActionTooltipDock);
                screen.CharacterControlPanel.Show();
            }
        }
        catch (Exception ex)
        {
            DmErrors.Report("Control", "showing the action bar", ex);
        }
    }

    internal static void ResetLocal()
    {
        if (Held.Count == 0 && _mode == Mode.None && !_sideFlipped)
        {
            return;
        }

        Held.Clear();
        HeldOrder.Clear();
        Wary.Clear();
        ReactionsByAi.Clear();
        NotMoving.Clear();
        _releasing = 0;
        _uiGivenFor = null;
        _mode = Mode.None;
        Picked.Clear();

        if (_sideFlipped && Gui.ActivePlayerController != null)
        {
            ControllerSide(Gui.ActivePlayerController) = RuleDefinitions.Side.Ally;
        }

        _sideFlipped = false;
    }

    // ============================================================================================
    // Synced commands (every PC, at the scheduled tick)
    // ============================================================================================

    internal static IEnumerator TakeAsync(string sender, string[] ids)
    {
        try
        {
            var taken = new List<string>();
            var actions = ServiceRepository.GetService<IGameLocationActionService>();
            var inBattle = InBattle;

            foreach (var c in Find(ids))
            {
                if (!CanTake(c) || !Held.Add(c.Guid))
                {
                    continue;
                }

                HeldOrder.Add(c.Guid);
                ReactionsByAi.Remove(c.Guid);
                taken.Add(c.Name);

                if (!inBattle)
                {
                    // Stop whatever it was doing (a patrol walk, say); its exploration AI is
                    // skipped from now on (DmControlExplorationAiPatch).
                    actions?.StopCharacterActions(c, CharacterAction.InterruptionType.Abort);
                }
                else if (IsActiveContender(c))
                {
                    // Its AI turn is running: it finishes its current action, then the turn stays
                    // open for the DM instead of ending.
                    Ai.KeepTurnOpenAfterCurrentAction(c);
                }
            }

            DirtyControllers();
            Main.Log($"Control by {sender}: took {string.Join(", ", taken)}");

            if (DmNetwork.IsHost)
            {
                DmOverlay.Show(taken.Count > 0
                    ? "You control: " + string.Join(", ", taken) + ". DM menu > Control to release them or set reactions."
                    : "Nobody new to control.");
            }
        }
        catch (Exception ex)
        {
            Main.Log("Control: take failed: " + ex);
        }

        yield break;
    }

    internal static IEnumerator ReactionsAsync(string id, bool byAi)
    {
        var guid = ulong.Parse(id, CultureInfo.InvariantCulture);

        if (byAi)
        {
            ReactionsByAi.Add(guid);
        }
        else
        {
            ReactionsByAi.Remove(guid);
        }

        yield break;
    }

    // v0.24.7: the surprise choice's "No fight - make them wary" uses the same tested release (whole group).
    internal static void MakeWary(string sender, ulong id) => Release(sender, id.ToString(CultureInfo.InvariantCulture), ReleaseWary, 0, AfterAiFinishes);

    internal static IEnumerator ReleaseAsync(string sender, string id, int side, int playerId, int turnAfter)
    {
        try
        {
            Release(sender, id, side, playerId, turnAfter);
        }
        catch (Exception ex)
        {
            Main.Log("Control: release failed: " + ex);
            DmOverlay.Show("Release failed - see the log.");
        }

        yield break;
    }

    private static void Release(string sender, string id, int side, int playerId, int turnAfter)
    {
        var c = Find(new[] { id }).FirstOrDefault();

        if (c == null)
        {
            Held.Remove(ulong.Parse(id, CultureInfo.InvariantCulture));
            DirtyControllers();
            return;
        }

        var itsTurn = InBattle && IsActiveContender(c);
        var wasHeld = IsHeld(c);
        var characters = ServiceRepository.GetService<IGameLocationCharacterService>();
        var wasGuest = characters.PartyHasCharacter(c, checkGuest: true);

        // Hostile / Neutral / Wary: the whole encounter group follows (the monster speaks for it).
        // Join party, or leaving the party: only this monster (Pyrae, 2026-11-07).
        var group = side == ReleaseParty || wasGuest ? new List<GameLocationCharacter> { c } : Group(c);

        // The monster goes back to the AI - and so does every held member of its group, since the
        // whole group changed side (Pyrae, 2026-11-07: they stayed under DM control).
        Unhold(c);

        var factions = DatabaseRepository.GetDatabase<FactionDefinition>();
        var factionName = side switch
        {
            ReleaseNeutral or ReleaseWary => "NeutralMonsters",
            ReleaseParty => "Party",
            _ => "HostileMonsters"
        };
        var faction = factions.GetElement(factionName, true);

        if (faction == null)
        {
            Main.Log($"Control: faction {factionName} not found; side unchanged.");
        }
        else
        {
            var leader = true;

            foreach (var member in group)
            {
                if (member.RulesetCharacter == null)
                {
                    continue;
                }

                if (side != ReleaseHostile)
                {
                    member.IsAggressedByPlayers = false;   // else the game keeps them hostile
                }

                Unhold(member);

                SetWary(member, side == ReleaseWary);
                member.RulesetCharacter.OverrideFaction(faction);   // the game re-computes its side

                if (side == ReleaseHostile && member.BehaviourPackage == null)
                {
                    // Story NPCs have no exploration behaviour; give hostile ones the same guard
                    // behaviour the game gives when a campaign script turns an NPC hostile.
                    member.ChangeExplorationBehavior(new GameLocationBehaviourPackage
                    {
                        DecisionPackageDefinition = DatabaseRepository.GetDatabase<DecisionPackageDefinition>().GetElement("IdleGuard_Default", true),
                        EncounterId = c.Guid,
                        BattleStartBehavior = GameLocationBehaviourPackage.BattleStartBehaviorType.RaisesAlarm,
                        IsLeader = leader
                    });
                    leader = false;
                }

                if (side == ReleaseParty && playerId != 0)
                {
                    if (characters.PartyHasCharacter(member, checkGuest: true))
                    {
                        // The game's own "assign controller" step (also tells the AI and the
                        // screens that control changed).
                        AssignController(member, playerId);
                    }
                    else
                    {
                        Main.Log($"Control: {member.Name} did not become a party guest (side {member.Side}).");
                    }
                }
            }
        }

        DirtyControllers();

        // Its turn: the AI finishes it, or it ends (joining the party always ends it).
        if (itsTurn)
        {
            if (side == ReleaseParty || wasGuest || turnAfter == AfterEndTurn || c.RulesetCharacter == null || c.RulesetCharacter.IsDeadOrDyingOrUnconscious)
            {
                Ai.ForgetTurn();
                ServiceRepository.GetService<IGameLocationBattleService>().Battle.FiniteStateMachine.RequestStateChange(typeof(BattleState_TurnEnd));
            }
            else
            {
                Ai.TakeOverTurn();
            }

            if (DmNetwork.IsHost && wasHeld)
            {
                HideTurnUi();
            }
        }

        var sideText = side switch { ReleaseNeutral => "neutral", ReleaseWary => "wary", ReleaseParty => "joined the party", _ => "hostile" };
        var verb = wasGuest ? "removed from the party" : wasHeld ? "released" : "changed";

        Main.Log($"Control by {sender}: {verb} {c.Name} ({group.Count} in group) -> {sideText}");

        if (DmNetwork.IsHost)
        {
            DmOverlay.Show(group.Count > 1 ? $"{c.Name} ({verb}): its group is now {sideText}." : $"{c.Name} ({verb}): now {sideText}.");
        }
    }

    // A wary monster was attacked: the game marks it "aggressed by the players" and re-computes
    // its side. The game only turns it hostile for non-built-in factions, so do it here: the whole
    // group becomes hostile (and stops being wary), and the fight starts by the game's rules.
    internal static void WaryAttacked(GameLocationCharacter c)
    {
        if (_turningHostile || c?.RulesetCharacter == null || !c.IsAggressedByPlayers || c.Side == RuleDefinitions.Side.Enemy || !IsWary(c))
        {
            return;
        }

        var hostile = DatabaseRepository.GetDatabase<FactionDefinition>().GetElement("HostileMonsters", true);

        if (hostile == null)
        {
            return;
        }

        _turningHostile = true;

        try
        {
            var group = Group(c);

            foreach (var member in group)
            {
                if (member.RulesetCharacter == null)
                {
                    continue;
                }

                SetWary(member, false);
                Unhold(member);
                member.IsAggressedByPlayers = true;
                member.RulesetCharacter.OverrideFaction(hostile);
            }

            DirtyControllers();
            Main.Log($"Control: wary {c.Name} was attacked - its group ({group.Count}) turns hostile");
        }
        finally
        {
            _turningHostile = false;
        }
    }

    private static bool _turningHostile;

    private static void SetWary(GameLocationCharacter c, bool wary)
    {
        var ruleset = c.RulesetCharacter;

        if (wary)
        {
            Wary.Add(c.Guid);

            if (ruleset != null && !ruleset.HasConditionOfType(RuleDefinitions.ConditionCanBeMurdered)
                && DatabaseRepository.GetDatabase<ConditionDefinition>().TryGetElement(RuleDefinitions.ConditionCanBeMurdered, out _))
            {
                ruleset.InflictCondition(RuleDefinitions.ConditionCanBeMurdered, RuleDefinitions.DurationType.Permanent, 0,
                    RuleDefinitions.TurnOccurenceType.EndOfTurn, WaryTag, 0uL, string.Empty, 0, string.Empty, 0, 0, 0);
            }
        }
        else
        {
            Wary.Remove(c.Guid);
            ruleset?.RemoveAllConditionsOfCategoryAndType(WaryTag, RuleDefinitions.ConditionCanBeMurdered);
        }
    }

    private static void AssignController(GameLocationCharacter c, int playerId)
    {
        var manager = ServiceRepository.GetService<IGameLocationCharacterService>();
        var method = AccessTools.Method(manager.GetType(), "AssignCharacterControllerId");

        if (method != null)
        {
            method.Invoke(manager, new object[] { c, playerId });
        }
        else
        {
            c.ControllerId = playerId;
        }

    }

    private static void Unhold(GameLocationCharacter c)
    {
        Held.Remove(c.Guid);
        HeldOrder.Remove(c.Guid);
        ReactionsByAi.Remove(c.Guid);
        NotMoving.Remove(c.Guid);
    }

    internal static void HideTurnUi()
    {
        try
        {
            if (_sideFlipped && Gui.ActivePlayerController != null)
            {
                ControllerSide(Gui.ActivePlayerController) = RuleDefinitions.Side.Ally;
                _sideFlipped = false;
            }

            var screen = Gui.GuiService.GetScreen<GameLocationScreenBattle>();

            if (screen != null && screen.CharacterControlPanel.Visible)
            {
                screen.CharacterControlPanel.Hide(true);
            }

            ServiceRepository.GetService<ICursorService>().ActivateCursor<CursorLocationBattleEnemyTurn>();
        }
        catch (Exception ex)
        {
            DmErrors.Report("Control", "hiding the action bar", ex);
        }
    }

    // ============================================================================================
    // Helpers
    // ============================================================================================

    private static bool InBattle => ServiceRepository.GetService<IGameLocationBattleService>() is { IsBattleInProgress: true, Battle: not null };

    private static GameLocationCharacter ActiveContender =>
        ServiceRepository.GetService<IGameLocationBattleService>()?.Battle?.ActiveContender;

    private static bool IsActiveContender(GameLocationCharacter c) => c != null && ActiveContender == c;

    private static string Id(GameLocationCharacter c) => c.Guid.ToString(CultureInfo.InvariantCulture);

    private static IEnumerable<GameLocationCharacter> Find(IEnumerable<string> ids)
    {
        var all = ServiceRepository.GetService<IGameLocationCharacterService>()?.ValidCharacters;

        if (all == null)
        {
            yield break;
        }

        foreach (var id in ids)
        {
            var guid = ulong.Parse(id, CultureInfo.InvariantCulture);
            var c = all.FirstOrDefault(x => x != null && x.Guid == guid);

            if (c != null)
            {
                yield return c;
            }
        }
    }

    internal static IEnumerable<GameLocationCharacter> HeldCharacters()
    {
        if (Held.Count == 0)
        {
            return Enumerable.Empty<GameLocationCharacter>();
        }

        var all = ServiceRepository.GetService<IGameLocationCharacterService>()?.ValidCharacters;

        return all == null
            ? Enumerable.Empty<GameLocationCharacter>()
            : HeldOrder.Select(g => all.FirstOrDefault(c => c != null && c.Guid == g)).Where(c => c != null);
    }

    // The monster's encounter group (always includes the monster itself).
    private static List<GameLocationCharacter> Group(GameLocationCharacter c)
    {
        var group = new List<GameLocationCharacter>();

        if (c.BehaviourPackage != null)
        {
            ServiceRepository.GetService<IGameLocationCharacterService>()?.FindGroupOfCharacter(c, group);
        }

        if (!group.Contains(c))
        {
            group.Insert(0, c);
        }

        return group.Where(m => m.RulesetCharacter != null && CanTake(m) || m == c).ToList();
    }

    internal static void DirtyControllers() =>
        ServiceRepository.GetService<IPlayerControllerService>()?.ForceDirtyControllers();

    private static bool AiBusy() => Ai.TurnRunning;

    // Markers over held monsters (DM's PC only).
    internal static void OnGUI()
    {
        if (!DmNetwork.IsHost || (Held.Count == 0 && Picked.Count == 0))
        {
            return;
        }

        var camera = Camera.main;

        if (camera == null)
        {
            return;
        }

        _markStyle ??= new GUIStyle(GUI.skin.box) { fontSize = 16, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };

        foreach (var c in HeldCharacters())
        {
            Mark(camera, c, _mode == Mode.Move && !NotMoving.Contains(c.Guid) ? "DM ►" : "DM");
        }

        for (var i = 0; i < Picked.Count; i++)
        {
            Mark(camera, Picked[i], "+" + (i + 1).ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void Mark(Camera camera, GameLocationCharacter c, string text)
    {
        if (c == null)
        {
            return;
        }

        var cell = c.LocationPosition;
        var screen = camera.WorldToScreenPoint(new Vector3(cell.x + 0.5f, cell.y + 2.4f, cell.z + 0.5f));

        if (screen.z > 0)
        {
            GUI.Box(new Rect(screen.x - 30, Screen.height - screen.y - 14, 60, 28), text, _markStyle);
        }
    }

    // ============================================================================================
    // The game's AI manager (private fields)
    // ============================================================================================

    private static class Ai
    {
        private static readonly AccessTools.FieldRef<AiLocationManager, GameLocationCharacter> AgentTakingTurn =
            AccessTools.FieldRefAccess<AiLocationManager, GameLocationCharacter>("agentTakingTurn");

        private static readonly AccessTools.FieldRef<AiLocationManager, bool> EndTurnWhenFinished =
            AccessTools.FieldRefAccess<AiLocationManager, bool>("endTurnWhenCoroutineFinishes");

        private static readonly AccessTools.FieldRef<AiLocationManager, bool> TriggerTurn =
            AccessTools.FieldRefAccess<AiLocationManager, bool>("triggerContenderTurnIfNecessary");

        private static readonly AccessTools.FieldRef<AiLocationManager, TA.Coroutine> TurnCoroutine =
            AccessTools.FieldRefAccess<AiLocationManager, TA.Coroutine>("agentTurnCoroutine");

        private static AiLocationManager Manager => ServiceRepository.GetService<IAiLocationService>() as AiLocationManager;

        internal static bool TurnRunning
        {
            get
            {
                var m = Manager;

                if (m == null)
                {
                    return false;
                }

                var co = TurnCoroutine(m);
                return co != null && !co.Empty && !co.IsFinished;
            }
        }

        internal static void KeepTurnOpenAfterCurrentAction(GameLocationCharacter c)
        {
            var m = Manager;

            if (m != null && AgentTakingTurn(m) == c)
            {
                EndTurnWhenFinished(m) = false;
            }
        }

        // The AI plays the rest of the current turn (the game's own "control changed" path).
        internal static void TakeOverTurn()
        {
            var m = Manager;

            if (m == null)
            {
                return;
            }

            AgentTakingTurn(m) = null;
            TriggerTurn(m) = true;
        }

        internal static void ForgetTurn()
        {
            var m = Manager;

            if (m != null)
            {
                AgentTakingTurn(m) = null;
            }
        }
    }
}

// ================================================================================================
// Patches
// ================================================================================================

// Every PC: held monsters count as human-controlled, so the AI leaves them alone everywhere
// (combat turns, exploration, battle-start decisions).
[HarmonyPatch(typeof(PlayerControllerManager), nameof(PlayerControllerManager.IsHumanControlled))]
internal static class DmControlHumanPatch
{
    private static void Postfix(GameLocationCharacter character, ref bool __result)
    {
        if (!__result && DmControl.IsHeld(character))
        {
            __result = true;
        }
    }
}

// Every PC: a wary monster (neutral) can be attacked by the party - the game's own "can be murdered"
// rule: the attack makes it and its group hostile, and they fight back. (Backup for when the
// game's ConditionCanBeMurdered status isn't in the database.)
[HarmonyPatch(typeof(GameLocationCharacter), nameof(GameLocationCharacter.CanBeMurdered), MethodType.Getter)]
internal static class DmControlWaryPatch
{
    private static void Postfix(GameLocationCharacter __instance, ref bool __result)
    {
        try
        {
            if (__result || !DmControl.InWaryList(__instance))
            {
                return;
            }

            var players = ServiceRepository.GetService<IPlayerControllerService>();
            __result = players != null && !players.IsHumanControlled(__instance);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Control", "attacking a wary monster", ex);
        }
    }
}

// Every PC: after the game re-computes a character's side (it does this when the party attacks or
// damages a "can be murdered" creature), a wary group that was attacked turns hostile.
[HarmonyPatch(typeof(GameLocationCharacterManager), nameof(GameLocationCharacterManager.ForceUpdateSideAndGroup))]
internal static class DmControlWaryAttackedPatch
{
    private static void Postfix(GameLocationCharacter character)
    {
        try
        {
            DmControl.WaryAttacked(character);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Control", "wary to hostile", ex);
        }
    }
}

// Every PC: a held monster's running exploration activity (patrol walk...) is dropped.
[HarmonyPatch(typeof(AiLocationCharacter), nameof(AiLocationCharacter.UpdateExplorationActivity))]
internal static class DmControlExplorationAiPatch
{
    private static readonly AccessTools.FieldRef<AiLocationCharacter, ActivityBase> Activity =
        AccessTools.FieldRefAccess<AiLocationCharacter, ActivityBase>("currentExplorationActivity");

    private static readonly AccessTools.FieldRef<AiLocationCharacter, TA.Coroutine> Routine =
        AccessTools.FieldRefAccess<AiLocationCharacter, TA.Coroutine>("coroutine");

    private static bool Prefix(AiLocationCharacter __instance)
    {
        var held = false;

        try
        {
            held = DmControl.IsHeld(__instance.GameLocationCharacter);

            if (!held)
            {
                return true;
            }

            var activity = Activity(__instance);

            if (activity != null)
            {
                activity.Abort(__instance);
                Activity(__instance) = null;
                Routine(__instance)?.Reset();
            }

            return false;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Control", "stopping a held monster's walk", ex);
            return !held;   // a held monster stays put
        }
    }
}

// DM's PC: during combat the held monsters are among the DM's controlled characters, so the game
// gives the DM their action bar, End Turn and reaction prompts.
[HarmonyPatch(typeof(PlayerController), "RecomputeControlledCharacters")]
internal static class DmControlControlledPatch
{
    private static void Postfix(PlayerController __instance, List<GameLocationCharacter> ___controlledLocationCharacters)
    {
        try
        {
            if (!DmNetwork.IsHost || __instance != Gui.ActivePlayerController
                || ServiceRepository.GetService<IGameLocationBattleService>() is not { IsBattleInProgress: true })
            {
                return;
            }

            foreach (var c in DmControl.HeldCharacters())
            {
                if (!___controlledLocationCharacters.Contains(c))
                {
                    ___controlledLocationCharacters.Add(c);
                }
            }
        }
        catch (Exception ex)
        {
            DmErrors.Report("Control", "adding held monsters", ex);
        }
    }
}

// DM's PC: at the start of each turn, the DM's side matches a held monster's side (so the game's
// turn screen treats it as his), and goes back to normal for everyone else's turn.
[HarmonyPatch(typeof(BattleState_TurnInitialize), nameof(BattleState_TurnInitialize.Begin))]
internal static class DmControlTurnStartPatch
{
    private static void Prefix()
    {
        try
        {
            if (!DmNetwork.IsHost)
            {
                return;
            }

            DmControl.DirtyControllers();
            DmControl.UpdateHostSide();
        }
        catch (Exception ex)
        {
            DmErrors.Report("Control", "start of a turn", ex);
        }
    }
}

// DM's PC: a held monster's reaction (opportunity attack...) - the DM answers it (the prompt shows
// on his screen), or, if set to AI, no prompt.
[HarmonyPatch(typeof(ReactionModal), "ReactionTriggered")]
internal static class DmControlReactionPromptPatch
{
    private static readonly AccessTools.FieldRef<PlayerController, RuleDefinitions.Side> Side =
        AccessTools.FieldRefAccess<PlayerController, RuleDefinitions.Side>("side");

    private static bool Prefix(ReactionRequest request, out RuleDefinitions.Side? __state)
    {
        __state = null;

        try
        {
            var c = request?.Character;

            if (!DmControl.IsHeld(c))
            {
                // v0.26.0: the DM's own heroes (in practice mode: every hero). During a held monster's
                // turn the DM's side is the monsters' side, and the game shows a reaction prompt only for
                // "your side" - so a hero's prompt (e.g. a reaction to a spell the held monster casts)
                // stayed hidden, the action waiting on it never finished, and the turn couldn't end
                // (Pyrae's practice-mode test 12-11: Cast as Fireball by a held goblin). Show it under
                // the hero's own side, the same way as for held monsters below.
                if (DmNetwork.IsHost && c != null)
                {
                    var mine = Gui.ActivePlayerController;
                    var ownSide = mine != null && mine.ControlledCharacters.Contains(c);

                    Main.Log($"Reaction prompt: {c.Name} ({request.GetType().Name}), its side {c.Side}, DM side {(mine == null ? "-" : Side(mine).ToString())}, DM controls it: {ownSide}");

                    if (ownSide && Side(mine) != c.Side)
                    {
                        __state = Side(mine);
                        Side(mine) = c.Side;
                    }
                }

                return true;
            }

            if (DmControl.AiAnswersReactions(c) || !DmNetwork.IsHost)
            {
                return false;
            }

            var controller = Gui.ActivePlayerController;

            if (controller != null && Side(controller) != c.Side)
            {
                __state = Side(controller);
                Side(controller) = c.Side;
            }

            return true;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Control", "a reaction prompt", ex);
            return true;
        }
    }

    private static void Postfix(RuleDefinitions.Side? __state)
    {
        try
        {
            if (__state.HasValue && Gui.ActivePlayerController != null)
            {
                Side(Gui.ActivePlayerController) = __state.Value;
            }
        }
        catch (Exception ex)
        {
            DmErrors.Report("Control", "after a reaction prompt", ex);
        }
    }
}

// Every PC: a held monster whose reactions are set to AI - the AI answers, exactly as the game does
// for its own monsters (same code, same moment on every PC).
[HarmonyPatch(typeof(AiLocationManager), "ReactionTriggered")]
internal static class DmControlAiReactionPatch
{
    private static readonly AccessTools.FieldRef<AiLocationManager, Dictionary<GameLocationCharacter, AiLocationCharacter>> Map =
        AccessTools.FieldRefAccess<AiLocationManager, Dictionary<GameLocationCharacter, AiLocationCharacter>>("charactersMap");

    private static readonly AccessTools.FieldRef<AiLocationManager, CoroutineList> Reactions =
        AccessTools.FieldRefAccess<AiLocationManager, CoroutineList>("agentReactionsCoroutineList");

    private static void Postfix(AiLocationManager __instance, ReactionRequest reactionRequest)
    {
        try
        {
            var c = reactionRequest?.Character;

            if (!DmControl.IsHeld(c) || !DmControl.AiAnswersReactions(c))
            {
                return;
            }

            var map = Map(__instance);

            if (map != null && map.TryGetValue(c, out var ai))
            {
                Reactions(__instance)?.Add(Answer(reactionRequest, ai));
            }
        }
        catch (Exception ex)
        {
            DmErrors.Report("Control", "a reaction by the AI", ex);
        }
    }

    private static IEnumerator Answer(ReactionRequest request, AiLocationCharacter ai)
    {
        yield return null;
        ServiceRepository.GetService<IGameLocationActionService>().ProcessReactionRequest(request, ai.WillExecuteInterruptRequest(request));
    }
}

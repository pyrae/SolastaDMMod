using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// DM turn tools (combat only):
//   End turn    - ends the current character's turn (hero or monster). If it is in the middle of an
//                 action, that action finishes first.
//   Skip turn   - click a character: its next turn ends the moment it starts (start-of-turn effects
//                 still happen). One skip per click; marked in the turn order list until it happens.
//   Turn order  - Control tab: up/down arrows move a character in the initiative order for the rest
//                 of the fight. Initiative numbers are adjusted so the game keeps that order when
//                 new characters join.
// All three are synced DM commands (same result on every PC).
internal static class DmTurns
{
    // Synced state (same on every PC).
    private static readonly HashSet<ulong> SkipNext = new();
    private static GameLocationCharacter _endPending;   // turn to end once its action finishes
    private static GameLocationCharacter _skipping;     // turn being skipped right now

    // DM's PC only.
    private static bool _picking, _clickReady;
    private static GUIStyle _rowStyle, _smallButton;

    private static readonly AccessTools.FieldRef<GameLocationBattle, int> ActiveIndex =
        AccessTools.FieldRefAccess<GameLocationBattle, int>("activeContenderIndex");

    internal static bool IsTargeting => _picking;
    internal static bool IsPicking => _picking;

    private static GameLocationBattle Battle =>
        ServiceRepository.GetService<IGameLocationBattleService>() is { IsBattleInProgress: true } s ? s.Battle : null;

    internal static bool InBattle => Battle != null;

    internal static GameLocationCharacter ActiveContender => Battle?.ActiveContender;

    internal static bool IsMarkedToSkip(GameLocationCharacter c) => c != null && SkipNext.Contains(c.Guid);

    private static string Id(GameLocationCharacter c) => c.Guid.ToString(CultureInfo.InvariantCulture);

    private static GameLocationCharacter Find(string id)
    {
        if (!ulong.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var guid))
        {
            return null;
        }

        return Battle?.InitiativeSortedContenders.FirstOrDefault(c => c != null && c.Guid == guid);
    }

    // ============================================================================================
    // DM's PC: buttons
    // ============================================================================================

    internal static void RequestEndTurn()
    {
        var c = ActiveContender;

        if (c == null)
        {
            DmOverlay.Show("End turn: no turn in progress.");
            return;
        }

        DmNetwork.Send(DmNetwork.DmCommand.EndTurn, Id(c));
    }

    internal static void StartPicking()
    {
        if (!InBattle)
        {
            DmOverlay.Show("Skip turn: only in combat.");
            return;
        }

        _picking = true;
        _clickReady = false;
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show("Skip turn: click the character whose next turn is skipped (click a marked one to unmark). Right-click or Esc cancels.");
    }

    internal static void Cancel(string why)
    {
        if (!_picking)
        {
            return;
        }

        _picking = false;

        if (why != null)
        {
            DmOverlay.Show(why);
        }
    }

    internal static bool HandleMapClick(bool isMainClick)
    {
        if (!_picking)
        {
            return false;
        }

        if (!isMainClick || !_clickReady)
        {
            return true;
        }

        var battle = Battle;
        var hovered = ServiceRepository.GetService<IGameLocationSelectionService>()?.HoveredCharacters;
        var c = hovered?.FirstOrDefault(h => battle != null && battle.InitiativeSortedContenders.Contains(h));

        if (c == null)
        {
            DmOverlay.Show("Click a character that is in the fight (right-click or Esc cancels).");
            return true;
        }

        _picking = false;
        DmNetwork.Send(DmNetwork.DmCommand.SkipTurn, Id(c), !IsMarkedToSkip(c));
        return true;
    }

    internal static bool HandleRightClick()
    {
        if (!_picking)
        {
            return false;
        }

        Cancel("Skip turn cancelled.");
        return true;
    }

    // Every PC, every frame (DmOverlay.Update).
    internal static void Update()
    {
        var battle = Battle;

        if (battle == null)
        {
            SkipNext.Clear();
            _endPending = null;
            _skipping = null;
            Cancel(null);
            return;
        }

        if (_picking && !_clickReady && !Input.GetMouseButton(0))
        {
            _clickReady = true;
        }

        if (_picking && Input.GetKeyDown(KeyCode.Escape))
        {
            Cancel("Skip turn cancelled.");
        }

        if (_skipping != null && battle.ActiveContender != _skipping)
        {
            _skipping = null;
        }

        // End turn: once the character's current action is over (the game ends AI turns the same way).
        if (_endPending == null)
        {
            return;
        }

        if (battle.ActiveContender != _endPending)
        {
            _endPending = null;
            return;
        }

        if (battle.FiniteStateMachine.CurrentState is not BattleState_TurnReady)
        {
            return;
        }

        var actions = ServiceRepository.GetService<IGameLocationActionService>();

        if (actions != null && actions.IsCharacterActing(_endPending))
        {
            return;
        }

        _endPending = null;
        battle.FiniteStateMachine.RequestStateChange(typeof(BattleState_TurnEnd));
    }

    // ============================================================================================
    // Synced commands (every PC, same tick)
    // ============================================================================================

    internal static IEnumerator EndTurnAsync(string sender, string id)
    {
        try
        {
            var c = Find(id);

            if (c == null || ActiveContender != c)
            {
                if (DmNetwork.IsHost)
                {
                    DmOverlay.Show("End turn: that turn is already over.");
                }

                yield break;
            }

            StopAiTurn(c);
            HideTurnUiIfMine(c);
            _endPending = c;

            Main.Log($"Turns by {sender}: ended {c.Name}'s turn");

            if (DmNetwork.IsHost)
            {
                DmOverlay.Show($"Ending {c.Name}'s turn.");
            }
        }
        catch (Exception ex)
        {
            Main.Log("End turn failed: " + ex);
        }
    }

    internal static IEnumerator SkipTurnAsync(string sender, string id, bool skip)
    {
        try
        {
            var c = Find(id);

            if (c == null)
            {
                yield break;
            }

            if (skip)
            {
                SkipNext.Add(c.Guid);
            }
            else
            {
                SkipNext.Remove(c.Guid);
            }

            Main.Log($"Turns by {sender}: {c.Name} {(skip ? "skips" : "no longer skips")} its next turn");

            if (DmNetwork.IsHost)
            {
                DmOverlay.Show(skip ? $"{c.Name} will skip their next turn." : $"{c.Name} will take their next turn.");
            }
        }
        catch (Exception ex)
        {
            Main.Log("Skip turn failed: " + ex);
        }
    }

    internal static IEnumerator MoveAsync(string sender, string id, int direction)
    {
        try
        {
            Move(sender, id, direction);
        }
        catch (Exception ex)
        {
            Main.Log("Initiative move failed: " + ex);
        }

        yield break;
    }

    // Moves a character one place up (-1) or down (+1) in the turn order. Its initiative number is
    // set next to its new neighbour, and any ties that would put it back are pushed one further, so
    // the game's own re-sort (when someone joins the fight) keeps this order.
    private static void Move(string sender, string id, int direction)
    {
        var battle = Battle;
        var c = Find(id);

        if (battle == null || c == null)
        {
            return;
        }

        var list = battle.InitiativeSortedContenders;
        var from = list.IndexOf(c);
        var to = from + Math.Sign(direction);

        if (from < 0 || to < 0 || to >= list.Count)
        {
            return;
        }

        var active = battle.ActiveContender;
        (list[from], list[to]) = (list[to], list[from]);

        if (to < from)
        {
            c.LastInitiative = list[to + 1].LastInitiative + 1;

            for (var k = to - 1; k >= 0 && list[k].LastInitiative <= list[k + 1].LastInitiative; k--)
            {
                list[k].LastInitiative = list[k + 1].LastInitiative + 1;
            }
        }
        else
        {
            c.LastInitiative = list[to - 1].LastInitiative - 1;

            for (var k = to + 1; k < list.Count && list[k].LastInitiative >= list[k - 1].LastInitiative; k++)
            {
                list[k].LastInitiative = list[k - 1].LastInitiative - 1;
            }
        }

        if (active != null)
        {
            ActiveIndex(battle) = list.IndexOf(active);
        }

        RefreshInitiativeBar();
        Main.Log($"Turns by {sender}: moved {c.Name} {(to < from ? "up" : "down")} in the turn order");
    }

    private static void RefreshInitiativeBar()
    {
        try
        {
            foreach (var table in UnityEngine.Object.FindObjectsOfType<BattleInitiativeTable>())
            {
                table.RefreshNow();
            }
        }
        catch (Exception ex)
        {
            DmErrors.Report("Turns", "refreshing the initiative bar", ex);
        }
    }

    // ============================================================================================
    // Turn start (every PC): a marked character's turn ends at once.
    // ============================================================================================

    internal static void TurnReady()
    {
        var battle = Battle;
        var c = battle?.ActiveContender;

        if (c?.RulesetCharacter == null || !SkipNext.Contains(c.Guid))
        {
            return;
        }

        // Dying (death save) or already skipping by the game's rules: keep the mark for later.
        if (c.RulesetCharacter.IsDeadOrDyingOrUnconscious || c.ShouldSkipTurnDueToConditions(out _))
        {
            return;
        }

        SkipNext.Remove(c.Guid);
        _skipping = c;
        StopAiTurn(c);
        HideTurnUiIfMine(c);
        battle.FiniteStateMachine.RequestStateChange(typeof(BattleState_TurnEnd));
        Main.Log($"Turns: {c.Name}'s turn skipped (DM)");

        if (DmNetwork.IsHost)
        {
            DmOverlay.Show($"{c.Name}'s turn skipped.");
        }
    }

    internal static bool IsBeingSkipped(GameLocationCharacter c) => c != null && _skipping == c;

    // ============================================================================================
    // Helpers
    // ============================================================================================

    private static readonly AccessTools.FieldRef<AiLocationManager, GameLocationCharacter> AgentTakingTurn =
        AccessTools.FieldRefAccess<AiLocationManager, GameLocationCharacter>("agentTakingTurn");

    private static readonly AccessTools.FieldRef<AiLocationManager, bool> EndTurnWhenFinished =
        AccessTools.FieldRefAccess<AiLocationManager, bool>("endTurnWhenCoroutineFinishes");

    private static readonly AccessTools.FieldRef<AiLocationManager, TA.Coroutine> TurnCoroutine =
        AccessTools.FieldRefAccess<AiLocationManager, TA.Coroutine>("agentTurnCoroutine");

    // The AI stops deciding for this character (what the game does when a fight ends mid-turn).
    // Its current action still plays out.
    private static void StopAiTurn(GameLocationCharacter c)
    {
        if (ServiceRepository.GetService<IAiLocationService>() is not AiLocationManager ai || AgentTakingTurn(ai) != c)
        {
            return;
        }

        TurnCoroutine(ai)?.Reset();
        AgentTakingTurn(ai) = null;
        EndTurnWhenFinished(ai) = false;
    }

    // The player (or DM) who controls the character loses the action bar at once, like pressing End Turn.
    private static void HideTurnUiIfMine(GameLocationCharacter c)
    {
        var controller = Gui.ActivePlayerController;

        if (controller == null || !controller.IsCharacterControlled(c))
        {
            return;
        }

        DmControl.HideTurnUi();
    }

    // ============================================================================================
    // Turn order list (Control tab, combat only)
    // ============================================================================================

    internal static void DrawTurnOrder(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        var battle = Battle;

        if (battle == null)
        {
            return;
        }

        _rowStyle ??= new GUIStyle(labelStyle) { alignment = TextAnchor.MiddleLeft };
        _smallButton ??= new GUIStyle(buttonStyle) { fontSize = Mathf.Max(12, buttonStyle.fontSize - 4) };

        GUILayout.Label($"TURN ORDER (round {battle.CurrentRound})   - arrows move a character for the rest of the fight", labelStyle);

        var list = battle.InitiativeSortedContenders.ToList();

        for (var i = 0; i < list.Count; i++)
        {
            var c = list[i];

            if (c?.RulesetCharacter == null)
            {
                continue;
            }

            GUILayout.BeginHorizontal();

            GUI.enabled = i > 0;

            if (GUILayout.Button("▲", _smallButton, GUILayout.Width(40), GUILayout.Height(28)))
            {
                DmNetwork.Send(DmNetwork.DmCommand.InitiativeMove, Id(c), -1);
            }

            GUI.enabled = i < list.Count - 1;

            if (GUILayout.Button("▼", _smallButton, GUILayout.Width(40), GUILayout.Height(28)))
            {
                DmNetwork.Send(DmNetwork.DmCommand.InitiativeMove, Id(c), 1);
            }

            GUI.enabled = true;

            var marker = c == battle.ActiveContender ? "► " : "   ";
            var side = c.Side == RuleDefinitions.Side.Enemy ? "enemy" : c.Side == RuleDefinitions.Side.Ally ? "party" : "neutral";
            var state = c.RulesetCharacter.IsDeadOrDyingOrUnconscious ? "  (down)" : string.Empty;
            GUILayout.Label($"{marker}{c.Name}   - initiative {c.LastInitiative}, {side}{state}", _rowStyle, GUILayout.Width(520));

            var marked = IsMarkedToSkip(c);

            if (GUILayout.Button(marked ? "Skips next turn  ✕" : "Skip next turn", _smallButton, GUILayout.Width(210), GUILayout.Height(28)))
            {
                DmNetwork.Send(DmNetwork.DmCommand.SkipTurn, Id(c), !marked);
            }

            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        GUILayout.Space(10);
    }
}

// Every PC: a character marked "skip next turn" has its turn ended as soon as it is ready
// (after its start-of-turn effects).
[HarmonyPatch(typeof(BattleState_TurnReady), nameof(BattleState_TurnReady.Begin))]
internal static class DmTurnsTurnReadyPatch
{
    private static void Postfix()
    {
        try
        {
            DmTurns.TurnReady();
        }
        catch (Exception ex)
        {
            DmErrors.Report("Turns", "skipping a turn", ex);
        }
    }
}

// Every PC: the AI never starts the turn of a monster being skipped.
[HarmonyPatch(typeof(AiLocationManager), "TriggerContenderTurn")]
internal static class DmTurnsAiTurnPatch
{
    private static bool Prefix() => !DmTurns.IsBeingSkipped(DmTurns.ActiveContender);
}

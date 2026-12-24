using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using Photon.Pun;
using UnityEngine;
using UnityEngine.UI;

namespace SolastaDMMod;

// Player voting (v0.21.1, Pyrae 2026-11-26; v0.21.2 after his test). The DM decides every group
// choice; players vote on it.
//   * Where: the game's encounter window (Fight / Ambush / Avoid / Proceed), travel on the campaign
//     map and resting. TRAVEL (v0.21.2, Pyrae 11-26): a player clicks a map marker -> the travel window
//     opens on HIS PC for that place (route, pace, how long it takes) - he can look at several places;
//     his "Travel" button in that window is his vote (place + pace together). The marker shows how
//     many players voted for that place; the travel window shows the pace votes for its place.
//     The route a player previews lives only on his PC, and the game moves the party along each PC's
//     own route when travel starts (LocalCommandManager.StartTravel, route not sent) - so before the
//     DM's travel starts, a player's PC puts the route back to the DM's (else the PCs fall out of step). RESTING: in a location the rest button gives a SHORT
//     rest only; a LONG rest only comes from the Long Rest Bed or Campfire gadget, whose window opens
//     only on the PC of the player who used it - so the DM gets a "Rest votes" panel with Start short
//     rest / Start long rest buttons (the game's own StartRest command, after the game's own checks).
//     Closing your rest window (or walking away) takes your rest vote back.
//   * Players: left-click a choice = vote for it (a new click moves the vote), right-click it = take
//     the vote back. One vote per player PC per choice point. No timer.
//   * Everyone sees only the counts: a small number on the choice. The DM's clicks decide and never
//     count; the DM also sees a "Rest votes" line, because his own rest window is usually shut.
//   * Votes clear when the choice is made or goes away (window closes, travel starts, a rest starts,
//     leaving the map).
//
// The game's own votes are different: a yes/no "everyone agrees" vote used only for fast travel on a
// map (MultiplayerVoteType.MapWaypointNavigate), and a timed vote on conversation replies (narrative
// choices - not used by our Dungeon Maker campaign yet; to be checked when we have conversations).
//
// Players' clicks: the game already ignores players' clicks on map markers and greys their encounter
// buttons (host only). The encounter buttons are made clickable for players again (look only) and
// their actions, like the rest buttons' "start the rest", are blocked on players' PCs: a player's
// click there is read as a vote instead. NOTE: players could start a rest themselves before (the game
// only stops them when the host's own heroes are in the party) - with voting only the DM starts it.
// Votes are sent at once to every PC (not on a game tick - they change nothing in the game).
//
// Finishing Business (v0.30.0, Pyrae 12-17): it asks every player to approve a rest, and lets players
// start rests. With the DM Mod the DM decides rests, so its approval is skipped for rests only
// (DmRestApprovalPatch). Its approval for learning or scribing spells, rituals and other long actions stays.
internal static class DmVote
{
    internal const string Encounter = "enc";
    internal const string Map = "map";
    internal const string Rest = "rest";

    // actor number -> (group -> chosen key)
    private static readonly Dictionary<int, Dictionary<string, string>> Votes = new();

    private struct Target
    {
        public string Group;
        public string Key;
        public string Label;
        public Rect Screen;   // screen pixels, origin bottom-left (as Input.mousePosition)
    }

    private static readonly List<Target> Targets = new();
    private static CampaignLocationLabel[] _labels = Array.Empty<CampaignLocationLabel>();
    private static float _nextLabelScan;
    private static object _lastEncounter;
    private static GUIStyle _badgeStyle, _restStyle, _restButtonStyle;
    private static bool _myRestWindowOpen;
    private static Rect _restPanel;               // DM's rest-vote panel (GUI coordinates), empty when not shown
    private static bool _restRefused;             // the game's rest check said no: "Rest anyway" / "Cancel"
    private static RuleDefinitions.RestType _refusedType;
    private static string _refusedReason;
    private static string _refusedFlag;           // the game's failure key (e.g. too soon for a long rest)
    private static Rect _paceSummary;             // under the travel window's pace list (screen pixels)
    private static GameCampaignNode _hostNode;    // the place the DM selected (synced to every PC)
    private static bool _hostSelected;
    private static GameCampaignNode _previewNode; // a player's own look at a trip (his PC only)
    private static bool _previewOpen;
    private static readonly Vector3[] Corners = new Vector3[4];


    // A player PC in a multiplayer game (the DM's PC never votes).
    internal static bool IsVoter => DmNetwork.IsMultiplayer && !DmNetwork.IsHost;

    // ========================================================================================
    // Votes
    // ========================================================================================

    internal static void OnReceived(int actor, string group, string key)
    {
        if (key == "*clear*")
        {
            Clear(group);   // the DM cleared this choice's votes
            return;
        }

        if (!Votes.TryGetValue(actor, out var mine))
        {
            mine = new Dictionary<string, string>();
            Votes[actor] = mine;
        }

        if (string.IsNullOrEmpty(key))
        {
            mine.Remove(group);
        }
        else
        {
            mine[group] = key;
        }
    }

    internal static int Count(string group, string key)
    {
        var inRoom = PhotonNetwork.CurrentRoom?.Players;
        var count = 0;

        foreach (var pair in Votes)
        {
            if ((inRoom == null || inRoom.ContainsKey(pair.Key)) && pair.Value.TryGetValue(group, out var k) && k == key)
            {
                count++;
            }
        }

        return count;
    }

    // Map votes are "<place>|<pace>": a marker counts every vote for its place.
    private static int CountPrefix(string group, string prefix)
    {
        var inRoom = PhotonNetwork.CurrentRoom?.Players;
        var count = 0;

        foreach (var pair in Votes)
        {
            if ((inRoom == null || inRoom.ContainsKey(pair.Key)) && pair.Value.TryGetValue(group, out var k) && k.StartsWith(prefix, StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }

    private static int TargetCount(Target target) =>
        target.Group == Map ? CountPrefix(Map, target.Key + "|") : Count(target.Group, target.Key);

    private static string MyVote(string group)
    {
        var me = PhotonNetwork.LocalPlayer?.ActorNumber ?? -1;
        return Votes.TryGetValue(me, out var mine) && mine.TryGetValue(group, out var key) ? key : null;
    }

    private static void Clear(string group)
    {
        foreach (var mine in Votes.Values)
        {
            mine.Remove(group);
        }
    }

    internal static void ResetAll()
    {
        Votes.Clear();
        _lastEncounter = null;
    }

    private static void Cast(Target target, bool vote)
    {
        var mine = MyVote(target.Group);

        if (!vote && mine != target.Key)
        {
            return;   // right-click on a choice this player didn't vote for
        }

        if (vote && mine == target.Key)
        {
            return;
        }

        DmNetwork.Send(DmNetwork.DmCommand.Vote, target.Group, vote ? target.Key : string.Empty);
        DmOverlay.Show(vote ? $"Your vote: {target.Label} (right-click it to take your vote back). The DM decides." : "Vote taken back.");
    }

    // ========================================================================================
    // Every frame: what can be voted on, players' clicks, clearing
    // ========================================================================================

    internal static void Update()
    {
        Targets.Clear();

        if (!DmNetwork.IsMultiplayer)
        {
            if (Votes.Count > 0)
            {
                ResetAll();
            }

            return;
        }

        try
        {
            CollectEncounter();
            CollectMap();
            CollectRest();
            CollectTravelWindow();
        }
        catch (Exception ex)
        {
            DmErrors.Report("Votes", "what can be voted on", ex);
        }

        if (!IsVoter || Targets.Count == 0)
        {
            return;
        }

        var left = Input.GetMouseButtonDown(0);
        var right = Input.GetMouseButtonDown(1);

        if (!left && !right)
        {
            return;
        }

        var mouse = (Vector2)Input.mousePosition;

        foreach (var target in Targets)
        {
            if (!target.Screen.Contains(mouse))
            {
                continue;
            }

            if (target.Group != Map)
            {
                Cast(target, left);
            }
            else if (left)
            {
                OpenPreview(target);   // look at the trip; the travel window's Travel button votes
            }
            else if (MyVote(Map)?.StartsWith(target.Key + "|", StringComparison.Ordinal) == true)
            {
                DmNetwork.Send(DmNetwork.DmCommand.Vote, Map, string.Empty);
                DmOverlay.Show("Vote taken back.");
            }

            return;
        }
    }

    private static void CollectEncounter()
    {
        var modal = Gui.GuiService?.GetScreen<EncounterRequestModal>();
        var parameters = modal != null && modal.Visible ? modal.EncounterParams : null;

        if (parameters == null)
        {
            if (_lastEncounter != null)
            {
                Clear(Encounter);
                _lastEncounter = null;
            }

            return;
        }

        if (!ReferenceEquals(parameters, _lastEncounter))
        {
            Clear(Encounter);   // a new encounter
            _lastEncounter = parameters;
        }

        var t = Traverse.Create(modal);
        AddButton(t.Field("fightButton").GetValue<Button>(), Encounter, "Fight", "Fight");
        AddButton(t.Field("ambushButton").GetValue<Button>(), Encounter, "Ambush", "Ambush");
        AddButton(t.Field("avoidButton").GetValue<Button>(), Encounter, "Avoid", "Avoid");
        AddButton(t.Field("proceedButton").GetValue<Button>(), Encounter, "Proceed", "Proceed");
    }

    private static void CollectMap()
    {
        var party = Gui.GameCampaign?.Party;

        if (!DmTravel.OnCampaignMap || party == null || party.InTravel)
        {
            Clear(Map);   // travel started, or not on the campaign map
            return;
        }

        var travelWindow = Gui.GuiService?.GetScreen<TravelPreparationModal>();

        if (travelWindow != null && travelWindow.Visible)
        {
            return;   // the travel window covers the map: no marker clicks/counts under it
        }

        if (Time.unscaledTime >= _nextLabelScan)
        {
            _labels = UnityEngine.Object.FindObjectsOfType<CampaignLocationLabel>();
            _nextLabelScan = Time.unscaledTime + 1f;
        }

        var nodes = Gui.GameCampaign.GameCampaignMap?.GameCampaignNodes;

        if (nodes == null)
        {
            return;
        }

        foreach (var label in _labels)
        {
            var node = label != null ? label.GuiCampaignNode?.GameCampaignNode : null;

            if (node == null || !label.gameObject.activeInHierarchy)
            {
                continue;
            }

            var index = Array.IndexOf(nodes, node);

            if (index < 0)
            {
                continue;
            }

            var box = label.HitBox != null ? label.HitBox.transform as RectTransform : label.transform as RectTransform;
            AddRect(box, Map, index.ToString(CultureInfo.InvariantCulture), label.GuiCampaignNode.Title);
        }
    }

    private static void CollectRest()
    {
        if (Gui.GameLocation == null)
        {
            Clear(Rest);
            return;
        }

        var modal = Gui.GuiService?.GetScreen<RestModal>();

        var open = modal != null && modal.Visible;

        // A player who closes the rest window (or walks away from the bed) takes the rest vote back.
        if (IsVoter && _myRestWindowOpen && !open && MyVote(Rest) != null)
        {
            DmNetwork.Send(DmNetwork.DmCommand.Vote, Rest, string.Empty);
        }

        _myRestWindowOpen = open;

        if (!open)
        {
            return;   // the others' votes stay while this window is shut (the DM's usually is)
        }

        if (modal.CurrentRestStage != RestDefinitions.RestStage.BeforeRest)
        {
            Clear(Rest);   // a rest started
            return;
        }

        AddButton(modal.RestBeforePanel?.StartShortRestButton, Rest, "Short", "Short rest");
        AddButton(modal.RestBeforePanel?.StartLongRestButton, Rest, "Long", "Long rest");
    }

    // Travel window (TravelPreparationModal), on any PC: the pace votes for its place under the pace
    // list; and a player's own look at a trip ends when his window closes (route back to the DM's).
    private static void CollectTravelWindow()
    {
        _paceSummary = Rect.zero;
        var modal = Gui.GuiService?.GetScreen<TravelPreparationModal>();
        var visible = DmTravel.OnCampaignMap && modal != null && modal.Visible;

        if (_previewOpen && !visible)
        {
            _previewOpen = false;
            RestoreHostRoute();
        }

        if (!visible)
        {
            return;
        }

        var dropdown = Traverse.Create(modal).Field("travelPaceDropdown").GetValue<Component>();
        var rect = dropdown != null && dropdown.gameObject.activeInHierarchy ? dropdown.transform as RectTransform : null;

        if (rect != null && TryScreenRect(rect, out var screen))
        {
            _paceSummary = screen;
        }
    }

    private static GameCampaignNode WindowPlace => _previewOpen ? _previewNode : _hostNode;

    private static int NodeIndex(GameCampaignNode node)
    {
        var nodes = Gui.GameCampaign?.GameCampaignMap?.GameCampaignNodes;
        return node == null || nodes == null ? -1 : Array.IndexOf(nodes, node);
    }

    // A player clicked a marker: his own travel window for that place (his PC only).
    private static void OpenPreview(Target target)
    {
        var map = Gui.GameCampaign?.GameCampaignMap;
        var party = Gui.GameCampaign?.Party;
        var modal = Gui.GuiService?.GetScreen<TravelPreparationModal>();

        if (map == null || party == null || modal == null || party.InTravel
            || !int.TryParse(target.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
            || index < 0 || index >= map.GameCampaignNodes.Length)
        {
            return;
        }

        var node = map.GameCampaignNodes[index];

        if (node == party.CurrentNode)
        {
            DmOverlay.Show("The party is already here.");
            return;
        }

        map.SelectNode(node);   // this PC's route only (the game's own route calculation)
        _previewNode = node;
        _previewOpen = true;

        if (!modal.Visible)
        {
            modal.Show();
        }
        else
        {
            modal.RefreshNow();
        }
    }

    // The DM's selection again on this PC (route + marker highlight) - after a player's own look.
    internal static void RestoreHostRoute()
    {
        var map = Gui.GameCampaign?.GameCampaignMap;

        if (map == null)
        {
            return;
        }

        if (_hostNode != null)
        {
            map.SelectNode(_hostNode);
            _hostNode.Selected = _hostSelected;
        }
        else
        {
            map.ResetAllNodes();
        }
    }

    internal static void HostSelected(GameCampaignNode node, bool selected)
    {
        if (selected)
        {
            _hostNode = node;
        }

        _hostSelected = selected && node != null;

        // A player looking at another trip keeps his own route on screen until he closes his window
        // (it is put back before any travel starts - see BeforeTravel).
        if (_previewOpen && selected && IsVoter)
        {
            var map = Gui.GameCampaign?.GameCampaignMap;
            map?.SelectNode(_previewNode);
        }
    }

    // Every PC, right before the DM's travel starts: a player's own look ends and his route is the DM's.
    internal static void BeforeTravel()
    {
        if (!IsVoter)
        {
            return;
        }

        if (_previewOpen)
        {
            _previewOpen = false;
            Gui.GuiService?.GetScreen<TravelPreparationModal>()?.Hide(instant: true);
        }

        RestoreHostRoute();
    }

    // A player's Travel button in his own window: his vote = this place + the pace he picked.
    internal static void VoteTrip(TravelPreparationModal modal)
    {
        var place = _previewOpen ? _previewNode : null;
        var index = NodeIndex(place);

        if (index < 0)
        {
            DmOverlay.Show("Click a place on the map to look at a trip, then use its Travel button to vote.");
            return;
        }

        var pace = Gui.GamepadActive
            ? Traverse.Create(modal).Field("travelPaceSelector").Property("CurrentSelection").GetValue<int>()
            : Traverse.Create(Traverse.Create(modal).Field("travelPaceDropdown").GetValue<Component>()).Property("value").GetValue<int>();
        var paces = modal.TravelPaces;
        var paceName = pace >= 0 && pace < paces.Count ? PaceTitle(paces[pace]) : "pace " + pace;

        DmNetwork.Send(DmNetwork.DmCommand.Vote, Map, index.ToString(CultureInfo.InvariantCulture) + "|" + pace.ToString(CultureInfo.InvariantCulture));
        DmOverlay.Show($"Your vote: {new GuiCampaignNode(place).Title}, {paceName} pace (right-click the place to take it back). The DM decides.");
        modal.Hide();
    }

    private static string PaceTitle(TravelPaceDefinition pace)
    {
        try
        {
            return Gui.Localize(pace.GuiPresentation.Title);
        }
        catch
        {
            // Safe to ignore: only a name is missing, and the game's internal name is shown instead.
            return pace.Name;
        }
    }

    private static void AddButton(Button button, string group, string key, string label)
    {
        if (button != null && button.gameObject.activeInHierarchy)
        {
            AddRect(button.transform as RectTransform, group, key, label);
        }
    }

    private static void AddRect(RectTransform rect, string group, string key, string label)
    {
        if (rect == null)
        {
            return;
        }

        if (TryScreenRect(rect, out var screen))
        {
            Targets.Add(new Target { Group = group, Key = key, Label = label, Screen = screen });
        }
    }

    private static bool TryScreenRect(RectTransform rect, out Rect screen)
    {
        var canvas = rect.GetComponentInParent<Canvas>();
        var root = canvas != null ? canvas.rootCanvas : null;
        var camera = root == null || root.renderMode == RenderMode.ScreenSpaceOverlay ? null : root.worldCamera;

        rect.GetWorldCorners(Corners);
        var min = RectTransformUtility.WorldToScreenPoint(camera, Corners[0]);
        var max = RectTransformUtility.WorldToScreenPoint(camera, Corners[2]);
        screen = Rect.MinMaxRect(Mathf.Min(min.x, max.x), Mathf.Min(min.y, max.y), Mathf.Max(min.x, max.x), Mathf.Max(min.y, max.y));
        return screen.width >= 2f && screen.height >= 2f;
    }

    // ========================================================================================
    // Drawing (every PC, main screen): a small count on each choice that has votes
    // ========================================================================================

    internal static bool IsMouseOverPanel()
    {
        if (_restPanel.width <= 0f)
        {
            return false;
        }

        var mouse = Input.mousePosition;
        return _restPanel.Contains(new Vector2(mouse.x, Screen.height - mouse.y));
    }

    internal static void OnGUI()
    {
        _restPanel = Rect.zero;
        var restPanel = DmNetwork.IsHost && (HasRestVotes() || _restRefused) && Gui.GameLocation != null && !Targets.Any(t => t.Group == Rest);
        var tripBanner = DmNetwork.IsHost && DmTravel.OnCampaignMap ? TripVotesText() : null;

        if (Targets.Count == 0 && _paceSummary.width <= 0f && !restPanel && tripBanner == null)
        {
            return;
        }

        _badgeStyle ??= new GUIStyle(GUI.skin.box)
        {
            fontSize = 20,
            fontStyle = FontStyle.Bold,
            alignment = TextAnchor.MiddleCenter,
            normal = { textColor = new Color(1f, 0.85f, 0.3f) }
        };
        _restStyle ??= new GUIStyle(GUI.skin.box) { fontSize = 18, alignment = TextAnchor.MiddleCenter, normal = { textColor = new Color(1f, 0.85f, 0.3f) } };
        _restButtonStyle ??= new GUIStyle(GUI.skin.button) { fontSize = 16 };

        foreach (var target in Targets)
        {
            var count = TargetCount(target);

            if (count == 0)
            {
                continue;
            }

            // Top-right corner of the choice (GUI y grows down).
            var size = 32f;
            var box = new Rect(target.Screen.xMax - size * 0.7f, Screen.height - target.Screen.yMax - size * 0.3f, size, size);
            GUI.Box(box, string.Empty);
            GUI.Box(box, string.Empty);
            GUI.Box(box, count.ToString(CultureInfo.InvariantCulture), _badgeStyle);
        }

        // Votes for this window's place, by pace - under the travel window's pace list (everyone).
        var place = WindowPlace;
        var placeIndex = NodeIndex(place);

        if (_paceSummary.width > 0f && placeIndex >= 0)
        {
            var modal = Gui.GuiService?.GetScreen<TravelPreparationModal>();
            var paces = modal?.TravelPaces;

            if (paces != null && paces.Count > 0)
            {
                var parts = new List<string>();

                for (var i = 0; i < paces.Count; i++)
                {
                    parts.Add($"{PaceTitle(paces[i])}: {Count(Map, placeIndex.ToString(CultureInfo.InvariantCulture) + "|" + i.ToString(CultureInfo.InvariantCulture))}");
                }

                var text = $"Votes for {new GuiCampaignNode(place).Title} - " + string.Join("   ", parts);
                var width = Mathf.Max(_paceSummary.width, _restStyle.CalcSize(new GUIContent(text)).x + 24f);
                var rect = new Rect(_paceSummary.center.x - width / 2f, Screen.height - _paceSummary.yMin + 6f, width, 34f);
                GUI.Box(rect, string.Empty);
                GUI.Box(rect, text, _restStyle);
            }
        }

        // The DM, on the campaign map: every trip vote at a glance, as players vote and take votes back
        // (v0.21.6, Pyrae 11-26: quicker to choose; display only).
        if (tripBanner != null)
        {
            var width = Mathf.Min(Screen.width - 40f, _restStyle.CalcSize(new GUIContent(tripBanner)).x + 40f);
            // Below the top-of-screen message and the ENCOUNTER - DM banner (DmOverlay, from y = 40).
            var rect = new Rect((Screen.width - width) / 2f, 186f, width, 40f);
            GUI.Box(rect, string.Empty);
            GUI.Box(rect, string.Empty);
            GUI.Box(rect, tripBanner, _restStyle);
        }

        // The DM: rest votes + the buttons to start the rest (a long rest's window is only on the
        // player's PC who used the bed or campfire).
        if (restPanel)
        {
            var rect = new Rect((Screen.width - 640f) / 2f, 96f, 640f, 84f);
            _restPanel = rect;
            GUI.Box(rect, string.Empty);
            GUI.Box(rect, string.Empty);
            var buttonWidth = (rect.width - 40f) / 3f;
            var y = rect.y + 42f;

            if (_restRefused)
            {
                // The game's own check said no: the DM decides (no timer - Pyrae 11-26).
                var what = _refusedType == RuleDefinitions.RestType.LongRest ? "long" : "short";
                GUI.Label(new Rect(rect.x, rect.y + 4f, rect.width, 32f), $"No {what} rest - the game says: {_refusedReason}", _restStyle);

                var canWait = _refusedType == RuleDefinitions.RestType.LongRest && _refusedFlag == TooSoonFlag;

                if (GUI.Button(new Rect(rect.x + 10f, y, buttonWidth, 34f), $"Rest anyway ({what})", _restButtonStyle))
                {
                    _restRefused = false;
                    DoStartRest(_refusedType, "past the game's check: " + _refusedReason);
                }

                // v0.21.6: the game's own way for a long rest too soon.
                if (canWait && GUI.Button(new Rect(rect.x + 20f + buttonWidth, y, buttonWidth, 34f), "Wait for a new day, then rest", _restButtonStyle))
                {
                    _restRefused = false;
                    DoWaitThenRest();
                }

                if (GUI.Button(new Rect(rect.x + 30f + buttonWidth * 2f, y, buttonWidth, 34f), "Cancel", _restButtonStyle))
                {
                    _restRefused = false;
                }
            }
            else
            {
                GUI.Label(new Rect(rect.x, rect.y + 4f, rect.width, 32f),
                    $"Rest votes - Short rest: {Count(Rest, "Short")}   Long rest: {Count(Rest, "Long")}", _restStyle);

                if (GUI.Button(new Rect(rect.x + 10f, y, buttonWidth, 34f), "Start short rest", _restButtonStyle))
                {
                    StartRest(RuleDefinitions.RestType.ShortRest);
                }

                if (GUI.Button(new Rect(rect.x + 20f + buttonWidth, y, buttonWidth, 34f), "Start long rest", _restButtonStyle))
                {
                    StartRest(RuleDefinitions.RestType.LongRest);
                }

                if (GUI.Button(new Rect(rect.x + 30f + buttonWidth * 2f, y, buttonWidth, 34f), "Clear votes", _restButtonStyle))
                {
                    DmNetwork.Send(DmNetwork.DmCommand.Vote, Rest, "*clear*");
                }
            }
        }
    }

    // The game's own "start rest" command (every PC rests together). The game's own checks first
    // (e.g. a long rest too soon, a fight going on); if one fails the panel shows why, with
    // "Rest anyway" and "Cancel" (Pyrae 11-26: no timer, the DM selects).
    private static void StartRest(RuleDefinitions.RestType type)
    {
        var resting = ServiceRepository.GetService<IGameRestingService>();
        var failure = string.Empty;

        if (resting != null && !resting.CanExecuteLocationRest(type, ref failure, shouldCheckPlayerPrivileges: false))
        {
            _restRefused = true;
            _refusedType = type;
            _refusedFlag = failure;
            _refusedReason = Localized(failure);
            return;
        }

        DoStartRest(type, null);
    }

    private static void DoStartRest(RuleDefinitions.RestType type, string note)
    {
        ServiceRepository.GetService<ICommandService>()?.StartRest(type, consumeFood: true);
        DmNetwork.Send(DmNetwork.DmCommand.Vote, Rest, "*clear*");
        Main.Log($"DM started a {(type == RuleDefinitions.RestType.LongRest ? "long" : "short")} rest{(note == null ? string.Empty : " (" + note + ")")}");
    }

    // A long rest too soon: the game's own answer is "wait until the start of a new day, then rest"
    // (FunctorStartLongRest.DoWaitLongRest - the bed's Yes). v0.21.6, Pyrae 11-26.
    internal const string TooSoonFlag = "Failure/&FailureFlagCannotRestTooOften";

    private static void DoWaitThenRest()
    {
        var time = ServiceRepository.GetService<IGameService>()?.Game?.GameCampaign?.GameTime?.TimeInfo;

        if (time == null)
        {
            return;
        }

        var hours = 24 - time.Hour + 1;   // the game's own formula
        ServiceRepository.GetService<ICommandService>()?.StartDeferredLongRest(hours);
        DmNetwork.Send(DmNetwork.DmCommand.Vote, Rest, "*clear*");
        Main.Log($"DM: wait {hours} h for a new day, then a long rest");
    }

    // A player's Yes to the bed's "wait for a new day?" question: his long-rest vote (the game would
    // have started the wait and the rest for everyone - Pyrae's test 11-26).
    internal static void VoteWaitThenRest()
    {
        DmNetwork.Send(DmNetwork.DmCommand.Vote, Rest, "Long");
        DmOverlay.Show("Your vote: long rest (after waiting for a new day). The DM decides.");
    }

    // A rest that Finishing Business would have put to its own vote from a player's PC: his rest vote here.
    internal static void VoteRest(bool shortRest)
    {
        DmNetwork.Send(DmNetwork.DmCommand.Vote, Rest, shortRest ? "Short" : "Long");
        DmOverlay.Show($"Your vote: {(shortRest ? "short" : "long")} rest. The DM decides.");
    }

    private static string Localized(string key)
    {
        try
        {
            return string.IsNullOrEmpty(key) ? "not allowed right now." : Gui.Localize(key);
        }
        catch
        {
            // Safe to ignore: only a translation is missing, and the untranslated text is shown instead.
            return key;
        }
    }

    // "Trip votes:  Oakhurst (Normal) 1   ·   Ravine (Fast) 1" - null when there are none.
    private static string TripVotesText()
    {
        var inRoom = PhotonNetwork.CurrentRoom?.Players;
        var counts = new Dictionary<string, int>();

        foreach (var pair in Votes)
        {
            if ((inRoom == null || inRoom.ContainsKey(pair.Key)) && pair.Value.TryGetValue(Map, out var key) && !string.IsNullOrEmpty(key))
            {
                counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;
            }
        }

        if (counts.Count == 0)
        {
            return null;
        }

        var nodes = Gui.GameCampaign?.GameCampaignMap?.GameCampaignNodes;
        var paces = Gui.GuiService?.GetScreen<TravelPreparationModal>()?.TravelPaces;
        var parts = new List<string>();

        foreach (var pair in counts.OrderByDescending(p => p.Value))
        {
            var bits = pair.Key.Split('|');
            var place = "?";
            var pace = string.Empty;

            if (bits.Length > 0 && int.TryParse(bits[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
                && nodes != null && index >= 0 && index < nodes.Length)
            {
                place = new GuiCampaignNode(nodes[index]).Title;
            }

            if (bits.Length > 1 && int.TryParse(bits[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p2)
                && paces != null && p2 >= 0 && p2 < paces.Count)
            {
                pace = " (" + PaceTitle(paces[p2]) + ")";
            }

            parts.Add($"{place}{pace} {pair.Value}");
        }

        return "Trip votes:   " + string.Join("   ·   ", parts);
    }

    private static bool HasRestVotes() => Gui.GameLocation != null && (Count(Rest, "Short") > 0 || Count(Rest, "Long") > 0);
}

// Players' PCs: the encounter window's buttons look clickable again (the game greys them for
// non-hosts); clicking them votes (DmVote) instead of acting.
[HarmonyPatch(typeof(EncounterRequestModal), "RefreshButtonsStatus")]
internal static class DmVoteEncounterButtonsPatch
{
    private static void Postfix(Button ___fightButton, Button ___ambushButton, Button ___avoidButton, Button ___proceedButton)
    {
        try
        {
            if (!DmVote.IsVoter)
            {
                return;
            }

            foreach (var button in new[] { ___fightButton, ___ambushButton, ___avoidButton, ___proceedButton })
            {
                if (button != null)
                {
                    button.interactable = true;
                }
            }
        }
        catch (Exception ex)
        {
            DmErrors.Report("Votes", "encounter buttons", ex);
        }
    }
}

// Players' PCs: the encounter buttons' own actions don't run - the click is a vote.
[HarmonyPatch]
internal static class DmVoteBlockPlayerActionsPatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        foreach (var name in new[] { "OnFightCb", "OnAvoidCb", "OnProceedCb" })
        {
            var method = AccessTools.Method(typeof(EncounterRequestModal), name);

            if (method != null)
            {
                yield return method;
            }
        }
    }

    private static bool Prefix() => !DmVote.IsVoter;
}

// Players' PCs: the rest buttons' own actions don't run either. Runs BEFORE Finishing Business: its own
// handling of these buttons can start a wait and a rest, or move the party to a campfire, by itself.
[HarmonyPatch]
internal static class DmVoteBlockPlayerRestPatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(RestModal), nameof(RestModal.OnStartShortRestCb));
        yield return AccessTools.Method(typeof(RestModal), nameof(RestModal.OnStartLongRestCb));
    }

    [HarmonyPriority(Priority.First)]
    private static bool Prefix() => !DmVote.IsVoter;
}

// Every PC, only when Finishing Business is installed: its "every player approves" vote is skipped for
// rests (the DM decides them). Any other action goes to its vote as usual.
[HarmonyPatch]
internal static class DmRestApprovalPatch
{
    private static System.Reflection.MethodBase _method;

    internal static bool Active => _method != null;

    // Without Finishing Business there is nothing to patch, and Harmony skips this class.
    private static bool Prepare()
    {
        var type = AccessTools.TypeByName("SolastaUnfinishedBusiness.Models.MultiplayerApprovalContext");
        _method ??= type == null ? null : AccessTools.Method(type, "MustWaitForApprovalWithSubjectName");
        return _method != null;
    }

    private static System.Reflection.MethodBase TargetMethod() => _method;

    // __0 = its ApprovalAction (an enum of its own, read by name). Result true = "wait, don't start it".
    private static bool Prefix(object __0, ref bool __result)
    {
        var action = __0?.ToString();

        if (!DmNetwork.IsMultiplayer || !IsRest(action))
        {
            return true;
        }

        // The DM's rest starts at once. A player's never starts by itself, whatever way he asked for it.
        __result = DmVote.IsVoter;

        if (__result)
        {
            try
            {
                DmVote.VoteRest(action == "ShortRest");
            }
            catch (Exception ex)
            {
                DmErrors.Report("Votes", "rest vote", ex);   // still no rest: only the DM starts one
            }
        }

        return false;
    }

    // ShortRest, LongRest, CampfireLongRest, WaitAndLongRest, CampfireWaitAndLongRest
    internal static bool IsRest(string action) => action != null && action.EndsWith("Rest", StringComparison.Ordinal);
}

// Every PC: which place the DM selected (the game's synced SelectNode / UnselectNode commands).
[HarmonyPatch(typeof(LocalCommandManager), nameof(LocalCommandManager.SelectNode))]
internal static class DmVoteHostSelectPatch
{
    private static void Postfix(GameCampaignNode node)
    {
        try
        {
            DmVote.HostSelected(node, true);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Votes", "the DM's selected place", ex);
        }
    }
}

[HarmonyPatch(typeof(LocalCommandManager), nameof(LocalCommandManager.UnselectNode))]
internal static class DmVoteHostUnselectPatch
{
    private static void Postfix(GameCampaignNode node)
    {
        try
        {
            DmVote.HostSelected(node, false);
        }
        catch (Exception ex)
        {
            DmErrors.Report("Votes", "the DM's selected place", ex);
        }
    }
}

// Every PC, right before the DM's travel starts: a player's PC travels the DM's route, not the one he
// was looking at.
[HarmonyPatch(typeof(LocalCommandManager), nameof(LocalCommandManager.StartTravel))]
internal static class DmVoteBeforeTravelPatch
{
    private static void Prefix()
    {
        try
        {
            DmVote.BeforeTravel();
        }
        catch (Exception ex)
        {
            DmErrors.Report("Votes", "putting back the DM's route", ex);
        }
    }
}

// Players' own travel windows never send the game's "preparing travel" commands (only the host
// prepares travel; a player's look at a trip stays on his PC).
[HarmonyPatch]
internal static class DmVoteTravelNoEchoPatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(NetworkingManager), nameof(NetworkingManager.StartPrepareTravel));
        yield return AccessTools.Method(typeof(NetworkingManager), nameof(NetworkingManager.StopPrepareTravel));
    }

    private static bool Prefix() => !DmVote.IsVoter;
}

// Players' own travel window: its Travel button is their vote (place + pace); Teleport and travel
// settings do nothing for them (only the DM starts travel).
[HarmonyPatch]
internal static class DmVoteTravelButtonsPatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        foreach (var name in new[] { "OnStartTravelCb", "OnTeleportCb", "OnTravelSettingsCb" })
        {
            var method = AccessTools.Method(typeof(TravelPreparationModal), name);

            if (method != null)
            {
                yield return method;
            }
        }
    }

    private static bool Prefix(TravelPreparationModal __instance, System.Reflection.MethodBase __originalMethod)
    {
        if (!DmVote.IsVoter)
        {
            return true;
        }

        if (__originalMethod.Name == "OnStartTravelCb")
        {
            try
            {
                DmVote.VoteTrip(__instance);
            }
            catch (Exception ex)
            {
                DmErrors.Report("Votes", "travel vote", ex);
            }
        }
        else
        {
            DmOverlay.Show("Only the DM starts travel - use Travel in this window to vote for the trip.");
        }

        return false;
    }
}

// Players' PCs: the bed's "you already rested today - wait for a new day?" Yes would start the wait and
// the long rest for everyone (the game's StartDeferredLongRest command) - it becomes a long-rest vote
// (v0.21.6, Pyrae's test 11-26: the laptop rested with no vote shown).
[HarmonyPatch(typeof(FunctorStartLongRest), "DoWaitLongRest")]
internal static class DmVoteWaitRestPatch
{
    // Before Finishing Business, which would move the party to the campfire from here.
    [HarmonyPriority(Priority.First)]
    private static bool Prefix()
    {
        if (!DmVote.IsVoter)
        {
            return true;
        }

        try
        {
            DmVote.VoteWaitThenRest();
        }
        catch (Exception ex)
        {
            DmErrors.Report("Votes", "rest vote", ex);   // still no rest: only the DM starts one
        }

        return false;
    }
}

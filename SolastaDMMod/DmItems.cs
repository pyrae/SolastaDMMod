using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TA;
using UnityEngine;

namespace SolastaDMMod;

// DM items ("Items" tab of the DM menu). Three parts:
//   Give  - pick an item (search + filters), how many, identified or not, then either put it in a
//           hero's pack or drop it on the ground where the DM clicks.
//   Take  - pick a hero, pick one of their items (worn or in the pack), how many, then where it
//           goes: destroyed, dropped at their feet, dropped where the DM clicks, or moved to
//           another hero.
//   Coins - add or remove any of the five coin types from the shared party purse.
//
// Pyrae's rules (2026-11-07): completely silent for the players (no floating text, no combat-log
// line - the DM narrates); a hero who can't carry the weight is refused (never pushed over the
// limit); works any time, in combat and while paused.
//
// Every change is a synced DM command, so each PC creates/removes the same items on the same tick
// (new items get the same ids everywhere, like the Dungeon Maker's own "give item" action).
internal static class DmItems
{
    // ============================================================================================
    // Item list
    // ============================================================================================

    private sealed class Entry
    {
        internal ItemDefinition Item;
        internal string Title, Category, Rarity, Info, Tip;
        internal bool Magical, Campaign, InDungeonMaker;
    }

    private static List<Entry> _all;
    private static List<Entry> _filtered = new();
    private static readonly string[] FilterNames = { "Category", "Rarity", "Magic", "List" };
    private static readonly string[] FilterValues = { "All", "All", "All", "Dungeon Maker + campaign" };
    private static readonly string[] FilterDefaults = { "All", "All", "All", "Dungeon Maker + campaign" };
    private static readonly Dictionary<string, List<string>> FilterOptions = new();
    private static int _openFilter = -1;
    private static Rect _filterButtonRect;
    private static string _search = string.Empty, _lastSearch;
    private static bool _filtersChanged = true;
    private static Vector2 _listScroll, _filterScroll, _takeScroll;
    private static Entry _selected;

    // Give settings
    private static string _quantity = "1";
    private static bool _identified;
    private static ulong _giveHero;

    // Take settings
    private static ulong _takeHero;
    private static ulong _takeItem;
    private static string _takeQuantity = "1";

    // Coins (Platinum, Gold, Electrum, Silver, Copper - the game's order)
    private static readonly string[] CoinNames = { "Platinum", "Gold", "Electrum", "Silver", "Copper" };
    private static readonly string[] CoinInput = { "0", "0", "0", "0", "0" };

    private static int _part;   // 0 Give, 1 Take, 2 Coins
    private static GUIStyle _rowStyle, _rowSelectedStyle, _smallButtonStyle;

    // Waiting for a click on the map (drop on the ground)
    private enum Mode { None, DropGiven, DropTaken }

    private static Mode _mode;
    private static bool _clickReady;

    internal static bool IsTargeting => _mode != Mode.None;

    // ============================================================================================
    // Panel
    // ============================================================================================

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        _smallButtonStyle ??= new GUIStyle(GUI.skin.button) { fontSize = 14, padding = new RectOffset(6, 6, 3, 3) };
        _rowStyle ??= new GUIStyle(GUI.skin.button) { alignment = TextAnchor.MiddleLeft, fontSize = 15 };
        _rowSelectedStyle ??= new GUIStyle(_rowStyle) { fontStyle = FontStyle.Bold };

        var part = GUILayout.Toolbar(_part, new[] { "Give", "Take", "Coins" }, buttonStyle, GUILayout.Width(420), GUILayout.Height(32));

        if (part != _part)
        {
            _part = part;
            _openFilter = -1;
        }

        GUILayout.Space(6);


        switch (_part)
        {
            case 0:
                DrawGive(labelStyle, buttonStyle);
                break;
            case 1:
                DrawTake(labelStyle, buttonStyle);
                break;
            default:
                DrawCoins(labelStyle, buttonStyle);
                break;
        }
    }

    internal static void ClosePopups() => _openFilter = -1;

    // --- Give -----------------------------------------------------------------------------------

    private static void DrawGive(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        BuildListIfNeeded();

        var e = Event.current;

        GUILayout.BeginHorizontal();
        GUILayout.Label("Search", labelStyle, GUILayout.Width(70));
        _search = GUILayout.TextField(_search, GUILayout.Width(220), GUILayout.Height(30));
        GUILayout.Space(10);

        for (var i = 0; i < FilterNames.Length; i++)
        {
            if (GUILayout.Button($"{FilterNames[i]}: {FilterValues[i]} ▼", _smallButtonStyle, GUILayout.Height(30)))
            {
                _openFilter = _openFilter == i ? -1 : i;
                _filterScroll = Vector2.zero;
            }

            if (e.type == EventType.Repaint && _openFilter == i)
            {
                _filterButtonRect = GUILayoutUtility.GetLastRect();
            }
        }

        GUILayout.Space(10);

        // Reset, like Spawn mobs and Cast spell (v0.21.6, Pyrae 11-26: the tabs should match): every
        // filter back to its starting value, search cleared.
        if (GUILayout.Button("Reset", _smallButtonStyle, GUILayout.Height(30)) && _openFilter < 0)
        {
            for (var i = 0; i < FilterValues.Length; i++)
            {
                FilterValues[i] = FilterDefaults[i];
            }

            _search = string.Empty;
            GUIUtility.keyboardControl = 0;
            _filtersChanged = true;
            _listScroll = Vector2.zero;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        if (_search != _lastSearch)
        {
            _lastSearch = _search;
            _filtersChanged = true;
        }

        ApplyFiltersIfNeeded();

        // While a filter list is open, nothing underneath takes clicks.
        GUI.enabled = _openFilter < 0;

        GUILayout.Label($"{_filtered.Count} item(s)   (Name / Category / Rarity / Weight / Price)", labelStyle);
        // While a filter list is open the mouse wheel belongs to it, not to this list.
        var wheelForPopup = _openFilter >= 0 && e.type == EventType.ScrollWheel;

        if (wheelForPopup)
        {
            e.type = EventType.Ignore;
        }

        // The list takes whatever room the rest of the tab leaves.
        _listScroll = GUILayout.BeginScrollView(_listScroll, GUILayout.ExpandHeight(true));

        foreach (var entry in _filtered)
        {
            var style = entry == _selected ? _rowSelectedStyle : _rowStyle;

            if (GUILayout.Button((entry == _selected ? "► " : "   ") + entry.Title + "   |  " + entry.Info, style, GUILayout.Height(26))
                && _openFilter < 0)
            {
                _selected = entry;
                _identified = false;
            }

            if (_openFilter < 0)
            {
                DmTooltip.ForLastRow(entry.Tip);
            }
        }

        GUILayout.EndScrollView();
        DmTooltip.EndList();

        if (wheelForPopup)
        {
            e.type = EventType.ScrollWheel;
        }
        GUILayout.Space(4);

        if (_selected == null)
        {
            GUILayout.Label("Pick an item from the list.", labelStyle);
            GUI.enabled = true;
            DrawFilterPopup();
            return;
        }

        var item = _selected.Item;

        // How many + identified
        GUILayout.BeginHorizontal();
        GUILayout.Label("How many", labelStyle, GUILayout.Width(100));
        QuantityField(ref _quantity, 999, buttonStyle);
        GUILayout.Space(30);

        var canBeUnidentified = item.Magical && item.RequiresIdentification;
        var oldEnabled = GUI.enabled;
        GUI.enabled = oldEnabled && canBeUnidentified;
        _identified = GUILayout.Toggle(_identified && canBeUnidentified, " Identified", buttonStyle, GUILayout.Width(160), GUILayout.Height(30));
        GUI.enabled = oldEnabled;

        if (!canBeUnidentified)
        {
            GUILayout.Label("(no identifying needed)", labelStyle);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        // Who gets it
        GUILayout.BeginHorizontal();
        GUILayout.Label("Give to", labelStyle, GUILayout.Width(100));
        var heroes = Heroes();

        if (heroes.All(h => h.Guid != _giveHero))
        {
            _giveHero = heroes.Count > 0 ? heroes[0].Guid : 0;
        }

        foreach (var hero in heroes)
        {
            if (GUILayout.Toggle(hero.Guid == _giveHero, HeroLabel(hero), buttonStyle, GUILayout.Height(30)))
            {
                _giveHero = hero.Guid;
            }
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        var target = heroes.FirstOrDefault(h => h.Guid == _giveHero);

        if (GUILayout.Button(target == null ? "Put in pack" : $"Put in {target.Name}'s pack", buttonStyle, GUILayout.Width(330), GUILayout.Height(36))
            && target != null)
        {
            RequestGive(target);
        }

        GUILayout.Space(12);

        if (GUILayout.Button("Drop on the ground (click a spot)", buttonStyle, GUILayout.Width(360), GUILayout.Height(36)))
        {
            StartDrop(Mode.DropGiven);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUI.enabled = true;
        DrawFilterPopup();
    }

    private static void DrawFilterPopup()
    {
        if (_openFilter < 0)
        {
            return;
        }

        var options = FilterOptions[FilterNames[_openFilter]];
        var rect = new Rect(_filterButtonRect.x, _filterButtonRect.yMax, Mathf.Max(260f, _filterButtonRect.width),
            Mathf.Min(400f, options.Count * 30f + 10));

        GUI.Box(rect, string.Empty);
        GUI.Box(rect, string.Empty);
        GUILayout.BeginArea(rect);
        _filterScroll = GUILayout.BeginScrollView(_filterScroll);

        foreach (var option in options)
        {
            if (GUILayout.Button(option, _smallButtonStyle, GUILayout.Height(26)))
            {
                FilterValues[_openFilter] = option;
                _openFilter = -1;
                _filtersChanged = true;
                _listScroll = Vector2.zero;
                break;
            }
        }

        GUILayout.EndScrollView();
        GUILayout.EndArea();
    }

    // --- Take -----------------------------------------------------------------------------------

    private static void DrawTake(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        var heroes = Heroes();

        GUILayout.BeginHorizontal();
        GUILayout.Label("Take from", labelStyle, GUILayout.Width(110));

        if (heroes.All(h => h.Guid != _takeHero))
        {
            _takeHero = heroes.Count > 0 ? heroes[0].Guid : 0;
            _takeItem = 0;
        }

        foreach (var hero in heroes)
        {
            if (GUILayout.Toggle(hero.Guid == _takeHero, HeroLabel(hero), buttonStyle, GUILayout.Height(30)) && hero.Guid != _takeHero)
            {
                _takeHero = hero.Guid;
                _takeItem = 0;
            }
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        var from = heroes.FirstOrDefault(h => h.Guid == _takeHero);

        if (from == null)
        {
            GUILayout.Label("No heroes in the party.", labelStyle);
            return;
        }

        var slots = ItemSlots(from).ToList();
        GUILayout.Label($"{from.Name} has {slots.Count} item(s)   (carrying {Weight(from.CharacterInventory.ComputeCarriedWeight())} of {Weight(MaxCarry(from))})", labelStyle);

        _takeScroll = GUILayout.BeginScrollView(_takeScroll, GUILayout.ExpandHeight(true));
        RulesetInventorySlot picked = null;

        foreach (var slot in slots)
        {
            var item = slot.EquipedItem;
            var isPicked = item.Guid == _takeItem;

            if (isPicked)
            {
                picked = slot;
            }

            var where = slot.SlotTypeDefinition.Name == EquipmentDefinitions.SlotTypeContainer ? "pack" : "worn: " + SlotTitle(slot);
            var count = item.StackCount > 1 ? $"  x{item.StackCount}" : string.Empty;
            var unknown = item.ItemDefinition.Magical && item.ItemDefinition.RequiresIdentification && !item.Identified ? "  (unidentified)" : string.Empty;
            var text = (isPicked ? "► " : "   ") + TitleOf(item.ItemDefinition) + count + unknown + "   |  " + where;

            if (GUILayout.Button(text, isPicked ? _rowSelectedStyle : _rowStyle, GUILayout.Height(26)))
            {
                _takeItem = item.Guid;
                _takeQuantity = item.StackCount.ToString(CultureInfo.InvariantCulture);
            }

            DmTooltip.ForLastRow(TipFor(item.ItemDefinition));
        }

        GUILayout.EndScrollView();
        DmTooltip.EndList();
        GUILayout.Space(4);

        if (picked == null)
        {
            GUILayout.Label("Pick one of their items.", labelStyle);
            return;
        }

        var stack = picked.EquipedItem.StackCount;

        GUILayout.BeginHorizontal();
        GUILayout.Label("How many", labelStyle, GUILayout.Width(100));

        if (stack > 1)
        {
            QuantityField(ref _takeQuantity, stack, buttonStyle);
            GUILayout.Label($"of {stack}", labelStyle);
        }
        else
        {
            GUILayout.Label("1", labelStyle);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        GUILayout.Label("Then", labelStyle, GUILayout.Width(100));

        if (GUILayout.Button("Destroy it", buttonStyle, GUILayout.Height(34)))
        {
            RequestTake(from, picked.EquipedItem, TakeDestination.Gone, null, null);
        }

        if (GUILayout.Button($"Drop at {from.Name}'s feet", buttonStyle, GUILayout.Height(34)))
        {
            RequestTake(from, picked.EquipedItem, TakeDestination.Feet, null, null);
        }

        if (GUILayout.Button("Drop where I click", buttonStyle, GUILayout.Height(34)))
        {
            StartDrop(Mode.DropTaken);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        GUILayout.Label("Or give to", labelStyle, GUILayout.Width(100));

        foreach (var hero in heroes.Where(h => h.Guid != from.Guid))
        {
            if (GUILayout.Button(HeroLabel(hero), buttonStyle, GUILayout.Height(34)))
            {
                RequestTake(from, picked.EquipedItem, TakeDestination.Hero, hero, null);
            }
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
    }

    // --- Coins ----------------------------------------------------------------------------------

    private static void DrawCoins(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        var purse = Gui.GameCampaign?.Party?.Treasury?.CurrencyAmounts;

        GUILayout.Label("PARTY PURSE (shared by the whole party)", labelStyle);

        for (var i = 0; i < CoinNames.Length; i++)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(CoinNames[i], labelStyle, GUILayout.Width(120));
            GUILayout.Label("has " + (purse != null && purse.Length > i ? purse[i].ToString("N0", CultureInfo.InvariantCulture) : "?"),
                labelStyle, GUILayout.Width(170));
            CoinInput[i] = GUILayout.TextField(CoinInput[i], GUILayout.Width(110), GUILayout.Height(30));
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        GUILayout.Space(8);
        GUILayout.BeginHorizontal();

        if (GUILayout.Button("Add to the purse", buttonStyle, GUILayout.Width(240), GUILayout.Height(36)))
        {
            RequestCoins(add: true);
        }

        GUILayout.Space(12);

        if (GUILayout.Button("Remove from the purse", buttonStyle, GUILayout.Width(260), GUILayout.Height(36)))
        {
            RequestCoins(add: false);
        }

        GUILayout.Space(12);

        if (GUILayout.Button("Clear", buttonStyle, GUILayout.Width(100), GUILayout.Height(36)))
        {
            for (var i = 0; i < CoinInput.Length; i++)
            {
                CoinInput[i] = "0";
            }
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
        GUILayout.Label("Removing takes exactly those coins (no making change); a coin type never goes below 0.", labelStyle);
    }

    // --- Small helpers for the panel -------------------------------------------------------------

    private static void QuantityField(ref string text, int max, GUIStyle buttonStyle)
    {
        var value = ParseQuantity(text, max);

        if (GUILayout.Button("–", buttonStyle, GUILayout.Width(40), GUILayout.Height(30)))
        {
            value = Math.Max(1, value - 1);
            text = value.ToString(CultureInfo.InvariantCulture);
        }

        text = GUILayout.TextField(text, GUILayout.Width(60), GUILayout.Height(30));

        if (GUILayout.Button("+", buttonStyle, GUILayout.Width(40), GUILayout.Height(30)))
        {
            value = Math.Min(max, ParseQuantity(text, max) + 1);
            text = value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static int ParseQuantity(string text, int max) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? Mathf.Clamp(n, 1, max) : 1;

    private static string HeroLabel(RulesetCharacterHero hero) =>
        DmSideline.IsSidelined(hero) ? hero.Name + " (sidelined)" : hero.Name;

    private static string Weight(float pounds) => pounds.ToString("0.#", CultureInfo.InvariantCulture) + " lb";

    private static float MaxCarry(RulesetCharacterHero hero)
    {
        hero.ComputeEncumbranceThresholds(out _, out _, out var max);
        return max;
    }

    private static string SlotTitle(RulesetInventorySlot slot)
    {
        var name = slot.SlotTypeDefinition.Name;
        return name.EndsWith("Slot", StringComparison.Ordinal) ? name.Substring(0, name.Length - 4) : name;
    }

    // ============================================================================================
    // Building and filtering the item list
    // ============================================================================================

    private static void BuildListIfNeeded()
    {
        if (_all != null)
        {
            return;
        }

        var platform = ServiceRepository.GetService<IGamingPlatformService>();
        var campaignItems = new HashSet<string>(
            ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaign?.UserItems?.Select(u => u.InternalName)
            ?? Enumerable.Empty<string>());

        _all = new List<Entry>();

        foreach (var item in DatabaseRepository.GetDatabase<ItemDefinition>())
        {
            if (item == null || item.GuiPresentation == null || item.GuiPresentation.Hidden || item.IsWealthPile)
            {
                continue;
            }

            if (platform != null && !platform.IsContentPackAvailable(item.ContentPack))
            {
                continue;
            }

            var magical = item.Magical;
            var category = CategoryOf(item);
            var rarity = magical ? RarityTitle(item.ItemRarity) : "Mundane";
            var price = PlainCost(item.Costs);

            _all.Add(new Entry
            {
                Item = item,
                Title = TitleOf(item),
                Category = category,
                Rarity = rarity,
                Magical = magical,
                Campaign = campaignItems.Contains(item.Name),
                InDungeonMaker = item.InDungeonEditor,
                Info = $"{category}  |  {rarity}  |  {Weight(item.Weight)}  |  {(string.IsNullOrEmpty(price) ? "-" : price)}"
                       + (campaignItems.Contains(item.Name) ? "  |  campaign item" : string.Empty),
                Tip = ItemTip(item, category, rarity, price, campaignItems.Contains(item.Name))
            });
        }

        // Several entries can share a display name: show the internal name next to those.
        foreach (var group in _all.GroupBy(x => x.Title).Where(g => g.Count() > 1))
        {
            foreach (var entry in group)
            {
                entry.Title = $"{entry.Title}  [{entry.Item.Name}]";
            }
        }

        _all = _all.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase).ToList();

        FilterOptions["Category"] = new[] { "All" }.Concat(_all.Select(x => x.Category).Distinct().OrderBy(x => x)).ToList();
        FilterOptions["Rarity"] = new List<string> { "All", "Mundane", "Common", "Uncommon", "Rare", "Very rare", "Legendary" };
        FilterOptions["Magic"] = new List<string> { "All", "Magical", "Not magical" };
        FilterOptions["List"] = new List<string> { "Dungeon Maker + campaign", "Campaign items only", "Everything" };
    }

    private static void ApplyFiltersIfNeeded()
    {
        if (!_filtersChanged)
        {
            return;
        }

        _filtersChanged = false;
        var text = _search.Trim();

        _filtered = _all.Where(x =>
                (text.Length == 0
                 || x.Title.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0
                 || x.Item.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                && (FilterValues[0] == "All" || x.Category == FilterValues[0])
                && (FilterValues[1] == "All" || x.Rarity == FilterValues[1])
                && (FilterValues[2] == "All" || x.Magical == (FilterValues[2] == "Magical"))
                && FilterValues[3] switch
                {
                    "Campaign items only" => x.Campaign,
                    "Everything" => true,
                    _ => x.InDungeonMaker || x.Campaign
                })
            .ToList();

        if (_selected != null && !_filtered.Contains(_selected))
        {
            _selected = null;
        }
    }

    // "15 gp", "2 gp 5 sp" - the game's own price text uses coin symbols our menu can't show.
    private static readonly string[] CoinShort = { "pp", "gp", "ep", "sp", "cp" };

    internal static string PlainCost(int[] costs)
    {
        if (costs == null)
        {
            return string.Empty;
        }

        var parts = new List<string>();

        for (var i = 0; i < Math.Min(5, costs.Length); i++)
        {
            if (costs[i] > 0)
            {
                parts.Add(costs[i].ToString(CultureInfo.InvariantCulture) + " " + CoinShort[i]);
            }
        }

        return string.Join(" ", parts);
    }

    private static string TipFor(ItemDefinition item)
    {
        BuildListIfNeeded();
        return _all.FirstOrDefault(x => x.Item == item)?.Tip;
    }

    private static string ItemTip(ItemDefinition item, string category, string rarity, string price, bool campaign)
    {
        var lines = new List<string>
        {
            $"<b>{TitleOf(item)}</b>   ({item.Name})",
            DmTooltip.Source(item.ContentPack, campaign),
            $"{category}, {rarity}, {Weight(item.Weight)}" + (string.IsNullOrEmpty(price) ? string.Empty : ", " + price)
                + (item.Magical && item.RequiresIdentification ? "  -  needs identifying" : string.Empty)
        };

        var description = DmTooltip.Description(item.GuiPresentation);

        if (description.Length > 0)
        {
            lines.Add(string.Empty);
            lines.Add(description);
        }

        return string.Join("\n", lines);
    }

    internal static string TitleOf(ItemDefinition item)
    {
        string title;

        try
        {
            title = new GuiItemDefinition(item).Title;
        }
        catch
        {
            // Safe to ignore: only a name is missing, and the game's internal name is shown instead.
            title = null;
        }

        return string.IsNullOrWhiteSpace(title) || title.Contains("/&") ? item.Name : title.Trim();
    }

    internal static string CategoryOf(ItemDefinition item)
    {
        if (item.IsWeapon) return "Weapon";
        if (item.IsAmmunition) return "Ammunition";
        if (item.IsArmor) return "Armor";
        if (item.IsUsableDevice) return "Magic device / potion / scroll";
        if (item.IsSpellbook) return "Spellbook";
        if (item.IsFocusItem) return "Spell focus";
        if (item.IsTool) return "Tool";
        if (item.IsMusicalInstrument) return "Instrument";
        if (item.IsLightSourceItem) return "Light source";
        if (item.IsFood) return "Food";
        if (item.IsDocument) return "Document";
        if (item.IsStarterPack) return "Starter pack";
        if (item.IsContainerItem) return "Container";
        if (item.IsFactionRelic) return "Faction relic";
        return "Other";
    }

    internal static string RarityTitle(RuleDefinitions.ItemRarity rarity) => rarity switch
    {
        RuleDefinitions.ItemRarity.Common => "Common",
        RuleDefinitions.ItemRarity.Uncommon => "Uncommon",
        RuleDefinitions.ItemRarity.Rare => "Rare",
        RuleDefinitions.ItemRarity.VeryRare => "Very rare",
        _ => "Legendary"
    };

    // ============================================================================================
    // Party heroes (only heroes have an inventory; includes sidelined heroes)
    // ============================================================================================

    private static List<RulesetCharacterHero> Heroes() =>
        Gui.GameCampaign?.Party?.CharactersList?
            .Select(c => c?.RulesetCharacter as RulesetCharacterHero)
            .Where(h => h?.CharacterInventory != null)
            .ToList() ?? new List<RulesetCharacterHero>();

    private static RulesetCharacterHero FindHero(string id)
    {
        if (!ulong.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var guid))
        {
            return null;
        }

        return Heroes().FirstOrDefault(h => h.Guid == guid);
    }

    private static IEnumerable<RulesetInventorySlot> ItemSlots(RulesetCharacterHero hero) =>
        hero.CharacterInventory.EnumerateAllSlots().Where(s => s.EquipedItem != null);

    private static bool TryHeroCell(RulesetCharacterHero hero, out int3 cell)
    {
        cell = default;
        var service = ServiceRepository.GetService<IGameLocationCharacterService>();

        var character = service?.PartyCharacters.Concat(service.InactivePartyCharacters)
            .FirstOrDefault(c => c?.RulesetCharacter == hero);

        if (character == null)
        {
            return false;
        }

        cell = character.LocationPosition;
        return true;
    }

    private static string Id(ulong guid) => guid.ToString(CultureInfo.InvariantCulture);

    // ============================================================================================
    // Requests (DM's PC) - checked here first so the DM gets a clear message, then sent to every PC
    // ============================================================================================

    private enum TakeDestination { Gone = 0, Feet = 1, Cell = 2, Hero = 3 }

    private static readonly int[] NoCell = new int[0];

    private static bool CanSend()
    {
        if (!DmNetwork.DmTools || !DmNetwork.IsHost)
        {
            DmOverlay.Show("Items: only the host (DM) can do this.");
            return false;
        }

        return true;
    }

    private static void RequestGive(RulesetCharacterHero hero)
    {
        if (_selected == null || !CanSend())
        {
            return;
        }

        var count = ParseQuantity(_quantity, 999);
        var why = hero == null ? null : CarryProblem(hero, _selected.Item.Weight * count);

        if (why != null)
        {
            DmOverlay.Show(why + " Nothing given - you can drop it on the ground instead.");
            return;
        }

        DmNetwork.Send(DmNetwork.DmCommand.ItemGive, _selected.Item.Name, count, _identified, hero == null ? string.Empty : Id(hero.Guid), NoCell);
    }

    private static void RequestTake(RulesetCharacterHero from, RulesetItem item, TakeDestination destination, RulesetCharacterHero to, int[] cell)
    {
        if (!CanSend())
        {
            return;
        }

        var count = item.StackCount > 1 ? ParseQuantity(_takeQuantity, item.StackCount) : 1;

        if (destination == TakeDestination.Hero)
        {
            var why = CarryProblem(to, item.ItemDefinition.Weight * count);

            if (why != null)
            {
                DmOverlay.Show(why + " Nothing moved.");
                return;
            }
        }

        if (destination == TakeDestination.Feet && !TryHeroCell(from, out _))
        {
            DmOverlay.Show($"Can't find where {from.Name} is on this map. Nothing taken.");
            return;
        }

        DmNetwork.Send(DmNetwork.DmCommand.ItemTake, Id(from.Guid), Id(item.Guid), count, (int)destination,
            to == null ? string.Empty : Id(to.Guid), cell ?? NoCell);
    }

    private static void RequestCoins(bool add)
    {
        if (!CanSend())
        {
            return;
        }

        var amounts = new int[5];

        for (var i = 0; i < 5; i++)
        {
            amounts[i] = int.TryParse(CoinInput[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? Math.Max(0, n) : 0;
        }

        if (amounts.All(a => a == 0))
        {
            DmOverlay.Show("Coins: type an amount first.");
            return;
        }

        DmNetwork.Send(DmNetwork.DmCommand.Coins, amounts, add);
    }

    // Pyrae: a hero who can't carry it is refused (the game's own carrying limit, 15 x Strength).
    private static string CarryProblem(RulesetCharacterHero hero, float addedWeight)
    {
        if (hero.CanCarryWeight(addedWeight))
        {
            return null;
        }

        return $"{hero.Name} can't carry that: {Weight(addedWeight)} more, carrying " +
               $"{Weight(hero.CharacterInventory.ComputeCarriedWeight())} of {Weight(MaxCarry(hero))}.";
    }

    // ============================================================================================
    // Dropping on the ground: click a spot on the map
    // ============================================================================================

    private static void StartDrop(Mode mode)
    {
        if (!CanSend())
        {
            return;
        }

        _mode = mode;
        _clickReady = false;
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show("Click a spot on the ground to drop the item (right-click or Esc cancels).");
    }

    internal static void Cancel(string why)
    {
        if (_mode == Mode.None)
        {
            return;
        }

        _mode = Mode.None;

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
            Cancel("Drop cancelled.");
            DmSpawnMenu.OpenOnTab(DmSpawnMenu.ItemsTab);
        }
    }

    private static readonly int[] HeightTries = { 0, -1, 1 };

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

        if (cursor is not CursorLocation location || !location.HoveredLocationSectorID.IsValid)
        {
            DmOverlay.Show("No floor under the mouse - pick another spot.");
            return true;
        }

        var positioning = ServiceRepository.GetService<IGameLocationPositioningService>();
        var hovered = location.HoveredLocation;
        int[] cell = null;

        foreach (var dy in HeightTries)
        {
            var tryCell = new int3(hovered.x, hovered.y + dy, hovered.z);

            if (positioning.CanStayAtPosition_Floor(tryCell, groundOnly: true))
            {
                cell = new[] { tryCell.x, tryCell.y, tryCell.z };
                break;
            }
        }

        if (cell == null)
        {
            DmOverlay.Show("No floor there - pick another spot.");
            return true;
        }

        var mode = _mode;
        _mode = Mode.None;

        if (mode == Mode.DropGiven && _selected != null)
        {
            DmNetwork.Send(DmNetwork.DmCommand.ItemGive, _selected.Item.Name, ParseQuantity(_quantity, 999), _identified, string.Empty, cell);
        }
        else if (mode == Mode.DropTaken)
        {
            var from = Heroes().FirstOrDefault(h => h.Guid == _takeHero);
            var item = from == null ? null : ItemSlots(from).Select(s => s.EquipedItem).FirstOrDefault(i => i.Guid == _takeItem);

            if (item == null)
            {
                DmOverlay.Show("That item is gone - nothing dropped.");
            }
            else
            {
                RequestTake(from, item, TakeDestination.Cell, null, cell);
            }
        }

        DmSpawnMenu.OpenOnTab(DmSpawnMenu.ItemsTab);
        return true;
    }

    internal static bool HandleRightClick()
    {
        if (_mode == Mode.None)
        {
            return false;
        }

        Cancel("Drop cancelled.");
        DmSpawnMenu.OpenOnTab(DmSpawnMenu.ItemsTab);
        return true;
    }

    // ============================================================================================
    // The changes themselves (every PC, at the scheduled tick)
    // ============================================================================================

    internal static IEnumerator GiveAsync(string sender, string itemName, int count, bool identified, string heroId, int[] cell)
    {
        try
        {
            Give(sender, itemName, count, identified, heroId, cell);
        }
        catch (Exception ex)
        {
            Main.Log("Give item failed: " + ex);
            HostMessage("Give item failed - see the log.");
        }

        yield break;
    }

    internal static IEnumerator TakeAsync(string sender, string heroId, string itemId, int count, int destination, string toHeroId, int[] cell)
    {
        try
        {
            Take(sender, heroId, itemId, count, (TakeDestination)destination, toHeroId, cell);
        }
        catch (Exception ex)
        {
            Main.Log("Take item failed: " + ex);
            HostMessage("Take item failed - see the log.");
        }

        yield break;
    }

    internal static IEnumerator CoinsAsync(string sender, int[] amounts, bool add)
    {
        try
        {
            ChangeCoins(sender, amounts, add);
        }
        catch (Exception ex)
        {
            Main.Log("Coins failed: " + ex);
            HostMessage("Coins failed - see the log.");
        }

        yield break;
    }

    private static void HostMessage(string text)
    {
        if (DmNetwork.IsHost)
        {
            DmOverlay.Show(text);
        }
    }

    private static void Give(string sender, string itemName, int count, bool identified, string heroId, int[] cell)
    {
        var definition = DatabaseRepository.GetDatabase<ItemDefinition>().GetElement(itemName, true);

        if (definition == null)
        {
            Main.Log($"Give item: '{itemName}' not found on this PC.");
            HostMessage($"Item '{itemName}' not found.");
            return;
        }

        var title = TitleOf(definition);
        var hero = string.IsNullOrEmpty(heroId) ? null : FindHero(heroId);

        if (!string.IsNullOrEmpty(heroId) && hero == null)
        {
            HostMessage("Give item: that hero isn't in the party any more.");
            return;
        }

        // Checked again here (same on every PC) in case something changed since the DM pressed the button.
        if (hero != null)
        {
            var why = CarryProblem(hero, definition.Weight * count);

            if (why != null)
            {
                HostMessage(why + " Nothing given.");
                return;
            }
        }

        var items = MakeItems(definition, count, identified, hero?.Name);

        if (hero != null)
        {
            var given = 0;

            foreach (var item in items)
            {
                var stack = item.StackCount;

                // silent + no feedback: no combat-log line and no floating text for the players.
                if (hero.GrantItem(item, tryToEquip: false, bypassWeight: true, silent: true, autostack: true, feedbackOnCharacter: false))
                {
                    given += stack;
                }
                else if (item.Guid != 0)
                {
                    item.Unregister();
                }
            }

            Main.Log($"Items by {sender}: gave {given} x {title} to {hero.Name}");
            HostMessage(given == count ? $"Gave {count} x {title} to {hero.Name}." : $"Gave {given} of {count} x {title} to {hero.Name} (no room for the rest).");
            return;
        }

        var position = new int3(cell[0], cell[1], cell[2]);
        var ground = ServiceRepository.GetService<IGameLocationItemService>();

        foreach (var item in items)
        {
            ground.CreateItem(item, position, isLootDrop: false);
        }

        Main.Log($"Items by {sender}: dropped {count} x {title} at {position.x},{position.y},{position.z}");
        HostMessage($"Dropped {count} x {title} on the ground.");
    }

    // New items, split into stacks the game allows (non-stackable items: one each).
    private static List<RulesetItem> MakeItems(ItemDefinition definition, int count, bool identified, string ownerName)
    {
        var factory = ServiceRepository.GetService<IRulesetItemFactoryService>();
        var result = new List<RulesetItem>();
        var left = count;

        while (left > 0)
        {
            var size = definition.CanBeStacked ? Math.Min(left, Math.Max(1, definition.StackSize)) : 1;
            var item = factory.CreateStandardItem(definition, register: true, ownerName);
            SetStack(item, size);

            if (identified)
            {
                item.Identified = true;
                item.MagicDetected = true;
            }

            result.Add(item);
            left -= size;
        }

        return result;
    }

    private static void SetStack(RulesetItem item, int size)
    {
        if (!item.ItemDefinition.CanBeStacked)
        {
            return;
        }

        var attribute = item.GetAttribute("ItemStackCount");
        attribute.BaseValue = size;
        attribute.Refresh();
    }

    private static void Take(string sender, string heroId, string itemId, int count, TakeDestination destination, string toHeroId, int[] cell)
    {
        var from = FindHero(heroId);

        if (from == null || !ulong.TryParse(itemId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var itemGuid))
        {
            HostMessage("Take item: that hero isn't in the party any more.");
            return;
        }

        var slot = ItemSlots(from).FirstOrDefault(s => s.EquipedItem.Guid == itemGuid);

        if (slot == null)
        {
            HostMessage($"Take item: {from.Name} no longer has it.");
            return;
        }

        var item = slot.EquipedItem;
        var definition = item.ItemDefinition;
        var title = TitleOf(definition);
        count = Mathf.Clamp(count, 1, Math.Max(1, item.StackCount));

        // Where it goes - checked before anything is removed.
        var to = destination == TakeDestination.Hero ? FindHero(toHeroId) : null;
        var position = default(int3);

        switch (destination)
        {
            case TakeDestination.Hero:
                if (to == null)
                {
                    HostMessage("Take item: the other hero isn't in the party any more.");
                    return;
                }

                var why = CarryProblem(to, definition.Weight * count);

                if (why != null)
                {
                    HostMessage(why + " Nothing moved.");
                    return;
                }

                break;
            case TakeDestination.Feet:
                if (!TryHeroCell(from, out position))
                {
                    HostMessage($"Can't find where {from.Name} is on this map. Nothing taken.");
                    return;
                }

                break;
            case TakeDestination.Cell:
                position = new int3(cell[0], cell[1], cell[2]);
                break;
        }

        // Remove it: part of a stack, or the whole item (worn or in the pack). The slot's own unequip
        // is used (not LoseItem) so no combat-log line is written; the hero still refreshes AC etc.
        RulesetItem taken;
        var whole = count >= item.StackCount;

        if (!whole)
        {
            item.SpendStack(count);
            taken = ServiceRepository.GetService<IRulesetItemFactoryService>().CreateStandardItem(definition, register: true, to?.Name);
            SetStack(taken, count);
            taken.Identified = item.Identified;
            taken.MagicDetected = item.MagicDetected;
        }
        else
        {
            slot.UnequipItem();
            taken = item;
            taken.AttunedToCharacter = string.Empty;
        }

        var what = $"{count} x {title}";

        switch (destination)
        {
            case TakeDestination.Gone:
                taken.Unregister();
                Main.Log($"Items by {sender}: destroyed {what} from {from.Name}");
                HostMessage($"Destroyed {what} from {from.Name}.");
                break;

            case TakeDestination.Hero:
                if (to.GrantItem(taken, tryToEquip: false, bypassWeight: true, silent: true, autostack: true, feedbackOnCharacter: false))
                {
                    Main.Log($"Items by {sender}: moved {what} from {from.Name} to {to.Name}");
                    HostMessage($"Moved {what} from {from.Name} to {to.Name}.");
                }
                else if (TryHeroCell(to, out var feet))
                {
                    ServiceRepository.GetService<IGameLocationItemService>().CreateItem(taken, feet, isLootDrop: false);
                    Main.Log($"Items by {sender}: {to.Name} had no room for {what} - dropped at their feet");
                    HostMessage($"{to.Name} had no room - {what} dropped at their feet.");
                }
                else
                {
                    from.GrantItem(taken, tryToEquip: false, bypassWeight: true, silent: true, autostack: true, feedbackOnCharacter: false);
                    HostMessage($"{to.Name} had no room - {what} given back to {from.Name}.");
                }

                break;

            default:
                ServiceRepository.GetService<IGameLocationItemService>().CreateItem(taken, position, isLootDrop: false);
                Main.Log($"Items by {sender}: took {what} from {from.Name}, dropped at {position.x},{position.y},{position.z}");
                HostMessage($"Took {what} from {from.Name} and dropped it on the ground.");
                break;
        }

        if (whole && _takeItem == itemGuid)
        {
            _takeItem = 0;
        }
    }

    private static void ChangeCoins(string sender, int[] amounts, bool add)
    {
        var treasury = Gui.GameCampaign?.Party?.Treasury;
        var purse = treasury?.CurrencyAmounts;

        if (purse == null || purse.Length < 5 || amounts == null || amounts.Length < 5)
        {
            HostMessage("Coins: no party purse found.");
            return;
        }

        var parts = new List<string>();
        var shortOf = false;

        for (var i = 0; i < 5; i++)
        {
            if (amounts[i] <= 0)
            {
                continue;
            }

            if (add)
            {
                purse[i] += amounts[i];
                parts.Add($"{amounts[i]} {CoinNames[i].ToLowerInvariant()}");
            }
            else
            {
                var removed = Math.Min(purse[i], amounts[i]);
                shortOf |= removed < amounts[i];
                purse[i] -= removed;
                parts.Add($"{removed} {CoinNames[i].ToLowerInvariant()}");
            }
        }

        // Written straight into the purse (not GainAmounts / SpendAmount): those add a combat-log
        // line and SpendAmount only works in gold. TreasuryChanged refreshes the game's own screens.
        treasury.TreasuryChanged?.Invoke();

        var text = (add ? "Added " : "Removed ") + string.Join(", ", parts) + (add ? " to" : " from") + " the party purse";
        Main.Log($"Items by {sender}: {text}");
        HostMessage(text + (shortOf ? " (they didn't have that many of some coins - those went to 0)." : "."));
    }
}

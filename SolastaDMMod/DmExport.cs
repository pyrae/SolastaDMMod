using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SolastaDMMod;

// Settings tab "Export lists": writes every monster, spell and item in the game's database to CSV
// files (open in Excel) in the mod folder, Export\. Used to study duplicates and variants before
// reworking the spawn and spell lists.
internal static class DmExport
{
    private const GamingPlatformDefinitions.ContentPack UbPack = (GamingPlatformDefinitions.ContentPack)9999;

    internal static void Export()
    {
        try
        {
            var folder = Path.Combine(Main.ModEntry.Path, "Export");
            Directory.CreateDirectory(folder);

            var monsters = ExportMonsters(Path.Combine(folder, "monsters.csv"));
            var spells = ExportSpells(Path.Combine(folder, "spells.csv"));
            var items = ExportItems(Path.Combine(folder, "items.csv"));

            var text = $"Exported {monsters} monsters, {spells} spells, {items} items to Mods\\SolastaDMMod\\Export";
            Main.Log(text);
            DmOverlay.Show(text + ".");
        }
        catch (Exception ex)
        {
            Main.Log("Export failed: " + ex);
            DmOverlay.Show("Export failed - see the log.");
        }
    }

    // --- Monsters -------------------------------------------------------------------------------

    private static int ExportMonsters(string path)
    {
        var campaign = CampaignNames(c => c.UserMonsters?.Select(u => u.InternalName));
        var all = DatabaseRepository.GetDatabase<MonsterDefinition>().Where(m => m != null).ToList();
        var titleCounts = Counts(all.Select(m => Title(m.GuiPresentation, m.Name)));
        var families = DatabaseRepository.GetDatabase<CharacterFamilyDefinition>();

        var rows = new List<string[]>
        {
            new[]
            {
                "Name", "Title", "Same title count", "Source", "Content pack", "CR", "Type", "Size", "HP", "AC",
                "Alignment", "Default faction", "Dungeon Maker list", "Bestiary reference", "Bestiary reference title",
                "Legendary", "Senses", "Hidden", "Description"
            }
        };

        foreach (var m in all.OrderBy(m => Title(m.GuiPresentation, m.Name), StringComparer.OrdinalIgnoreCase))
        {
            var title = Title(m.GuiPresentation, m.Name);
            var family = families.GetElement(m.CharacterFamily ?? string.Empty, true);
            var senses = string.Join("; ", (m.Features ?? new List<FeatureDefinition>())
                .OfType<FeatureDefinitionSense>()
                .Select(s => $"{s.SenseType} {s.SenseRange}"));

            rows.Add(new[]
            {
                m.Name, title, titleCounts[title].ToString(CultureInfo.InvariantCulture),
                Source(m.ContentPack, campaign.Contains(m.Name)), m.ContentPack.ToString(),
                m.ChallengeRating.ToString(CultureInfo.InvariantCulture),
                family != null ? Title(family.GuiPresentation, family.Name) : m.CharacterFamily,
                m.SizeDefinition != null ? m.SizeDefinition.Name : string.Empty,
                m.StandardHitPoints.ToString(CultureInfo.InvariantCulture),
                m.ArmorClass.ToString(CultureInfo.InvariantCulture),
                m.Alignment, m.DefaultFaction, m.DungeonMakerPresence.ToString(),
                m.BestiaryReference != null ? m.BestiaryReference.Name : string.Empty,
                m.BestiaryReference != null ? Title(m.BestiaryReference.GuiPresentation, m.BestiaryReference.Name) : string.Empty,
                m.LegendaryCreature ? "yes" : string.Empty,
                senses,
                m.GuiPresentation != null && m.GuiPresentation.Hidden ? "yes" : string.Empty,
                Description(m.GuiPresentation)
            });
        }

        Write(path, rows);
        return all.Count;
    }

    // --- Spells ---------------------------------------------------------------------------------

    private static int ExportSpells(string path)
    {
        var all = DatabaseRepository.GetDatabase<SpellDefinition>().Where(s => s != null).ToList();
        var titleCounts = Counts(all.Select(s => Title(s.GuiPresentation, s.Name)));

        // Sub-spell -> its bundle ("master") spell.
        var masters = new Dictionary<SpellDefinition, SpellDefinition>();

        foreach (var bundle in all.Where(s => s.SpellsBundle && s.SubspellsList != null))
        {
            foreach (var sub in bundle.SubspellsList.Where(sub => sub != null && !masters.ContainsKey(sub)))
            {
                masters[sub] = bundle;
            }
        }

        // Spell -> the spell lists (class lists, monster lists...) it is on.
        var lists = new Dictionary<SpellDefinition, List<string>>();

        foreach (var list in DatabaseRepository.GetDatabase<SpellListDefinition>())
        {
            foreach (var spell in list.SpellsByLevel?.SelectMany(d => d.Spells ?? new List<SpellDefinition>()) ?? Enumerable.Empty<SpellDefinition>())
            {
                if (spell == null)
                {
                    continue;
                }

                if (!lists.TryGetValue(spell, out var names))
                {
                    lists[spell] = names = new List<string>();
                }

                if (!names.Contains(list.Name))
                {
                    names.Add(list.Name);
                }
            }
        }

        var rows = new List<string[]>
        {
            new[]
            {
                "Name", "Title", "Same title count", "Source", "Content pack", "Level", "School", "Implemented", "Hidden",
                "Is bundle", "Sub-spell of", "Sub-spells", "Ritual", "Concentration", "Casting time", "On spell lists",
                "Has effect", "Description"
            }
        };

        foreach (var s in all.OrderBy(s => Title(s.GuiPresentation, s.Name), StringComparer.OrdinalIgnoreCase))
        {
            var title = Title(s.GuiPresentation, s.Name);

            rows.Add(new[]
            {
                s.Name, title, titleCounts[title].ToString(CultureInfo.InvariantCulture),
                Source(s.ContentPack, false), s.ContentPack.ToString(),
                s.SpellLevel.ToString(CultureInfo.InvariantCulture), s.SchoolOfMagic,
                s.Implemented ? "yes" : "no",
                s.GuiPresentation != null && s.GuiPresentation.Hidden ? "yes" : string.Empty,
                s.SpellsBundle ? "yes" : string.Empty,
                masters.TryGetValue(s, out var master) ? master.Name : string.Empty,
                s.SpellsBundle && s.SubspellsList != null ? string.Join("; ", s.SubspellsList.Where(x => x != null).Select(x => x.Name)) : string.Empty,
                s.Ritual ? "yes" : string.Empty,
                s.RequiresConcentration ? "yes" : string.Empty,
                s.ActivationTime.ToString(),
                lists.TryGetValue(s, out var on) ? string.Join("; ", on) : string.Empty,
                s.EffectDescription != null ? "yes" : "no",
                Description(s.GuiPresentation)
            });
        }

        Write(path, rows);
        return all.Count;
    }

    // --- Items ----------------------------------------------------------------------------------

    private static int ExportItems(string path)
    {
        var campaign = CampaignNames(c => c.UserItems?.Select(u => u.InternalName));
        var all = DatabaseRepository.GetDatabase<ItemDefinition>().Where(i => i != null).ToList();
        var titleCounts = Counts(all.Select(DmItems.TitleOf));

        var rows = new List<string[]>
        {
            new[]
            {
                "Name", "Title", "Same title count", "Source", "Content pack", "Category", "Rarity", "Magical",
                "Dungeon Maker list", "Hidden", "Weight (lb)", "Cost", "Description"
            }
        };

        foreach (var i in all.OrderBy(DmItems.TitleOf, StringComparer.OrdinalIgnoreCase))
        {
            var title = DmItems.TitleOf(i);
            string cost;

            try
            {
                cost = DmItems.PlainCost(i.Costs);
            }
            catch (Exception ex)
            {
                DmErrors.Report("Export", "an item's price", ex);
                cost = string.Empty;
            }

            rows.Add(new[]
            {
                i.Name, title, titleCounts[title].ToString(CultureInfo.InvariantCulture),
                Source(i.ContentPack, campaign.Contains(i.Name)), i.ContentPack.ToString(),
                DmItems.CategoryOf(i), i.Magical ? DmItems.RarityTitle(i.ItemRarity) : "Mundane",
                i.Magical ? "yes" : string.Empty,
                i.InDungeonEditor ? "yes" : string.Empty,
                i.GuiPresentation != null && i.GuiPresentation.Hidden ? "yes" : string.Empty,
                i.Weight.ToString("0.##", CultureInfo.InvariantCulture),
                cost,
                Description(i.GuiPresentation)
            });
        }

        Write(path, rows);
        return all.Count;
    }

    // --- Helpers --------------------------------------------------------------------------------

    private static HashSet<string> CampaignNames(Func<UserCampaign, IEnumerable<string>> pick)
    {
        var campaign = ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaign;
        return new HashSet<string>(campaign == null ? Enumerable.Empty<string>() : pick(campaign) ?? Enumerable.Empty<string>());
    }

    private static string Source(GamingPlatformDefinitions.ContentPack pack, bool campaign) =>
        campaign ? "Your campaign"
        : pack == UbPack ? "Finishing Business"
        : pack == GamingPlatformDefinitions.ContentPack.BaseGame ? "Base game"
        : "DLC " + pack;

    private static Dictionary<string, int> Counts(IEnumerable<string> titles)
    {
        var counts = new Dictionary<string, int>();

        foreach (var t in titles)
        {
            counts[t] = counts.TryGetValue(t, out var n) ? n + 1 : 1;
        }

        return counts;
    }

    private static string Title(GuiPresentation gui, string fallback)
    {
        string title = null;

        try
        {
            if (gui != null && !string.IsNullOrEmpty(gui.Title))
            {
                title = Gui.Localize(gui.Title);
            }
        }
        catch
        {
            // Safe to ignore: only a name is missing, and the game's internal name is shown instead.
            title = null;
        }

        return string.IsNullOrWhiteSpace(title) || title.Contains("/&") ? fallback : title.Trim();
    }

    private static string Description(GuiPresentation gui)
    {
        try
        {
            if (gui == null || string.IsNullOrEmpty(gui.Description))
            {
                return string.Empty;
            }

            var text = Gui.Localize(gui.Description);
            return text.Contains("/&") ? string.Empty : text.Replace("\r", " ").Replace("\n", " ").Trim();
        }
        catch (Exception ex)
        {
            DmErrors.Report("Export", "a description", ex);
            return string.Empty;
        }
    }

    private static void Write(string path, List<string[]> rows)
    {
        var sb = new StringBuilder();

        foreach (var row in rows)
        {
            sb.AppendLine(string.Join(",", row.Select(Csv)));
        }

        // UTF-8 with BOM so Excel shows accented names correctly.
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    private static string Csv(string value)
    {
        value ??= string.Empty;
        return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}

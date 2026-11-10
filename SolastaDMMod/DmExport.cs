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
            var traps = ExportTraps(Path.Combine(folder, "traps.csv"));
            var trapObjects = ExportTrapObjects(Path.Combine(folder, "trap-objects.csv"));

            var text = $"Exported {monsters} monsters, {spells} spells, {items} items, {traps} trap effects, {trapObjects} trap objects to Mods\\SolastaDMMod\\Export";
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
            catch
            {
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

    // --- Trap effects (Pyrae, 2026-11-09: DM traps for effect and narration) ---------------------
    // Every environment ("trap") effect: what it does and which animations it has. The mod's own
    // DMSpell_ wrappers are left out.

    private static int ExportTraps(string path)
    {
        var all = DatabaseRepository.GetDatabase<EnvironmentEffectDefinition>()
            .Where(t => t != null && !t.Name.StartsWith(DmSpellTool.WrapperPrefix, StringComparison.Ordinal)).ToList();

        var rows = new List<string[]>
        {
            new[]
            {
                "Name", "Title", "Dungeon Maker list", "Content pack", "Shape", "Target type", "Range", "Size 1", "Size 2",
                "Duration", "Recurrent", "Save", "Save DC", "Damage", "Conditions", "Cloud object (proxy)", "Topology",
                "Other forms", "Animations", "Description"
            }
        };

        foreach (var t in all.OrderBy(t => Title(t.GuiPresentation, t.Name), StringComparer.OrdinalIgnoreCase))
        {
            var d = t.EffectDescription;

            if (d == null)
            {
                rows.Add(new[] { t.Name, Title(t.GuiPresentation, t.Name), t.InDungeonEditor ? "yes" : string.Empty, t.ContentPack.ToString() });
                continue;
            }

            var forms = d.EffectForms ?? new List<EffectForm>();
            var damage = string.Join("; ", forms.Where(f => f.FormType == EffectForm.EffectFormType.Damage && f.DamageForm != null)
                .Select(f => $"{f.DamageForm.DiceNumber}{f.DamageForm.DieType.ToString().ToLowerInvariant()} {f.DamageForm.DamageType.Replace("Damage", string.Empty)}"));
            var conditions = string.Join("; ", forms.Where(f => f.FormType == EffectForm.EffectFormType.Condition && f.ConditionForm?.ConditionDefinition != null)
                .Select(f => $"{f.ConditionForm.Operation} {Title(f.ConditionForm.ConditionDefinition.GuiPresentation, f.ConditionForm.ConditionDefinition.Name)}"));
            var proxy = string.Join("; ", forms.Where(f => f.FormType == EffectForm.EffectFormType.Summon && f.SummonForm != null)
                .Select(f => f.SummonForm.SummonType == SummonForm.Type.EffectProxy ? f.SummonForm.EffectProxyDefinitionName : "summon " + f.SummonForm.MonsterDefinitionName));
            var other = string.Join("; ", forms.Select(f => f.FormType)
                .Where(f => f is not (EffectForm.EffectFormType.Damage or EffectForm.EffectFormType.Condition or EffectForm.EffectFormType.Summon or EffectForm.EffectFormType.Topology))
                .Distinct().Select(f => f.ToString()));

            rows.Add(new[]
            {
                t.Name, Title(t.GuiPresentation, t.Name), t.InDungeonEditor ? "yes" : string.Empty, t.ContentPack.ToString(),
                d.ShapeType.ToString(), d.TargetType.ToString(), d.RangeType.ToString(),
                d.TargetParameter.ToString(CultureInfo.InvariantCulture), d.TargetParameter2.ToString(CultureInfo.InvariantCulture),
                d.DurationType == RuleDefinitions.DurationType.Instantaneous ? "Instantaneous" : $"{d.DurationParameter} {d.DurationType}",
                d.RecurrentEffect == RuleDefinitions.RecurrentEffect.No ? string.Empty : d.RecurrentEffect.ToString(),
                d.HasSavingThrow ? d.SavingThrowAbility : string.Empty,
                d.HasSavingThrow ? d.FixedSavingThrowDifficultyClass.ToString(CultureInfo.InvariantCulture) : string.Empty,
                damage, conditions, proxy,
                d.HasFormOfType(EffectForm.EffectFormType.Topology) ? "yes" : string.Empty,
                other, Animations(d.EffectParticleParameters),
                Description(t.GuiPresentation)
            });
        }

        Write(path, rows);
        return all.Count;
    }

    private static string Animations(EffectParticleParameters p)
    {
        if (p == null)
        {
            return string.Empty;
        }

        var has = new List<string>();

        void Check(string label, Func<UnityEngine.GameObject> get)
        {
            try
            {
                if (get() != null)
                {
                    has.Add(label);
                }
            }
            catch
            {
                has.Add(label + "(error)");
            }
        }

        Check("caster", () => p.CasterParticle);
        Check("casterSelf", () => p.CasterSelfParticle);
        Check("effect", () => p.EffectParticle);
        Check("zone", () => p.ZoneParticle);
        Check("beforeImpact", () => p.BeforeImpactParticle);
        Check("impact", () => p.ImpactParticle);
        Check("target", () => p.TargetParticle);
        Check("cellStart", () => p.ActiveEffectCellStartParticle);
        Check("cell", () => p.ActiveEffectCellParticle);
        Check("surfaceStart", () => p.ActiveEffectSurfaceStartParticle);
        return string.Join(", ", has);
    }

    // Dungeon Maker objects that are traps (names / titles mentioning a trap), for reference.
    private static int ExportTrapObjects(string path)
    {
        var all = DatabaseRepository.GetDatabase<GadgetBlueprint>()
            .Where(g => g != null && (g.Name.IndexOf("trap", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      Title(g.GuiPresentation, g.Name).IndexOf("trap", StringComparison.OrdinalIgnoreCase) >= 0)).ToList();

        var rows = new List<string[]> { new[] { "Name", "Title", "Content pack", "Description" } };

        foreach (var g in all.OrderBy(g => Title(g.GuiPresentation, g.Name), StringComparer.OrdinalIgnoreCase))
        {
            rows.Add(new[] { g.Name, Title(g.GuiPresentation, g.Name), g.ContentPack.ToString(), Description(g.GuiPresentation) });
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
        : pack == UbPack ? "Unfinished Business"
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
        catch
        {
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

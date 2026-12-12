using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AddressableAssets;

namespace SolastaDMMod;

// Monster look changes (v0.24.0, work list item 6 - Pyrae 2026-12-06): a tag in a Dungeon Maker custom
// monster's description changes how every copy of that monster looks:
//     [look: scale 0.5, tint light blue, effect frost]
//   * scale N      - model size times N (0.5 = half size). Visual only: the squares it fills stay its
//                    Dungeon Maker size.
//   * effect NAME  - borrows another creature's attached effect (frost, fire, air, earth, fey, ghost,
//                    spectral, light, plant), or "effect from <internal monster name>".
//   * tint COLOR   - recolors the normal model (its materials' color multiplied by COLOR; v0.24.2,
//                    Pyrae 12-06: "we need to see the monster and add a color").
//   * glow COLOR   - the v0.24.0 tint: a borrowed character shader with colored rim light - see-through
//                    and glowing like the game's fey beasts ("glow COLOR from <internal name>" picks
//                    the shader's source, default FeyWolf).
// Everything else in the description stays; the tag itself is removed from the in-game description so
// players never see it (the Dungeon Maker still shows it).
//
// How the game does it (decompiled code, 12-06): every custom monster gets its own MonsterDefinition
// (UserCharacter.CreateMonsterDefinition -> MonsterDefinition.Copy -> new MonsterPresentation(reference)),
// built on every PC when the campaign loads - so a change here is per custom monster, visual only, and
// identical on every PC (no network needed). UB replaces CreateMonsterDefinition with a prefix; a postfix
// still runs after it. Model size: RulesetCharacterMonster.GetModelScale (patched below, so it also covers
// looks whose size comes from a presentation definition). Shader + colors and the attached effect:
// GraphicsCharacterMonster.SetupAfterAnimator reads MonsterPresentation.CustomShader /
// OverrideCharacterShaderColors / First|SecondCharacterShaderColor and GetAttachedParticles.
internal static class DmLooks
{
    internal sealed class Look
    {
        public float Scale = 1f;
        public string Effect = string.Empty;       // source monster name
        public Color? Tint;                        // v0.24.2: material recolor
        public float Strength = DefaultStrength;   // v0.24.3: how strongly the tint shows (0.1 - 1)
        public bool NoEffect;                      // v0.24.3: "effect none" - take away the monster's own effect
        public string Grid = string.Empty;         // v0.24.3: grid size (Tiny ... Gargantuan) - a rule, not a look
        public Color? Glow;                        // the v0.24.0 shader rim color
        public string ShaderFrom = string.Empty;   // source monster name (glow)
        public string Raw = string.Empty;
    }

    private static readonly Regex TagRegex = new(@"\[\s*look\s*:([^\]]*)\]", RegexOptions.IgnoreCase);

    // The game's own creatures that carry an attached effect (resources.assets, read 12-06).
    internal static readonly Dictionary<string, string> Effects = new(StringComparer.OrdinalIgnoreCase)
    {
        ["frost"] = "Ice_Elemental",
        ["ice"] = "Ice_Elemental",
        ["fire"] = "Fire_Elemental",
        ["air"] = "Air_Elemental",
        ["wind"] = "Air_Elemental",
        ["earth"] = "Earth_Elemental",
        ["fey"] = "FeyWolf",
        ["ghost"] = "Ghost_Wolf",
        ["spectral"] = "SpectralSpider",
        ["light"] = "CubeOfLight",
        ["plant"] = "ShamblingMound_MonsterDefinition"
    };

    // v0.24.3 (Pyrae 12-06, a bit colorblind): bright, bold choices first; the panel shows them in this order.
    internal static readonly Dictionary<string, Color> Colors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["red"] = new Color(1f, 0.1f, 0.1f),
        ["orange"] = new Color(1f, 0.5f, 0f),
        ["yellow"] = new Color(1f, 0.95f, 0.1f),
        ["yellow green"] = new Color(0.65f, 1f, 0.1f),
        ["green"] = new Color(0.1f, 0.9f, 0.1f),
        ["cyan"] = new Color(0f, 0.95f, 1f),
        ["light blue"] = new Color(0.45f, 0.75f, 1f),
        ["blue"] = new Color(0.1f, 0.3f, 1f),
        ["indigo"] = new Color(0.3f, 0.1f, 0.75f),
        ["purple"] = new Color(0.65f, 0.15f, 0.95f),
        ["magenta"] = new Color(1f, 0.1f, 0.85f),
        ["pink"] = new Color(1f, 0.5f, 0.75f),
        ["white"] = new Color(1f, 1f, 1f),
        ["gray"] = new Color(0.55f, 0.55f, 0.55f),
        ["black"] = new Color(0.05f, 0.05f, 0.05f),
        ["brown"] = new Color(0.55f, 0.32f, 0.1f),
        ["gold"] = new Color(1f, 0.8f, 0.2f),
        ["dark red"] = new Color(0.55f, 0.05f, 0.05f),
        ["dark green"] = new Color(0.1f, 0.45f, 0.1f),
        ["grey"] = new Color(0.55f, 0.55f, 0.55f),
        ["lime"] = new Color(0.65f, 1f, 0.1f),
        ["violet"] = new Color(0.65f, 0.15f, 0.95f)
    };

    // The panel's color buttons (synonyms left out).
    internal static readonly string[] PanelColors =
    {
        "red", "orange", "yellow", "green",   // v0.25.2: yellow green taken off the panel (old tags still read)
        "cyan", "light blue", "blue", "indigo", "purple", "magenta",
        "pink", "white", "gray", "black", "brown"
    };

    internal static string ColorName(Color c)
    {
        foreach (var kv in Colors)
        {
            if (Mathf.Abs(kv.Value.r - c.r) < 0.01f && Mathf.Abs(kv.Value.g - c.g) < 0.01f && Mathf.Abs(kv.Value.b - c.b) < 0.01f)
            {
                return kv.Key;
            }
        }

        return "#" + ColorUtility.ToHtmlStringRGB(c);
    }

    private const string DefaultShaderSource = "FeyWolf";
    internal const float DefaultStrength = 0.6f;

    // Custom monster name (internal, e.g. CustomMonster21) -> its look.
    private static readonly Dictionary<string, Look> Looks = new();

    private static readonly AccessTools.FieldRef<MonsterPresentation, AssetReference> ParticlesRef =
        AccessTools.FieldRefAccess<MonsterPresentation, AssetReference>("attachedParticlesReference");
    private static readonly AccessTools.FieldRef<MonsterPresentation, AssetReference> BestiaryParticlesRef =
        AccessTools.FieldRefAccess<MonsterPresentation, AssetReference>("bestiaryAttachedParticlesReference");
    private static readonly AccessTools.FieldRef<MonsterPresentation, AssetReference> ShaderRef =
        AccessTools.FieldRefAccess<MonsterPresentation, AssetReference>("customShaderReference");
    private static readonly AccessTools.FieldRef<MonsterPresentation, bool> OverrideColors =
        AccessTools.FieldRefAccess<MonsterPresentation, bool>("overrideCharacterShaderColors");
    private static readonly AccessTools.FieldRef<MonsterPresentation, Color> FirstColor =
        AccessTools.FieldRefAccess<MonsterPresentation, Color>("firstCharacterShaderColor");
    private static readonly AccessTools.FieldRef<MonsterPresentation, Color> SecondColor =
        AccessTools.FieldRefAccess<MonsterPresentation, Color>("secondCharacterShaderColor");

    internal static Look LookFor(MonsterDefinition definition) =>
        definition != null && Looks.TryGetValue(definition.Name, out var look) ? look : null;

    internal static float ScaleFor(MonsterDefinition definition) =>
        definition != null && Looks.TryGetValue(definition.Name, out var look) ? look.Scale : 1f;

    // v0.24.3: the look a monster shows right now - its own live look (Looks panel) if it has one, else
    // its custom monster's tag look. Null = its normal look.
    internal static Look EffectiveLook(RulesetCharacterMonster monster) =>
        monster == null ? null : DmLooksLive.For(monster.Guid) ?? LookFor(monster.MonsterDefinition);

    // The tag text for a look ("scale 0.7, tint indigo 60%, effect frost") - the live looks travel and
    // are saved as this text, and the panel's Save writes it into the new monster's description.
    internal static string ToTag(Look look)
    {
        if (look == null)
        {
            return string.Empty;
        }

        var parts = new List<string>();

        if (!Mathf.Approximately(look.Scale, 1f))
        {
            parts.Add("scale " + look.Scale.ToString("0.##", CultureInfo.InvariantCulture));
        }

        if (look.Tint.HasValue)
        {
            parts.Add($"tint {ColorName(look.Tint.Value)} {Mathf.RoundToInt(look.Strength * 100f)}%");
        }

        if (look.NoEffect)
        {
            parts.Add("effect none");
        }
        else if (look.Effect.Length > 0)
        {
            var shortName = Effects.FirstOrDefault(kv => string.Equals(kv.Value, look.Effect, StringComparison.OrdinalIgnoreCase)).Key;
            parts.Add("effect " + (shortName ?? "from " + look.Effect));
        }

        if (look.Grid.Length > 0)
        {
            parts.Add("grid " + look.Grid);
        }

        if (look.Glow.HasValue)
        {
            parts.Add($"glow {ColorName(look.Glow.Value)}" + (look.ShaderFrom.Length > 0 ? " from " + look.ShaderFrom : string.Empty));
        }

        return string.Join(", ", parts);
    }

    // Plain words for the spawn list's hover text, e.g. "30% smaller, indigo color 60%, frost effect, Small squares".
    internal static string Describe(Look look, MonsterDefinition definition)
    {
        var parts = new List<string>();

        if (look.Scale < 0.995f)
        {
            parts.Add($"{Mathf.RoundToInt((1f - look.Scale) * 100f)}% smaller");
        }
        else if (look.Scale > 1.005f)
        {
            parts.Add($"{Mathf.RoundToInt((look.Scale - 1f) * 100f)}% bigger");
        }

        if (look.Tint.HasValue)
        {
            parts.Add($"{ColorName(look.Tint.Value)} color {Mathf.RoundToInt(look.Strength * 100f)}%");
        }

        if (look.NoEffect)
        {
            parts.Add("its effect removed");
        }
        else if (look.Effect.Length > 0)
        {
            var word = Effects.FirstOrDefault(kv => string.Equals(kv.Value, look.Effect, StringComparison.OrdinalIgnoreCase)).Key;
            parts.Add((word ?? look.Effect) + " effect");
        }

        if (look.Glow.HasValue)
        {
            parts.Add($"{ColorName(look.Glow.Value)} glow");
        }

        if (look.Grid.Length > 0)
        {
            parts.Add($"{look.Grid} squares");
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "normal";
    }

    // Short words for the effects the panel offers (one per source).
    internal static readonly string[] PanelEffects = { "frost", "fire", "air", "earth", "fey", "ghost", "spectral", "light", "plant" };

    internal static MonsterDefinition FindMonsterPublic(string name) => FindEffectSource(name);

    // v0.26.4 (DLC ownership, Pyrae 12-11): a look may only borrow an effect or shader from a creature
    // whose content pack this game has (the game's own check: the host's DLCs in multiplayer, this
    // PC's in single player - the same on every PC, so looks stay in step). "frost" (Ice Elemental)
    // needs Palace of Ice, "plant" (Shambling Mound) Lost Valley.
    internal static MonsterDefinition FindEffectSource(string name)
    {
        var m = FindMonster(name);
        return m != null && m.IsContentAvailable ? m : null;
    }

    internal static bool EffectAvailable(string word) =>
        Effects.TryGetValue(word, out var source) && FindEffectSource(source) != null;

    // Parses "[look: ...]". Unknown words are logged and skipped.
    internal static Look Parse(string body, string who)
    {
        var look = new Look { Raw = body.Trim() };

        foreach (var rawPart in body.Split(',', ';'))
        {
            var part = rawPart.Trim();

            if (part.Length == 0)
            {
                continue;
            }

            var space = part.IndexOf(' ');
            var key = (space < 0 ? part : part.Substring(0, space)).ToLowerInvariant();
            var value = space < 0 ? string.Empty : part.Substring(space + 1).Trim();

            switch (key)
            {
                case "scale":
                case "size":
                    if (float.TryParse(value.TrimEnd('x', 'X'), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s > 0.05f && s < 10f)
                    {
                        look.Scale = s;
                    }
                    else
                    {
                        Main.Log($"Looks: {who}: scale '{value}' not understood (use e.g. scale 0.5).");
                    }

                    break;

                case "effect":
                    if (value.Equals("none", StringComparison.OrdinalIgnoreCase) || value.Equals("off", StringComparison.OrdinalIgnoreCase))
                    {
                        look.NoEffect = true;
                        look.Effect = string.Empty;
                    }
                    else if (value.StartsWith("from ", StringComparison.OrdinalIgnoreCase))
                    {
                        look.Effect = value.Substring(5).Trim();
                    }
                    else if (Effects.TryGetValue(value, out var source))
                    {
                        look.Effect = source;
                    }
                    else
                    {
                        Main.Log($"Looks: {who}: effect '{value}' unknown (known: {string.Join(", ", Effects.Keys)}; or 'effect from <monster>').");
                    }

                    break;

                case "tint":
                case "color":
                case "colour":
                case "glow":
                    var glow = key == "glow";
                    var colorText = value;
                    var percent = Regex.Match(colorText, @"\s*(\d{1,3})\s*%\s*$");

                    if (percent.Success)
                    {
                        look.Strength = Mathf.Clamp(int.Parse(percent.Groups[1].Value, CultureInfo.InvariantCulture) / 100f, 0.05f, 1f);
                        colorText = colorText.Substring(0, percent.Index).Trim();
                    }

                    var from = colorText.IndexOf(" from ", StringComparison.OrdinalIgnoreCase);

                    if (from >= 0)
                    {
                        look.ShaderFrom = colorText.Substring(from + 6).Trim();
                        colorText = colorText.Substring(0, from).Trim();
                    }

                    Color? parsed = null;

                    if (Colors.TryGetValue(colorText, out var named))
                    {
                        parsed = named;
                    }
                    else if (ColorUtility.TryParseHtmlString(colorText.StartsWith("#") ? colorText : "#" + colorText, out var hex))
                    {
                        parsed = hex;
                    }

                    if (parsed.HasValue && glow)
                    {
                        look.Glow = parsed;
                    }
                    else if (parsed.HasValue)
                    {
                        look.Tint = parsed;
                    }
                    if (!parsed.HasValue)
                    {
                        Main.Log($"Looks: {who}: color '{colorText}' unknown (known: {string.Join(", ", Colors.Keys)}; or #RRGGBB).");
                    }

                    break;

                case "grid":
                case "squares":
                    var size = DatabaseRepository.GetDatabase<CharacterSizeDefinition>().GetElement(value.Trim(), allowFail: true);

                    if (size != null)
                    {
                        look.Grid = size.Name;
                    }
                    else
                    {
                        Main.Log($"Looks: {who}: grid size '{value}' unknown (Tiny, Small, Medium, Large, Huge, Gargantuan).");
                    }

                    break;

                case "shader":
                    look.ShaderFrom = value.StartsWith("from ", StringComparison.OrdinalIgnoreCase) ? value.Substring(5).Trim() : value;
                    break;

                default:
                    Main.Log($"Looks: {who}: '{part}' not understood - use scale / effect / tint.");
                    break;
            }
        }

        return look;
    }

    private static MonsterDefinition FindMonster(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var db = DatabaseRepository.GetDatabase<MonsterDefinition>();
        return db.TryGetElement(name, out var m) ? m : db.FirstOrDefault(x => x != null && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    // After the game (or UB) built a custom monster: read the tag, hide it, apply the look.
    internal static void Apply(UserCharacter user, MonsterDefinition definition)
    {
        if (definition == null || definition.GuiPresentation == null)
        {
            return;
        }

        var description = definition.GuiPresentation.Description ?? string.Empty;
        var match = TagRegex.Match(description);

        if (!match.Success)
        {
            Looks.Remove(definition.Name);
            return;
        }

        var who = $"{definition.Name} '{user?.DisplayTitle}'";
        definition.GuiPresentation.Description = TagRegex.Replace(description, string.Empty).Trim();

        var look = Parse(match.Groups[1].Value, who);
        Looks[definition.Name] = look;
        var presentation = definition.MonsterPresentation;
        var notes = new List<string> { $"scale x{look.Scale.ToString("0.###", CultureInfo.InvariantCulture)}" };

        // Grid size (v0.24.3): only safe because this runs when the monster's definition is built, before
        // any copy of it is placed (the game places and centers monsters by this size).
        if (look.Grid.Length > 0)
        {
            var size = DatabaseRepository.GetDatabase<CharacterSizeDefinition>().GetElement(look.Grid, allowFail: true);

            if (size != null)
            {
                notes.Add($"grid {size.Name} (was {definition.SizeDefinition?.Name})");
                definition.SizeDefinition = size;
            }
        }

        if (presentation == null)
        {
            Main.Log($"Looks: {who}: no presentation - only the size can change.");
            return;
        }

        if (look.NoEffect)
        {
            ParticlesRef(presentation) = new AssetReference();
            BestiaryParticlesRef(presentation) = new AssetReference();
            notes.Add("effect: none");
        }
        else if (look.Effect.Length > 0)
        {
            var source = FindEffectSource(look.Effect);
            var reference = source?.MonsterPresentation != null ? ParticlesRef(source.MonsterPresentation) : null;

            if (reference != null && reference.RuntimeKeyIsValid())
            {
                ParticlesRef(presentation) = reference;
                BestiaryParticlesRef(presentation) = reference;
                notes.Add($"effect from {source.Name}");
            }
            else
            {
                notes.Add($"effect from {look.Effect}: NOT FOUND, it has no effect, or it needs a DLC this game doesn't have");
            }
        }

        if (look.Tint.HasValue)
        {
            notes.Add($"tint {ColorName(look.Tint.Value)} {Mathf.RoundToInt(look.Strength * 100f)}% (recolor of its own materials, applied when it appears)");
        }

        if (look.Glow.HasValue)
        {
            var own = ShaderRef(presentation);
            var hasOwn = own != null && own.RuntimeKeyIsValid();
            string shaderNote;

            if (look.ShaderFrom.Length > 0 || !hasOwn)
            {
                var sourceName = look.ShaderFrom.Length > 0 ? look.ShaderFrom : DefaultShaderSource;
                var source = FindEffectSource(sourceName);
                var reference = source?.MonsterPresentation != null ? ShaderRef(source.MonsterPresentation) : null;

                if (reference != null && reference.RuntimeKeyIsValid())
                {
                    ShaderRef(presentation) = reference;
                    shaderNote = $"shader borrowed from {source.Name}";
                }
                else
                {
                    shaderNote = hasOwn ? $"shader from {sourceName} NOT FOUND - own shader kept" : $"no shader: {sourceName} NOT FOUND";
                }
            }
            else
            {
                shaderNote = "its own shader";
            }

            var c = look.Glow.Value;
            OverrideColors(presentation) = true;
            FirstColor(presentation) = c;
            SecondColor(presentation) = new Color(c.r * 0.6f, c.g * 0.6f, c.b * 0.6f, c.a);
            notes.Add($"glow #{ColorUtility.ToHtmlStringRGB(c)} ({shaderNote})");
        }

        Main.Log($"Looks: {who}: {string.Join(", ", notes)}  [tag: {look.Raw}]");
    }
}

// After UserCharacter.CreateMonsterDefinition (the game's or UB's replacement): apply the look tag.
[HarmonyPatch(typeof(UserCharacter), nameof(UserCharacter.CreateMonsterDefinition))]
internal static class DmLooksCreatePatch
{
    private static void Postfix(UserCharacter __instance, MonsterDefinition __result)
    {
        try
        {
            DmLooks.Apply(__instance, __result);
        }
        catch (Exception ex)
        {
            Main.Log("Looks: error applying a look tag: " + ex);
        }
    }
}

// Model size: multiply whatever size the game picked (own scale or a presentation definition's).
[HarmonyPatch(typeof(RulesetCharacterMonster), nameof(RulesetCharacterMonster.GetModelScale))]
internal static class DmLooksScalePatch
{
    private static void Postfix(RulesetCharacterMonster __instance, ref float __result)
    {
        try
        {
            __result *= DmLooks.EffectiveLook(__instance)?.Scale ?? 1f;
        }
        catch (Exception)
        {
            // never break the model
        }
    }
}

// v0.24.1 diagnostic: when the game loads a tagged custom monster into its database (or skips it
// because one with that internal name is already there).
[HarmonyPatch(typeof(UserCampaign), nameof(UserCampaign.LoadUserMonster))]
internal static class DmLooksLoadUserMonsterPatch
{
    private static void Prefix(UserMonster userMonster, out bool __state)
    {
        __state = false;

        try
        {
            __state = DatabaseRepository.GetDatabase<MonsterDefinition>().HasElement(userMonster.InternalName);
        }
        catch
        {
            // diagnostics only
        }
    }

    private static void Postfix(UserCampaign __instance, UserMonster userMonster, bool __state)
    {
        try
        {
            if ((userMonster?.Description ?? string.Empty).IndexOf("[look", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return;
            }

            var db = DatabaseRepository.GetDatabase<MonsterDefinition>();
            var now = db.TryGetElement(userMonster.InternalName, out var def);
            Main.Log($"Looks: campaign '{__instance.Title}' loads {userMonster.InternalName} '{userMonster.Title}': "
                     + (__state ? "already in the database - skipped by the game" : now ? "added to the database" : "NOT in the database after loading")
                     + (now && def.GuiPresentation != null ? $" (title '{def.GuiPresentation.Title}', hidden {def.GuiPresentation.Hidden})" : string.Empty));
        }
        catch (Exception ex)
        {
            Main.Log("Looks: load diagnostic failed: " + ex.Message);
        }
    }
}

// v0.24.3 tint: "fully visible with a color added" (Pyrae 12-06) - each of THIS character's own material
// copies (GraphicsCharacterMonster.materialInstances, made in CreateMaterialInstances - never shared
// materials, which would recolor every monster with that model) gets:
//   * its base color moved toward the tint color by the strength (texture x color), and
//   * a soft glow of the tint color (the emission the game itself uses for its target highlight), so
//     light colors like white still show on a dark model.
// Always worked out from the material's ORIGINAL values (kept per material), so it can be changed live
// and never stacks. The game's target highlight switches the glow off when it ends (EnableHighlight
// false) - patched below to put ours back.
internal static class DmTint
{
    private sealed class Original
    {
        public string BaseName;
        public Color Color;
        public bool HasEmission;
        public Color Emission;
        public bool EmissionOn;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Material, Original> Originals = new();
    private const float GlowShare = 0.35f;
    private const float GlowOnly = 0.6f;

    internal static HashSet<Material> InstancesOf(GraphicsCharacterMonster graphics) =>
        Traverse.Create(graphics).Field("materialInstances").GetValue<HashSet<Material>>();

    // The monsters' models use the game's "Custom/CharacterArmor" shader, which has NO "_Color" (v0.24.3
    // test log: "0 materials recolored, N without a color setting") - its colors are armor dyes behind a
    // mask. So: a base color only where the shader has one of these, and the glow (emission - the same
    // property the game's own target highlight uses on these models) everywhere.
    private static readonly string[] BaseColorNames = { "_Color", "_BaseColor", "_MainColor", "_TintColor", "_Tint", "_AlbedoColor" };
    private static readonly HashSet<string> LoggedShaders = new();

    private static string BaseColorOf(Material m)
    {
        foreach (var name in BaseColorNames)
        {
            if (m.HasProperty(name))
            {
                return name;
            }
        }

        return null;
    }

    // Once per shader: its color settings, in the log (so a test shows what each model can do).
    private static void LogShader(Material m)
    {
        var shader = m.shader;

        if (shader == null || !LoggedShaders.Add(shader.name))
        {
            return;
        }

        try
        {
            var colors = new List<string>();

            for (var i = 0; i < shader.GetPropertyCount(); i++)
            {
                if (shader.GetPropertyType(i) == UnityEngine.Rendering.ShaderPropertyType.Color)
                {
                    colors.Add(shader.GetPropertyName(i));
                }
            }

            Main.Log($"Looks: shader '{shader.name}' color settings: {string.Join(", ", colors)}; keywords on this material: {string.Join(" ", m.shaderKeywords)}");
        }
        catch (Exception ex)
        {
            Main.Log($"Looks: shader '{shader.name}': couldn't list its settings ({ex.Message}).");
        }
    }

    // Returns (materials with a base color tinted, materials with the glow); -1 when the materials
    // aren't made yet.
    internal static (int, int) Apply(GraphicsCharacterMonster graphics, DmLooks.Look look)
    {
        var instances = InstancesOf(graphics);

        if (instances == null || instances.Count == 0)
        {
            return (-1, 0);
        }

        var based = 0;
        var glowing = 0;

        foreach (var material in instances)
        {
            if (material == null)
            {
                continue;
            }

            LogShader(material);
            var baseName = BaseColorOf(material);

            var original = Originals.GetValue(material, m => new Original
            {
                BaseName = baseName,
                Color = baseName != null ? m.GetColor(baseName) : Color.white,
                HasEmission = m.HasProperty("_EmissionColor"),
                Emission = m.HasProperty("_EmissionColor") ? m.GetColor("_EmissionColor") : Color.black,
                EmissionOn = m.IsKeywordEnabled("_EMISSION") || m.IsKeywordEnabled("_EMISSION_ON")
            });

            if (look?.Tint == null)
            {
                if (original.BaseName != null)
                {
                    material.SetColor(original.BaseName, original.Color);
                }

                if (original.HasEmission)
                {
                    material.SetColor("_EmissionColor", original.Emission);
                    SetEmission(material, original.EmissionOn);
                }

                continue;
            }

            var tint = look.Tint.Value;
            var s = Mathf.Clamp01(look.Strength);

            if (original.BaseName != null)
            {
                var o = original.Color;
                var mix = Color.Lerp(Color.white, tint, s);
                material.SetColor(original.BaseName, new Color(o.r * mix.r, o.g * mix.g, o.b * mix.b, o.a));
                based++;
            }

            if (original.HasEmission)
            {
                // Without a base color the glow carries the whole color, so it is stronger.
                var glow = tint * (s * (original.BaseName != null ? GlowShare : GlowOnly));
                material.SetColor("_EmissionColor", new Color(original.Emission.r + glow.r, original.Emission.g + glow.g, original.Emission.b + glow.b, 1f));
                SetEmission(material, true);
                glowing++;
            }
        }

        return (based, glowing);
    }

    private static void SetEmission(Material material, bool on)
    {
        if (on)
        {
            material.EnableKeyword("_EMISSION");
            material.EnableKeyword("_EMISSION_ON");
        }
        else
        {
            material.DisableKeyword("_EMISSION");
            material.DisableKeyword("_EMISSION_ON");
        }

        if (material.HasProperty("_Emission"))
        {
            material.SetInt("_Emission", on ? 1 : 0);
        }
    }
}

// v0.24.3: per-monster effect (Looks panel): swap the attached effect of ONE monster on screen, the same
// way GraphicsCharacterMonster.SetupAfterAnimator makes it (instantiate, layer, ParticleSetup.Setup).
internal static class DmLooksEffect
{
    private static readonly AccessTools.FieldRef<GraphicsCharacterMonster, ParticleSetup> SetupRef =
        AccessTools.FieldRefAccess<GraphicsCharacterMonster, ParticleSetup>("attachedParticleSetup");

    internal static ParticleSetup Current(GraphicsCharacterMonster graphics) => SetupRef(graphics);

    // The game just (re)made the model with its own effect.
    internal static void MarkOwn(GraphicsCharacterMonster graphics) => Shown.Remove(graphics);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GraphicsCharacterMonster, string> Shown = new();

    private static string KeyOf(DmLooks.Look look) =>
        look == null || (!look.NoEffect && look.Effect.Length == 0) ? "own" : look.NoEffect ? "none" : look.Effect;

    // look: Effect "" + !NoEffect = the monster's own effect (from its definition). Does nothing when that
    // effect is already the one shown (so moving the size slider doesn't restart it).
    internal static string Apply(GraphicsCharacterMonster graphics, DmLooks.Look look)
    {
        var key = KeyOf(look);
        var shown = Shown.TryGetValue(graphics, out var k) ? k : "own";

        if (shown == key)
        {
            return "unchanged";
        }

        Shown.Remove(graphics);
        Shown.Add(graphics, key);

        var monster = graphics.RulesetCharacterMonster;
        var own = monster?.MonsterDefinition?.MonsterPresentation;
        MonsterPresentation from;

        if (look == null || (!look.NoEffect && look.Effect.Length == 0))
        {
            from = own;
        }
        else if (look.NoEffect)
        {
            from = null;
        }
        else
        {
            from = DmLooks.FindMonsterPublic(look.Effect)?.MonsterPresentation;
        }

        var old = SetupRef(graphics);

        if (old != null)
        {
            old.OnAttachedParticleDestroyed();
            UnityEngine.Object.Destroy(old.gameObject);
            SetupRef(graphics) = null;
        }

        var prefab = from?.GetAttachedParticles(graphics.CharacterType);

        if (prefab == null)
        {
            return "none";
        }

        var made = UnityEngine.Object.Instantiate(prefab);

        foreach (var t in made.GetComponentsInChildren<Transform>())
        {
            t.gameObject.layer = graphics.LayerIndex;
        }

        made.name = prefab.name + " (" + monster.MonsterDefinition.Name + ")";

        if (made.TryGetComponent<ParticleSetup>(out var setup))
        {
            SetupRef(graphics) = setup;
            setup.Setup(new ParticleSentParameters { Caster = graphics, Target = graphics, Source = "AttachedParticles" });
            return prefab.name;
        }

        UnityEngine.Object.Destroy(made);
        return "none (no ParticleSetup)";
    }
}

// v0.24.3: live looks (Looks panel) - one placed monster's own look, by its ID. Kept in the game's own
// variable store (a campaign variable, saved in every save, like the map notes) so a save and load keeps
// it; changed on every PC when the DM's change arrives (display only, no game rules involved).
internal static class DmLooksLive
{
    internal const string VariableName = "DmMod_Looks";
    private static string _cachedRaw;
    private static Dictionary<ulong, DmLooks.Look> _cache = new();

    private static GameVariable Variable(bool create)
    {
        var service = ServiceRepository.GetService<IGameVariableService>();

        if (service == null)
        {
            return null;
        }

        if (service.TryFindVariable(VariableName, out var variable))
        {
            return variable;
        }

        return create ? service.RegisterVariable(VariableName, GameVariableDefinitions.Scope.Campaign, string.Empty) : null;
    }

    private static Dictionary<ulong, DmLooks.Look> All
    {
        get
        {
            string raw;

            try
            {
                raw = Variable(false)?.StringValue ?? string.Empty;
            }
            catch
            {
                raw = string.Empty;
            }

            if (raw != _cachedRaw)
            {
                _cachedRaw = raw;
                _cache = new Dictionary<ulong, DmLooks.Look>();

                foreach (var line in raw.Split('\n'))
                {
                    var tab = line.IndexOf('\t');

                    if (tab > 0 && ulong.TryParse(line.Substring(0, tab), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                    {
                        _cache[id] = DmLooks.Parse(line.Substring(tab + 1), "live look " + id);
                    }
                }
            }

            return _cache;
        }
    }

    internal static DmLooks.Look For(ulong id)
    {
        try
        {
            return id != 0 && All.TryGetValue(id, out var look) ? look : null;
        }
        catch
        {
            return null;
        }
    }

    internal static string TagFor(ulong id)
    {
        try
        {
            if (id != 0 && All.ContainsKey(id))
            {
                var raw = _cachedRaw ?? string.Empty;

                foreach (var line in raw.Split('\n'))
                {
                    if (line.StartsWith(id.ToString(CultureInfo.InvariantCulture) + "\t", StringComparison.Ordinal))
                    {
                        return line.Substring(line.IndexOf('\t') + 1);
                    }
                }
            }
        }
        catch
        {
            // fall through
        }

        return null;
    }

    // Every PC, on arrival of the DM's change. tag null = back to its normal look.
    internal static void OnSet(string sender, string idText, string tag)
    {
        if (!ulong.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id == 0)
        {
            return;
        }

        var lines = new List<string>();
        var raw = Variable(false)?.StringValue ?? string.Empty;
        var prefix = id.ToString(CultureInfo.InvariantCulture) + "\t";

        foreach (var line in raw.Split('\n'))
        {
            if (line.Length > 0 && !line.StartsWith(prefix, StringComparison.Ordinal))
            {
                lines.Add(line);
            }
        }

        if (!string.IsNullOrEmpty(tag))
        {
            lines.Add(prefix + tag.Replace('\n', ' ').Replace('\t', ' '));
        }

        var variable = Variable(true);

        if (variable == null)
        {
            Main.Log("Looks: the game's variable store isn't available - live look not kept.");
        }
        else
        {
            variable.StringValue = string.Join("\n", lines);
        }

        Refresh(id);
    }

    // Drops a monster's live look without touching its model (it is about to be removed).
    internal static void Forget(ulong id)
    {
        var variable = Variable(false);

        if (variable == null)
        {
            return;
        }

        var prefix = id.ToString(CultureInfo.InvariantCulture) + "\t";
        variable.StringValue = string.Join("\n", (variable.StringValue ?? string.Empty).Split('\n')
            .Where(l => l.Length > 0 && !l.StartsWith(prefix, StringComparison.Ordinal)));
    }

    // Shows the monster's current look on this PC: size, tint, effect.
    internal static void Refresh(ulong id)
    {
        var character = ServiceRepository.GetService<IGameLocationCharacterService>()?.AllValidEntities
            .OfType<GameLocationCharacter>().FirstOrDefault(c => c.Guid == id);

        if (character?.RulesetCharacter is not RulesetCharacterMonster monster)
        {
            return;
        }

        var factory = ServiceRepository.GetService<IWorldLocationEntityFactoryService>();

        if (factory == null || !factory.TryFindWorldCharacter(character, out var world) || world?.GraphicsCharacter is not GraphicsCharacterMonster graphics)
        {
            return;
        }

        var look = DmLooks.EffectiveLook(monster);
        graphics.ResetScale();
        DmTint.Apply(graphics, look);
        DmLooksEffect.Apply(graphics, look);
    }
}

// v0.24.3: tint right after the game made this character's own material copies (in v0.24.2 the tint ran
// in SetupAfterAnimator, before they existed - "NOT DONE" in the test log).
[HarmonyPatch(typeof(GraphicsCharacterMonster), "CreateMaterialInstances")]
internal static class DmLooksMaterialsPatch
{
    private static void Postfix(GraphicsCharacterMonster __instance)
    {
        try
        {
            var look = DmLooks.EffectiveLook(__instance.RulesetCharacterMonster);

            if (look?.Tint == null)
            {
                return;
            }

            var (based, glowing) = DmTint.Apply(__instance, look);
            Main.Log($"Looks: tint {DmLooks.ColorName(look.Tint.Value)} {Mathf.RoundToInt(look.Strength * 100f)}% on {__instance.RulesetCharacterMonster?.MonsterDefinition?.Name} '{__instance.RulesetCharacterMonster?.Name}': {based} materials with a base color tinted, {glowing} with the color glow (of {DmTint.InstancesOf(__instance)?.Count}).");
        }
        catch (Exception ex)
        {
            Main.Log("Looks: tint failed: " + ex.Message);
        }
    }
}

// The game's target highlight turns the material glow off when it ends - put a tint's glow back.
[HarmonyPatch(typeof(GraphicsCharacter), nameof(GraphicsCharacter.EnableHighlight))]
internal static class DmLooksHighlightPatch
{
    private static void Postfix(GraphicsCharacter __instance, bool enabled)
    {
        if (enabled || __instance is not GraphicsCharacterMonster graphics)
        {
            return;
        }

        try
        {
            var look = DmLooks.EffectiveLook(graphics.RulesetCharacterMonster);

            if (look?.Tint != null)
            {
                DmTint.Apply(graphics, look);
            }
        }
        catch
        {
            // never break the highlight
        }
    }
}

// When a monster's model is set up: a live look's own effect (the tag looks' effects are already in
// their presentation), and a log line for every monster with a look, so a test shows what it got.
[HarmonyPatch(typeof(GraphicsCharacterMonster), nameof(GraphicsCharacterMonster.SetupAfterAnimator))]
internal static class DmLooksSetupPatch
{
    private static void Postfix(GraphicsCharacterMonster __instance)
    {
        try
        {
            var monster = __instance.RulesetCharacterMonster;

            if (monster == null)
            {
                return;
            }

            var live = DmLooksLive.For(monster.Guid);
            var look = live ?? DmLooks.LookFor(monster.MonsterDefinition);

            if (look == null)
            {
                return;
            }

            DmLooksEffect.MarkOwn(__instance);

            if (live != null && (live.NoEffect || live.Effect.Length > 0))
            {
                DmLooksEffect.Apply(__instance, live);
            }

            var setup = DmLooksEffect.Current(__instance);
            var effect = setup == null ? "no attached effect" : $"effect '{setup.name}' attached, active {setup.gameObject.activeInHierarchy}";
            Main.Log($"Looks on screen: {monster.MonsterDefinition.Name} '{monster.Name}' ({__instance.CharacterType}){(live != null ? " [live look]" : string.Empty)}: size {__instance.transform.localScale.x:0.###}"
                     + $" (look scale x{look.Scale:0.###}); {effect}; look '{DmLooks.ToTag(look)}'");
        }
        catch (Exception ex)
        {
            Main.Log("Looks: on-screen step failed: " + ex.Message);
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

// The DM Mod finds some of the game's and Finishing Business's methods and fields by name. If one is renamed,
// the mod still builds and only fails while playing. This reads every such name out of the built dll and checks
// that it exists. A lookup this program doesn't understand is a FAIL too, so a new one can't be missed: add it
// to one of the two tables below.
internal static class Program
{
    private static string[] _folders;

    private static void Main(string[] a)
    {
        _folders = new[] { a[4], a[0], a[1], Path.GetDirectoryName(a[2]), Path.GetDirectoryName(a[3]) };
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) => _folders
            .Select(f => Path.Combine(f, new AssemblyName(e.Name).Name + ".dll")).Where(File.Exists).Select(Assembly.LoadFrom).FirstOrDefault();
        Lookups.Run(a[2], a[3]);
    }
}

internal static class Lookups
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    // Lookups on a value (Traverse, or a type only known while running): "DM Mod class: name" -> the class it is looked up on.
    private static readonly Dictionary<string, string> OnValue = new()
    {
        ["DmExits: boxAreas"] = "GameGadgetListenerVolumetricTrigger",
        ["DmExits: cellRadius"] = "GameGadgetListenerVolumetricTrigger",
        ["DmTint: materialInstances"] = "GraphicsCharacterMonster",
        ["DmSpellTool: geometricShapePrefab"] = "CursorLocationGeometricShape",
        ["DmSpellTool: affectedCharacters"] = "GameLocationEnvironmentManager",
        ["DmTraps: affectedCharacters"] = "GameLocationEnvironmentManager",
        ["DmSpellEffects: guid"] = "EnvironmentEffectDefinition",
        ["DmSpellEffects: guiPresentation"] = "EnvironmentEffectDefinition",
        ["DmSpellEffects: effectDescription"] = "EnvironmentEffectDefinition",
        ["DmTravel: guid"] = "EncounterDefinition",
        ["DmTravel: guiPresentation"] = "EncounterDefinition",
        ["DmVote: fightButton"] = "EncounterRequestModal",
        ["DmVote: ambushButton"] = "EncounterRequestModal",
        ["DmVote: avoidButton"] = "EncounterRequestModal",
        ["DmVote: proceedButton"] = "EncounterRequestModal",
        ["DmVote: travelPaceDropdown"] = "TravelPreparationModal",
        ["DmVote: travelPaceSelector"] = "TravelPreparationModal",
        ["DmVote: CurrentSelection"] = "field TravelPreparationModal.travelPaceSelector",
        ["DmVote: value"] = "field TravelPreparationModal.travelPaceDropdown",
        ["DmControl: AssignCharacterControllerId"] = "GameLocationCharacterManager",
        ["DmStartupCheck: Instance"] = "UnityModManagerNet.UnityModManager+UI",
        ["DmStartupCheck: Opened"] = "UnityModManagerNet.UnityModManager+UI",
        ["DmStartupCheck: UI"] = "nested UnityModManagerNet.UnityModManager",
        ["DmClientLockClicksPatch: Process"] = "InputPointerModule",
        ["DmRestApprovalPatch: MustWaitForApprovalWithSubjectName"] = "SolastaUnfinishedBusiness.Models.MultiplayerApprovalContext",
        ["DmKeysCommandsPatch: OnCommandJustActivated"] = "GuiManager GameLocationSelectionManager GameCampaignManager GameSerializationManager ViewLocation",
        ["DmGuard: layoutGroups"] = "UnityEngine.GUILayoutUtility+LayoutCache",
        ["DmGuard: windows"] = "UnityEngine.GUILayoutUtility+LayoutCache",
        ["DmGuard: topLevel"] = "UnityEngine.GUILayoutUtility+LayoutCache",
        ["DmGuard: entries"] = "UnityEngine.GUILayoutGroup",
        ["DmGuard: m_Cursor"] = "UnityEngine.GUILayoutGroup",
        ["DmGuard: Internal_GetCount"] = "UnityEngine.GUIClip",
        ["DmGuard: UnityEngine.GUIClip"] = "type"
    };

    // Lookups of a list of names in a loop. The mod skips a name that isn't there, so nothing would say so.
    private static readonly Dictionary<string, (string[] On, string[] Names)> InLoop = new()
    {
        ["DmClientLockGameMenuPatch"] = (new[] { "GameMenuModal" }, null),
        ["DmVoteBlockPlayerActionsPatch"] = (new[] { "EncounterRequestModal" }, null),
        ["DmVoteTravelButtonsPatch"] = (new[] { "TravelPreparationModal" }, null),
        ["DmRollsHideDisplayPatch"] = (new[] { "GameConsole", "CharacterLabel" }, null),
        ["DmPauseBlockCommandsPatch"] = (new[] { "NetworkingManager" }, null)
    };

    private static int _fails, _found;

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Run(string dmDll, string fbDll)
    {
        var dm = Assembly.LoadFrom(dmDll);
        Assembly.LoadFrom(fbDll);
        foreach (var name in dm.GetReferencedAssemblies()) Assembly.Load(name);

        var used = new HashSet<string>();
        var loops = new HashSet<string>();

        foreach (var type in AccessTools.GetTypesFromAssembly(dm))
        foreach (var method in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)))
        {
            if (method.GetMethodBody() == null) continue;

            var body = PatchProcessor.ReadMethodBody(method).ToList();

            for (var i = 0; i < body.Count; i++)
            {
                if (body[i].Value is MethodInfo call && IsLookup(call)) Check(Outer(type), body, i, call, used, loops);
            }
        }

        foreach (var key in OnValue.Keys.Except(used)) Result(false, $"{key}: in this program's table, but no longer in the mod");
        foreach (var key in InLoop.Keys.Except(loops)) Result(false, $"{key}: in this program's loop table, but no longer in the mod");
        foreach (var key in loops) CheckLoop(dm, key);

        Console.WriteLine($"{_found} lookups checked");
        Console.WriteLine(_fails == 0 && _found > 60 ? "ALL PASSED" : _fails + " FAILED");
    }

    private static bool IsLookup(MethodInfo m)
    {
        if (m.DeclaringType == typeof(AccessTools))
            return m.Name is "FieldRefAccess" or "StaticFieldRefAccess" or "Method" or "Field" or "Property" or "PropertyGetter" or "PropertySetter"
                or "DeclaredMethod" or "DeclaredField" or "DeclaredProperty" or "Constructor" or "Inner";
        if (m.DeclaringType == typeof(Traverse))
            return m.Name is "Field" or "Property" or "Method" && m.GetParameters().FirstOrDefault()?.ParameterType == typeof(string);
        return (typeof(Type).IsAssignableFrom(m.DeclaringType) && m.Name is "GetMethod" or "GetField" or "GetProperty" or "GetNestedType"
                || m.DeclaringType == typeof(Assembly) && m.Name == "GetType") && m.GetParameters().FirstOrDefault()?.ParameterType == typeof(string);
    }

    private static void Check(string where, List<KeyValuePair<OpCode, object>> body, int at, MethodInfo call, HashSet<string> used, HashSet<string> loops)
    {
        // The name is the last text loaded before the call, the class the "typeof" just before that.
        var n = at - 1;
        while (n >= 0 && body[n].Key != OpCodes.Ldstr && !(body[n].Value is MethodInfo m && IsLookup(m))) n--;
        var name = n >= 0 && body[n].Key == OpCodes.Ldstr ? (string)body[n].Value : null;

        // The parameter types, when the mod asks for them: every "typeof" between the name and the call.
        var wanted = call.GetParameters().Any(p => p.ParameterType == typeof(Type[]))
            ? body.Skip(n + 1).Take(at - n - 1).Where(b => b.Key == OpCodes.Ldtoken).Select(b => (Type)b.Value).ToArray()
            : new Type[0];

        if (name == null || InLoop.ContainsKey(where) && call.Name == "Method")
        {
            Result(InLoop.ContainsKey(where), $"{where}: a lookup in a loop{(InLoop.ContainsKey(where) ? "" : " that isn't in this program's table")}");
            loops.Add(where);
            return;
        }

        if (call.Name == "FieldRefAccess")
        {
            var g = call.GetGenericArguments();
            var field = AccessTools.Field(g[0], name);
            Result(field != null && g[1].IsAssignableFrom(field.FieldType), $"{where}: field {g[0].Name}.{name} ({g[1].Name})");
            return;
        }

        if (call.DeclaringType == typeof(AccessTools) && n >= 2 && body[n - 1].Value is MethodInfo { Name: "GetTypeFromHandle" } && body[n - 2].Value is Type direct)
        {
            Result(Has(direct, name, call.Name, wanted), $"{where}: {call.Name} {direct.Name}.{name}");
            return;
        }

        var key = $"{where}: {name}";

        if (!OnValue.TryGetValue(key, out var on))
        {
            Result(false, $"{key}: a lookup that isn't in this program's table ({call.DeclaringType.Name}.{call.Name})");
            return;
        }

        used.Add(key);

        if (on == "type") Result(AccessTools.TypeByName(name) != null, $"{where}: class {name}");
        else if (on.StartsWith("nested ")) Result(AccessTools.TypeByName(on.Substring(7))?.GetNestedType(name) != null, $"{where}: class {name} in {on.Substring(7)}");
        else if (on.StartsWith("field "))
        {
            var owner = on.Substring(6).Split('.');
            var type = AccessTools.Field(AccessTools.TypeByName(owner[0]), owner[1])?.FieldType;
            Result(type != null && Has(type, name, call.Name, wanted), $"{where}: {call.Name} {type?.Name}.{name}");
        }
        else
        {
            foreach (var one in on.Split(' '))
            {
                var type = AccessTools.TypeByName(one);
                Result(type != null && Has(type, name, call.Name, wanted), $"{where}: {call.Name} {one}.{name}");
            }
        }
    }

    // Each name in the list has to be on at least one of the classes.
    private static void CheckLoop(Assembly dm, string where)
    {
        var (on, _) = InLoop[where];
        var type = dm.GetType("SolastaDMMod." + where, true);
        IEnumerable<string> names;

        if (where == "DmPauseBlockCommandsPatch")
        {
            names = (IEnumerable<string>)AccessTools.PropertyGetter(dm.GetType("SolastaDMMod.DmPause"), "AllBlockedCommands").Invoke(null, null);
        }
        else
        {
            names = type.GetNestedTypes(All).SelectMany(t => t.GetMethods(All)).Concat(type.GetMethods(All)).Where(m => m.GetMethodBody() != null)
                .Where(m => m.Name is "MoveNext" or "TargetMethods")
                .SelectMany(m => PatchProcessor.ReadMethodBody(m)).Where(i => i.Key == OpCodes.Ldstr).Select(i => (string)i.Value);
        }

        var list = names.Distinct().ToList();
        Result(list.Count > 0, $"{where}: {list.Count} names in the list");

        foreach (var name in list)
        {
            var there = on.Where(o => AccessTools.Method(AccessTools.TypeByName(o), name) != null).ToList();
            Result(there.Count > 0, $"{where}: method {name} on {(there.Count == 0 ? "none of " + string.Join(", ", on) : string.Join(", ", there))}");
        }
    }

    // The same call the mod makes, so a method whose parameters changed, or that now exists twice, fails too.
    private static bool Has(Type type, string name, string kind, Type[] wanted)
    {
        if (kind.Contains("Property")) return AccessTools.Property(type, name) != null;
        if (kind.Contains("Field")) return AccessTools.Field(type, name) != null;
        try { return AccessTools.Method(type, name, wanted.Length > 0 ? wanted : null) != null; }
        catch (AmbiguousMatchException) { return false; }
    }

    // Closures and iterators are classes of their own inside the class that wrote them. Real nested classes too.
    private static string Outer(Type type)
    {
        while (type.DeclaringType != null) type = type.DeclaringType;
        return type.Name;
    }

    private static void Result(bool ok, string text)
    {
        _found++;
        if (!ok) _fails++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + text);
    }
}

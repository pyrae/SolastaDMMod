using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using HarmonyLib;
using UnityEngine;

// An error in one DM tool must not stop the others, and a hook that fails at startup must leave nothing on.
//   1. every frame: each tool in turn fails, all the others still run;
//   2. drawing: nothing is drawn without a guard; a tool fails with areas and groups open, and what comes after it is still drawn in its own place;
//   3. the error log: full details once, repeats counted, one line for the DM per tool;
//   4. a DM tool's click, or a held monster, never goes back to the game after an error;
//   5. startup: all hooks go on, and with one bad hook none do.
internal static class Program
{
    private static string[] _folders;

    private static void Main(string[] a)
    {
        _folders = new[] { a[4], a[0], a[1], Path.GetDirectoryName(a[2]), Path.GetDirectoryName(a[3]) };
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) => _folders
            .Select(f => Path.Combine(f, new AssemblyName(e.Name).Name + ".dll")).Where(File.Exists).Select(Assembly.LoadFrom).FirstOrDefault();
        Start(a);
    }

    // On its own, so nothing of Unity is needed before the line above knows where to look.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Start(string[] a) => Tests.Run(a[2], a[3]);
}

internal static class Tests
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static readonly Harmony Fake = new("guardtest");
    private static readonly List<string> Log = new(), Shown = new();
    private static Assembly _dm;
    private static int _fails;

    private static void Check(bool ok, string text)
    {
        if (!ok) _fails++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + text);
    }

    private static Type D(string name) => _dm.GetType("SolastaDMMod." + name, true);
    private static HarmonyMethod H(string name) => new(typeof(Tests).GetMethod(name, All));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Run(string dmDll, string fbDll)
    {
        _dm = Assembly.LoadFrom(dmDll);
        Fake.Patch(D("Main").GetMethod("Log", All), H(nameof(TakeLog)));
        Fake.Patch(D("DmOverlay").GetMethod("Show", All, null, new[] { typeof(string) }, null), H(nameof(TakeShown)));
        Fake.Patch(AccessTools.PropertyGetter(D("DmNetwork"), "IsHost"), H(nameof(Host)));
        Fake.Patch(AccessTools.PropertyGetter(D("DmNetwork"), "DmTools"), H(nameof(Host)));

        EveryFrame();
        Drawing();
        EverythingGuarded();
        Errors();
        StaysWithTheDm();
        Startup(fbDll);
        Console.WriteLine(_fails == 0 ? "ALL PASSED" : _fails + " FAILED");
    }

    private static bool TakeLog(string message) { Log.Add(message); return false; }
    private static bool TakeShown(string message) { Shown.Add(message); return false; }
    private static bool _host;
    private static bool Host(ref bool __result) { __result = _host; return false; }

    // ---------------------------------------------------------------------------------------- 1. every frame
    private static readonly HashSet<string> Ran = new();
    private static string _broken;

    private static bool Tool(MethodBase __originalMethod)
    {
        var name = __originalMethod.DeclaringType!.Name + "." + __originalMethod.Name;
        Ran.Add(name);
        if (name == _broken) throw new InvalidOperationException("broken on purpose");
        return false;
    }

    private static bool NoMap(ref object __result) { __result = null; return false; }

    private static void EveryFrame()
    {
        // The tools, read out of DmOverlay.Update itself, so a new one is tested too.
        var update = D("DmOverlay").GetMethod("Update", All);
        var tools = PatchProcessor.ReadMethodBody(update).Where(i => i.Key == System.Reflection.Emit.OpCodes.Ldftn).Select(i => (MethodInfo)i.Value)
            .Distinct().ToList();
        foreach (var tool in tools) Fake.Patch(tool, H(nameof(Tool)));
        Fake.Patch(AccessTools.PropertyGetter(AccessTools.TypeByName("Gui"), "GameLocation"), H(nameof(NoMap)));

        var overlay = FormatterServices.GetUninitializedObject(D("DmOverlay"));
        _broken = null; Ran.Clear();
        update.Invoke(overlay, null);
        var normal = Ran.ToList();
        Check(normal.Count >= 26, $"every frame: {normal.Count} tools run when nothing is wrong");

        foreach (var name in normal)
        {
            _broken = name; Ran.Clear();
            string error = null;
            try { update.Invoke(overlay, null); }
            catch (TargetInvocationException ex) { error = ex.InnerException!.Message; }
            Check(error == null && Ran.SetEquals(normal), $"every frame: {name} fails, {Ran.Count - 1} of {normal.Count - 1} others run");
        }

        _broken = null;
        foreach (var tool in tools) Fake.Unpatch(tool, typeof(Tests).GetMethod(nameof(Tool), All));
    }

    // -------------------------------------------------------------------------------------------- 2. drawing
    // Unity's own layout code runs for real here. Only the engine's part is played by the test: which pass it is,
    // and the count of open groups.
    private static EventType _pass;
    private static int _open;
    private static Event _event;

    private static bool PassGet(ref EventType __result) { __result = _pass; return false; }
    private static bool PassSet(EventType value) { _pass = value; return false; }
    private static bool EventGet(ref Event __result) { __result = _event; return false; }
    private static bool Push() { _open++; return false; }
    private static bool Pop() { _open--; return false; }
    private static bool Count(ref int __result) { __result = _open; return false; }
    private static bool Depth(ref int __result) { __result = 1; return false; }

    private enum Fail { Never, Both, LayoutOnly, RepaintOnly }

    private static Action<string, string, Action> _guard;
    private static readonly Type Util = typeof(GUILayoutUtility);

    private static void Drawing()
    {
        Fake.Patch(AccessTools.PropertyGetter(typeof(Event), "type"), H(nameof(PassGet)));
        Fake.Patch(AccessTools.PropertySetter(typeof(Event), "type"), H(nameof(PassSet)));
        Fake.Patch(AccessTools.PropertyGetter(typeof(Event), "current"), H(nameof(EventGet)));
        var clip = typeof(GUI).Assembly.GetType("UnityEngine.GUIClip", true);
        Fake.Patch(AccessTools.Method(clip, "Internal_Push_Injected"), H(nameof(Push)));
        Fake.Patch(AccessTools.Method(clip, "Internal_Pop"), H(nameof(Pop)));
        Fake.Patch(AccessTools.Method(clip, "Internal_GetCount"), H(nameof(Count)));
        Fake.Patch(AccessTools.PropertyGetter(typeof(GUIUtility), "guiDepth"), H(nameof(Depth)));
        _event = (Event)FormatterServices.GetUninitializedObject(typeof(Event));
        GC.SuppressFinalize(_event);
        _guard = (Action<string, string, Action>)Delegate.CreateDelegate(typeof(Action<string, string, Action>), D("DmGuard").GetMethod("Draw", All)!);

        Check((bool)D("DmGuard").GetField("CanRestore", All)!.GetValue(null), "drawing: everything needed to clean up after an error was found in Unity");

        var normal = Frame(Fail.Never, 0, _guard, out _);
        Check(normal.SequenceEqual(new[] { 110f, 77f, 33f }), "drawing: nothing fails, \"Close\" and the next tool are in their own place");

        // Proof that this test can fail: only catching the error isn't enough.
        var caughtOnly = Frame(Fail.RepaintOnly, 3, (_, _, draw) => { try { draw(); } catch (InvalidOperationException) { } }, out var leftOpen);
        Check(!caughtOnly.SequenceEqual(normal) && leftOpen, "drawing: without the clean-up, the same error does break what comes after");

        foreach (var when in new[] { Fail.Both, Fail.LayoutOnly, Fail.RepaintOnly })
        for (var step = 1; step <= 5; step++)
        {
            var got = Frame(when, step, _guard, out leftOpen);
            Check(got.SequenceEqual(normal) && !leftOpen, $"drawing: a tab fails ({when}, step {step}), the rest is in its own place and nothing stays open");
            Check(Frame(Fail.Never, 0, _guard, out _).SequenceEqual(normal), $"drawing: the tab works again after that ({when}, step {step})");
        }

        // The drawing settings a tool changed are put back, and a hidden mouse event shows again.
        _pass = EventType.MouseDown;
        _guard("Test", "event", () => { _pass = EventType.Ignore; throw new InvalidOperationException("broken on purpose"); });
        Check(_pass == EventType.MouseDown, "drawing: a mouse event hidden by the broken tool is there again for the next one");
        _guard("Test", "used", () => { _pass = EventType.Used; throw new InvalidOperationException("broken on purpose"); });
        Check(_pass == EventType.Used, "drawing: a click the broken tool already used stays used");

        _pass = EventType.Repaint;
        foreach (var exit in new Exception[] { new ExitGUIException(), new TargetInvocationException(new ExitGUIException()) })
        {
            var through = false;
            try { _guard("Test", "exit", () => throw exit); } catch (Exception ex) { through = ex == exit; }
            Check(through, $"drawing: Unity's own \"stop drawing\" goes through ({exit.GetType().Name})");
        }
    }

    // One frame like the DM menu's: an area with a tab in it, then a row with "Close", then another tool. Returns the
    // widths that "Close" (110), the other tool (77) and the inside of that tool's area (33) were given.
    private static float[] Frame(Fail when, int step, Action<string, string, Action> guard, out bool leftOpen)
    {
        var got = new float[3];
        leftOpen = false;
        _open = 0;

        foreach (var pass in new[] { EventType.Layout, EventType.Repaint })
        {
            _pass = pass;
            var fails = when == Fail.Both || when == Fail.LayoutOnly && pass == EventType.Layout || when == Fail.RepaintOnly && pass == EventType.Repaint;
            AccessTools.Method(Util, "Begin").Invoke(null, new object[] { 1 });
            var scrolls = (Stack)AccessTools.PropertyGetter(typeof(GUI), "scrollViewStates").Invoke(null, null);
            scrolls.Clear();

            try
            {
                GUILayout.BeginArea(new Rect(0, 0, 800, 600));
                guard("Test", "tab", () => Tab(fails ? step : 0, scrolls));
                GUILayout.BeginHorizontal();
                var close = GUILayoutUtility.GetRect(110, 34);
                GUILayout.EndHorizontal();
                GUILayout.EndArea();
                guard("Next", null, () =>
                {
                    var next = GUILayoutUtility.GetRect(77, 20);
                    GUILayout.BeginArea(new Rect(0, 0, 55, 55));   // an area of its own: Unity keeps those in a separate list
                    var inArea = GUILayoutUtility.GetRect(33, 20);
                    GUILayout.EndArea();
                    if (_pass == EventType.Repaint) { got[1] = next.width; got[2] = inArea.width; }
                });
                if (pass == EventType.Repaint) got[0] = close.width;
            }
            catch (Exception ex) when (ex is ExitGUIException or ArgumentException or InvalidCastException or InvalidOperationException)
            {
                leftOpen = true;   // everything after this point is lost
            }

            leftOpen |= _open != 0 || scrolls.Count != 0;
            if (pass == EventType.Layout) AccessTools.Method(Util, "Layout").Invoke(null, null);
        }

        return got;
    }

    // Reads the mod's own drawing code: every tool and tab it draws has to be handed to DmGuard.Draw, not called.
    private static void EverythingGuarded()
    {
        var overlay = D("DmOverlay");
        var menu = D("DmSpawnMenu");
        var places = new[] { overlay.GetMethod("OnGUI", All), overlay.GetMethod("DrawDmUi", All), menu.GetMethod("OnGUI", All) };
        var allowed = new[] { "DmGuard.Draw", "DmOverlay.DrawDmUi", "DmMonitor.DrawUi", "DmSpawnMenu.DrawResizeGrip" };
        var guarded = new HashSet<string>();

        foreach (var place in places)
        {
            var body = PatchProcessor.ReadMethodBody(place).ToList();
            var bare = body.Where(i => i.Key == System.Reflection.Emit.OpCodes.Call || i.Key == System.Reflection.Emit.OpCodes.Callvirt).Select(i => i.Value).OfType<MethodInfo>()
                .Where(m => m.DeclaringType!.Assembly == _dm && (m.Name.StartsWith("Draw") || m.Name == "OnGUI")).Select(m => m.DeclaringType!.Name + "." + m.Name)
                .Except(allowed).ToList();
            Check(bare.Count == 0, $"drawing: nothing in {place!.DeclaringType!.Name}.{place.Name} is drawn without a guard {string.Join(", ", bare)}");

            foreach (var handed in body.Where(i => i.Key == System.Reflection.Emit.OpCodes.Ldftn).Select(i => (MethodInfo)i.Value))
            {
                guarded.Add(handed.DeclaringType!.Name + "." + handed.Name);
                foreach (var inner in PatchProcessor.ReadMethodBody(handed).Select(i => i.Value).OfType<MethodInfo>()) guarded.Add(inner.DeclaringType!.Name + "." + inner.Name);
            }
        }

        var panels = AccessTools.GetTypesFromAssembly(_dm).Where(t => t.GetMethod("DrawPanel", All) != null).Select(t => t.Name + ".DrawPanel").ToList();
        var missed = panels.Except(guarded).ToList();
        Check(panels.Count >= 14 && missed.Count == 0, $"drawing: all {panels.Count} menu panels are handed to a guard {string.Join(", ", missed)}");
    }

    private static void Tab(int failAt, Stack scrolls)
    {
        void Step(int n) { if (n == failAt) throw new InvalidOperationException("broken on purpose"); }
        Step(1);
        GUILayoutUtility.GetRect(300, 30);
        GUILayout.BeginHorizontal();
        GUILayoutUtility.GetRect(50, 20);
        Step(2);
        GUILayoutUtility.GetRect(60, 20);
        GUILayout.EndHorizontal();
        GUILayout.BeginVertical();
        scrolls.Push(new object());        // a list
        GUI.BeginGroup(new Rect(0, 0, 200, 200));
        GUILayoutUtility.GetRect(200, 40);
        Step(3);
        GUI.EndGroup();
        scrolls.Pop();
        GUILayout.EndVertical();
        GUILayout.BeginArea(new Rect(10, 10, 100, 100));   // a filter list that opens over the tab
        GUILayoutUtility.GetRect(90, 20);
        Step(4);
        GUILayout.EndArea();
        GUILayoutUtility.GetRect(310, 30);
        Step(5);
    }

    // ------------------------------------------------------------------------------------------ 3. the error log
    private static void Errors()
    {
        var report = D("DmErrors").GetMethod("Report", All)!;
        void Report(string tool, string what, Exception ex) => report.Invoke(null, new object[] { tool, what, ex });
        Exception Thrown() { try { throw new InvalidOperationException("the cause"); } catch (Exception ex) { return ex; } }

        Log.Clear(); Shown.Clear();
        for (var i = 0; i < 500; i++) Report("Tool A", "a part", Thrown());
        Check(Log.Count == 1 && Log[0].Contains("Tool A: a part") && Log[0].Contains("the cause") && Log[0].Contains(nameof(Thrown)),
            $"log: the same error 500 times is written {Log.Count} time(s), with what and where");
        Report("Tool A", "another part", Thrown());
        Check(Log.Count == 2, "log: a different error is written");
        Report("Tool B", null, Thrown());
        var tell = D("DmErrors").GetMethod("TellDm", All)!;
        _host = false; tell.Invoke(null, null);
        Check(Shown.Count == 0, "screen: nothing at the main menu or on a player's PC");
        _host = true; tell.Invoke(null, null);
        Check(Shown.Count == 1 && Shown[0].Contains("Tool A, Tool B:"), "screen: the DM is told once a game is open, both tools in one line");
        Report("Tool A", "a part", Thrown()); Report("Tool A", "a third part", Thrown()); tell.Invoke(null, null); tell.Invoke(null, null);
        Check(Shown.Count == 1, "screen: once per tool");
        Report("Tool C", null, new Exception("never thrown"));
        Check(Log.Count == 5, "log: an error without a place in the code doesn't trip it up");

        Log.Clear();
        D("DmErrors").GetMethod("WriteRepeats", All)!.Invoke(null, null);
        Check(Log.Any(l => l.Contains("500 more") && l.Contains("Tool A: a part")), "log: the count is written when Solasta closes");
    }

    // ------------------------------------------------------------------------------- 4. clicks and held monsters
    private static FieldInfo _picking;

    // Like the real one: leaves its mode first, then the sending fails.
    private static bool PickFails() { _picking.SetValue(null, false); throw new InvalidOperationException("broken on purpose"); }
    private static bool Fails() => throw new InvalidOperationException("broken on purpose");
    private static bool No(ref bool __result) { __result = false; return false; }
    private static bool _isHeld;
    private static bool Held(ref bool __result) { __result = _isHeld; return false; }

    private static void StaysWithTheDm()
    {
        _picking = D("DmTurns").GetField("_picking", All)!;
        Fake.Patch(AccessTools.Method(D("DmToolbar"), "IsMouseOver"), H(nameof(No)));
        Fake.Patch(AccessTools.Method(D("DmTurns"), "HandleMapClick"), H(nameof(PickFails)));
        Fake.Patch(AccessTools.Method(D("DmTurns"), "HandleRightClick"), H(nameof(PickFails)));
        var cursor = FormatterServices.GetUninitializedObject(AccessTools.TypeByName("CursorManager"));

        foreach (var hook in new[] { "DmInputMainClickPatch", "DmInputMainReleasePatch", "DmInputRightClickPatch" })
        foreach (var picking in new[] { true, false })
        {
            _picking.SetValue(null, picking);
            Log.Clear();
            var game = (bool)D(hook).GetMethod("Prefix", All)!.Invoke(null, new[] { cursor });
            var failed = (bool)_picking.GetValue(null) == false;
            Check(failed && game == !picking, $"clicks: {hook}, a tool {(picking ? "is" : "isn't")} waiting for a click and fails: the game {(game ? "gets" : "doesn't get")} it");
        }

        // GameLocationCharacter is what the hook reads after it knows whether the monster is held.
        var ai = FormatterServices.GetUninitializedObject(AccessTools.TypeByName("AiLocationCharacter"));
        Fake.Patch(AccessTools.Method(D("DmControl"), "IsHeld"), H(nameof(Held)));
        var activity = AccessTools.TypeByName("ActivityBase");
        var kind = activity.Assembly.GetTypes().First(t => !t.IsAbstract && activity.IsAssignableFrom(t));
        Fake.Patch(AccessTools.Method(kind, "Abort").DeclaringType!.GetMethod("Abort", All), H(nameof(Fails)));
        AccessTools.Field(ai.GetType(), "currentExplorationActivity").SetValue(ai, FormatterServices.GetUninitializedObject(kind));

        foreach (var held in new[] { true, false })
        {
            _isHeld = held;
            var walks = (bool)D("DmControlExplorationAiPatch").GetMethod("Prefix", All)!.Invoke(null, new[] { ai });
            Check(walks == !held, $"held monster: {(held ? "held, and stopping it fails: it stays put" : "not held: it walks as usual")}");
        }
    }

    // ---------------------------------------------------------------------------------------------- 5. startup
    [HarmonyPatch(typeof(Target), "NoSuchMethod")]
    private static class MissingMethod { private static void Prefix() { } }

    [HarmonyPatch(typeof(Target), nameof(Target.There))]
    private static class MissingField
    {
        private static readonly AccessTools.FieldRef<Target, int> Gone = AccessTools.FieldRefAccess<Target, int>("noSuchField");
        private static void Prefix(Target __instance) => Gone(__instance) = 1;
    }

    private class Target { internal void There() { } }

    private static void Startup(string fbDll)
    {
        Fake.UnpatchAll("guardtest");   // the hooks go onto the real code
        Fake.Patch(D("Main").GetMethod("Log", All), H(nameof(TakeLog)));
        Assembly.LoadFrom(fbDll);
        var install = D("Main").GetMethod("InstallHooks", All)!;
        var mine = AccessTools.GetTypesFromAssembly(_dm);
        const string id = "SolastaDMMod";
        int On() => Harmony.GetAllPatchedMethods().Count(m => Harmony.GetPatchInfo(m)?.Owners.Contains(id) == true);
        bool Install(params Type[] extra) { Log.Clear(); return (bool)install.Invoke(null, new object[] { id, mine.Concat(extra) }); }
        string Failed() => string.Join("; ", Log.Where(l => l.StartsWith("Hook ")).Select(l => l.Split('\n')[0]));

        var classes = mine.Count(t => t.IsDefined(typeof(HarmonyPatch), false));
        var ok = Install();
        var on = On();
        Check(ok && on > classes, $"startup: all {classes} hook classes go on, into {on} methods {Failed()}");
        new Harmony(id).UnpatchAll(id);

        foreach (var bad in new[] { typeof(MissingMethod), typeof(MissingField) })
        {
            ok = Install(bad);
            Check(!ok && On() == 0, $"startup: {bad.Name}: refused, {On()} hooks left on");
            Check(Failed().Contains("Hook " + bad.Name) && Log.Count(l => l.StartsWith("Hook ")) == 1, $"startup: {bad.Name}: the log names it");
        }
    }
}

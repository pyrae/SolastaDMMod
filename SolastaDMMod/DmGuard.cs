using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// v0.30.1: every error the DM Mod catches and doesn't expect goes through here.
//   * The first time: full details (what failed, and where in the code) in the mod's log.
//   * The same error again: only counted. The counts are written when Solasta closes.
//   * The DM sees one line on screen, once per tool for the whole session. An error at the main menu waits
//     until a game is open.
// Never throws: it is called from inside the game's own code.
internal static class DmErrors
{
    private const int MaxPerTool = 20;   // different errors written per tool; more are only counted

    private static readonly Dictionary<string, int> Repeats = new();   // error -> times seen after the first
    private static readonly Dictionary<string, int> PerTool = new();
    private static readonly HashSet<string> Told = new();      // tools the DM was told about, or will be
    private static readonly List<string> Waiting = new();      // tools the DM still has to be told about
    private static readonly object Lock = new();   // the game may read save headers off its main thread

    // tool: the name the DM knows it by ("Fog", "Items tab"). what: the part that failed, or null.
    internal static void Report(string tool, string what, Exception ex)
    {
        try
        {
            var name = string.IsNullOrEmpty(what) ? tool : tool + ": " + what;

            lock (Lock)
            {
                var key = $"{name} | {ex.GetType().Name} {FirstLine(ex.StackTrace)}";

                if (Repeats.TryGetValue(key, out var times))
                {
                    Repeats[key] = times + 1;
                    return;
                }

                PerTool.TryGetValue(tool, out var different);

                if (different >= MaxPerTool)
                {
                    var rest = tool + " | other errors";
                    Repeats.TryGetValue(rest, out var more);
                    Repeats[rest] = more + 1;
                    return;
                }

                PerTool[tool] = different + 1;
                Repeats[key] = 0;

                if (Told.Add(tool))
                {
                    Waiting.Add(tool);
                }
            }

            Main.Log($"ERROR in {name}: {ex}");
        }
        catch (Exception failed)
        {
            Main.Log("Error report failed: " + failed);
        }
    }

    // Every frame (DmOverlay.Update).
    internal static void TellDm()
    {
        if (Waiting.Count == 0 || !DmNetwork.DmTools || !DmNetwork.IsHost)
        {
            return;
        }

        lock (Lock)
        {
            DmOverlay.Show($"{string.Join(", ", Waiting)}: something went wrong. The other DM tools keep working. Details are in the mod log.");
            Waiting.Clear();
        }
    }

    private static string FirstLine(string text)
    {
        var end = text?.IndexOf('\n') ?? -1;
        return end < 0 ? text ?? string.Empty : text.Substring(0, end).Trim();
    }

    // Solasta is closing (Application.quitting).
    internal static void WriteRepeats()
    {
        lock (Lock)
        {
            foreach (var pair in Repeats)
            {
                if (pair.Value > 0)
                {
                    Main.Log($"The same error, {pair.Value} more time(s): {pair.Key}");
                }
            }
        }
    }
}

// v0.30.1: runs one DM tool so that an error in it can't stop the tools after it.
internal static class DmGuard
{
    internal static void Run(string tool, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            DmErrors.Report(tool, null, ex);
        }
    }

    // --- Drawing -------------------------------------------------------------------------------------
    //
    // Unity expects every area, group and list that is opened to be closed again, and it draws in
    // several passes: a Layout pass that notes the size of every control, then passes that hand those
    // sizes out in the same order. An error halfway leaves things open and the order out of step, so the
    // tools after it would draw in the wrong place. After an error, Draw puts all of that back to how it
    // was before the tool, and moves on to the first control after the tool.
    // Without an error nothing is changed, so a working tool looks exactly as before.

    private sealed class Tool
    {
        internal bool LayoutFailed;   // its last Layout pass stopped halfway
        internal int LayoutEnd;       // where the next tool's controls start, from the Layout pass
        internal int AreasEnd;        // the same for areas, which Unity keeps in a list of their own
    }

    private static readonly Dictionary<(string, string), Tool> Tools = new();

    // part: when one tool is drawn in more than one place ("tab"), or null.
    internal static void Draw(string tool, string part, Action draw)
    {
        if (!Tools.TryGetValue((tool, part), out var state))
        {
            Tools[(tool, part)] = state = new Tool();
        }

        var type = Event.current.type;
        var before = GuiState.Take();
        var failed = false;

        if (type == EventType.Layout)
        {
            state.LayoutFailed = false;
        }

        try
        {
            draw();
        }
        catch (Exception ex) when (!IsExitGui(ex))
        {
            failed = true;

            // After a failed Layout pass the later passes fail too, because controls are missing. The
            // cause is already in the log.
            if (!state.LayoutFailed)
            {
                DmErrors.Report(tool, part, ex);
            }
        }
        catch (Exception) when (state.LayoutFailed)
        {
            failed = true;   // "exit" only because of our own failed Layout pass, see above
        }

        if (failed)
        {
            before.Restore();
        }

        if (type == EventType.Layout)
        {
            state.LayoutFailed = failed;
            state.LayoutEnd = before.ControlCount;
            state.AreasEnd = before.AreaCount;
        }
        else if ((failed || state.LayoutFailed) && type != EventType.Used)
        {
            before.MoveTo(state.LayoutEnd, state.AreasEnd);
        }
    }

    // Unity's own "stop drawing now". It isn't an error and has to reach Unity (which looks inside a
    // TargetInvocationException for it too).
    internal static bool IsExitGui(Exception ex)
    {
        while (ex is TargetInvocationException && ex.InnerException != null)
        {
            ex = ex.InnerException;
        }

        return ex is ExitGUIException;
    }

    // Unity keeps these to itself. If one is ever missing, errors are still caught, but what a broken
    // tool left open can't be closed.
    private static readonly FieldInfo Current = AccessTools.Field(typeof(GUILayoutUtility), "current");
    private static readonly FieldInfo Groups = Current == null ? null : AccessTools.Field(Current.FieldType, "layoutGroups");
    private static readonly FieldInfo Top = Current == null ? null : AccessTools.Field(Current.FieldType, "topLevel");
    private static readonly FieldInfo Areas = Current == null ? null : AccessTools.Field(Current.FieldType, "windows");
    private static readonly FieldInfo Controls = Top == null ? null : AccessTools.Field(Top.FieldType, "entries");
    private static readonly FieldInfo Cursor = Top == null ? null : AccessTools.Field(Top.FieldType, "m_Cursor");
    private static readonly MethodInfo ScrollLists = AccessTools.PropertyGetter(typeof(GUI), "scrollViewStates");
    private static readonly MethodInfo OpenGroups = AccessTools.Method(typeof(GUI).Assembly.GetType("UnityEngine.GUIClip"), "Internal_GetCount");

    internal static readonly bool CanRestore = Groups != null && Areas != null && Controls != null && Cursor != null && ScrollLists != null && OpenGroups != null;

    // Main.Load
    internal static void ReportMissing()
    {
        if (!CanRestore)
        {
            Main.Log("Drawing: Unity's group lists not found - after an error in one DM tool, the others may be drawn in the wrong place");
        }
    }

    // -1: can't be counted.
    internal static int CountOpenGroups()
    {
        try
        {
            return OpenGroups == null ? -1 : (int)OpenGroups.Invoke(null, null);
        }
        catch (Exception ex)
        {
            DmErrors.Report("DM menu", "counting Unity's open groups", ex);
            return -1;
        }
    }

    internal static void CloseGroups(int before)
    {
        if (before < 0)
        {
            return;
        }

        for (var left = CountOpenGroups() - before; left > 0; left--)
        {
            GUI.EndGroup();
        }
    }

    private struct GuiState
    {
        private EventType _type;
        private object _cache, _top, _areas;
        private int _groups, _layoutGroups, _scrollLists;
        private bool _enabled;
        private Color _color, _background, _content;
        private Matrix4x4 _matrix;

        internal static GuiState Take()
        {
            var state = new GuiState
            {
                _type = Event.current.type,
                _enabled = GUI.enabled,
                _color = GUI.color,
                _background = GUI.backgroundColor,
                _content = GUI.contentColor,
                _matrix = GUI.matrix,
                _groups = -1
            };

            if (CanRestore)
            {
                state._cache = Current.GetValue(null);
                state._top = Top.GetValue(state._cache);
                state._areas = Areas.GetValue(state._cache);
                state._layoutGroups = ((Stack)Groups.GetValue(state._cache)).Count;
                state._scrollLists = ((Stack)ScrollLists.Invoke(null, null)).Count;
                state._groups = CountOpenGroups();
            }

            return state;
        }

        internal readonly int ControlCount => _top == null ? 0 : ((ICollection)Controls.GetValue(_top)).Count;

        internal readonly int AreaCount => _areas == null ? 0 : ((ICollection)Controls.GetValue(_areas)).Count;

        internal readonly void MoveTo(int control, int area)
        {
            if (_top != null)
            {
                Cursor.SetValue(_top, control);
                Cursor.SetValue(_areas, area);
            }
        }

        internal readonly void Restore()
        {
            if (_top != null)
            {
                Shorten((Stack)ScrollLists.Invoke(null, null), _scrollLists);
                Shorten((Stack)Groups.GetValue(_cache), _layoutGroups);
                Top.SetValue(_cache, _top);
                CloseGroups(_groups);
            }

            GUI.enabled = _enabled;
            GUI.color = _color;
            GUI.backgroundColor = _background;
            GUI.contentColor = _content;

            if (GUI.matrix != _matrix)
            {
                GUI.matrix = _matrix;
            }

            // Some tools hide a mouse event from the lists under them for a moment ("Ignore").
            if (Event.current.type == EventType.Ignore)
            {
                Event.current.type = _type;
            }
        }

        private static void Shorten(Stack stack, int count)
        {
            while (stack.Count > count)
            {
                stack.Pop();
            }
        }
    }
}

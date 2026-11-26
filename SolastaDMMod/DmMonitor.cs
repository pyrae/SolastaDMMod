using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace SolastaDMMod;

// Second monitor (v0.19.0, Pyrae 2026-11-08). DM's PC only. Settings: tick "Use a second monitor",
// pick the monitor, then "Turn on" once per game session (Unity: a monitor stays on until the game
// quits and is covered completely). From then on the DM toolbar, the DM menu and a copy of the
// combat log are drawn on that monitor instead of the main screen; the game's own combat log is
// hidden on this PC. Map things (markers, area outlines, fog tags, top-of-screen messages, PAUSED,
// the zoom banner) stay on the main screen.
//
// How (proven by the v0.19.0 test build): our IMGUI drawing goes into a texture the size of that
// monitor, shown there by a canvas + camera set to that monitor. Unity only sends IMGUI events for
// the main window, so mouse input on the second monitor is read every frame
// (Display.RelativeMouseAt + Input) and replayed to our UI as IMGUI events; keyboard events arrive
// normally and are passed through. Main-screen mouse events never reach the DM UI while it is on
// the second monitor.
internal static class DmMonitor
{
    private const string PrefUse = "SolastaDMMod.Monitor.Use";
    private const string PrefIndex = "SolastaDMMod.Monitor.Index";

    private static int _display = -1;            // Unity display index once turned on (>= 1)
    private static RenderTexture _texture;
    private static GameObject _root;

    private static bool _prefsLoaded, _use;
    private static int _chosen = 1;

    private static Vector2 _mouse = Far;         // mouse on the second monitor, IMGUI coordinates
    private static bool _mouseOn;
    private static readonly Queue<Event> Queue = new();
    private static bool _lastWasReplay;

    private static Transform _hiddenLog;
    private static GUIStyle _toggle;
    private static int _turnOnPending = -1;      // "Turn on" was clicked: do it in the next Update
    private static bool _blank;                  // the monitor's picture was cleared (DM UI not on it)

    private static readonly Vector2 Far = new(-100000f, -100000f);

    // --- State other classes use ----------------------------------------------------------------

    // The DM UI (toolbar, menu, log copy) is drawn on the second monitor right now.
    // Once turned on it stays in use until the game quits (Unity can't turn a monitor back off).
    internal static bool UiOnMonitor => _display > 0 && _texture != null && DmNetwork.IsHost;

    // The mouse is on the second monitor (DM UI there): the game's wheel zoom etc. ignore it.
    internal static bool MouseOnMonitor => UiOnMonitor && _mouseOn;

    // Size of the surface the DM UI is drawn on (main screen or second monitor).
    internal static float UiWidth => UiOnMonitor ? _texture.width : Screen.width;
    internal static float UiHeight => UiOnMonitor ? _texture.height : Screen.height;

    // Mouse in DM-UI coordinates (top-left origin). Far away when the DM UI is on the second
    // monitor and the mouse is not.
    internal static Vector2 UiMouse => UiOnMonitor
        ? _mouse
        : new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);

    // The mouse is over the game's own (main) window - not over another monitor or another program's
    // window beside it. Used for the wheel: see DmInputScrollPatch.
    internal static bool MouseInGameWindow
    {
        get
        {
            var p = Input.mousePosition;
            return p.x >= 0f && p.y >= 0f && p.x <= Screen.width && p.y <= Screen.height;
        }
    }

    // Window positions are remembered separately for the main screen and the second monitor.
    internal static string PrefSuffix => UiOnMonitor ? "Mon." : string.Empty;

    // --- Settings tab ---------------------------------------------------------------------------

    internal static void DrawSettings(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        LoadPrefs();
        _toggle ??= new GUIStyle(GUI.skin.toggle) { fontSize = 18 };

        GUILayout.Space(16);
        GUILayout.Label("SECOND MONITOR - your PC only", labelStyle);

        // On: no tick box any more (Pyrae, 2026-11-09) - Unity can't give the monitor back.
        if (_display > 0)
        {
            GUILayout.Label($"  Monitor {_display + 1} is on until you quit the game. The DM toolbar, menu and combat log are there.", labelStyle);
            return;
        }

        var displays = Display.displays;
        GUILayout.BeginHorizontal();
        var use = GUILayout.Toggle(_use, "  Use a second monitor for the DM toolbar, DM menu and combat log", _toggle, GUILayout.Height(30));

        if (use != _use)
        {
            _use = use;
            PlayerPrefs.SetInt(PrefUse, _use ? 1 : 0);
            PlayerPrefs.Save();
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        if (!_use)
        {
            return;
        }

        if (displays.Length < 2)
        {
            GUILayout.Label("  Unity sees only one monitor.", labelStyle);
            return;
        }

        GUILayout.BeginHorizontal();
        GUILayout.Label("  Monitor:", labelStyle, GUILayout.Width(110));

        for (var i = 1; i < displays.Length; i++)
        {
            var d = displays[i];
            var on = GUILayout.Toggle(_chosen == i, $"  {i + 1}: {d.systemWidth} x {d.systemHeight}", _toggle, GUILayout.Width(260), GUILayout.Height(30));

            if (on && _chosen != i)
            {
                _chosen = i;
                PlayerPrefs.SetInt(PrefIndex, i);
                PlayerPrefs.Save();
            }
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();

        // Done in Update, not here: switching a monitor on in the middle of drawing the menu upset
        // Unity's drawing for that frame ("pushing more GUIClips than you are popping", 2026-11-09).
        if (GUILayout.Button($"Turn on monitor {_chosen + 1}", buttonStyle, GUILayout.Width(300), GUILayout.Height(34)))
        {
            _turnOnPending = Mathf.Clamp(_chosen, 1, displays.Length - 1);
        }

        GUILayout.Label("  It stays on (and covered) until you quit the game. Click it each game session.", labelStyle);
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
    }

    private static void LoadPrefs()
    {
        if (_prefsLoaded)
        {
            return;
        }

        _prefsLoaded = true;
        _use = PlayerPrefs.GetInt(PrefUse, 0) == 1;
        _chosen = Mathf.Max(1, PlayerPrefs.GetInt(PrefIndex, 1));
    }

    // --- Turning the monitor on -----------------------------------------------------------------

    private static void TurnOn(int index)
    {
        try
        {
            var display = Display.displays[index];
            display.Activate();
            _display = index;

            _texture = new RenderTexture(display.systemWidth, display.systemHeight, 0, RenderTextureFormat.ARGB32) { name = "DMMonitor" };
            _texture.Create();

            _root = new GameObject("SolastaDMMod.Monitor");
            Object.DontDestroyOnLoad(_root);

            // A camera for that monitor (draws nothing itself, just clears it).
            var cameraObject = new GameObject("Camera");
            cameraObject.transform.SetParent(_root.transform, false);
            var camera = cameraObject.AddComponent<Camera>();
            camera.targetDisplay = index;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Background;
            camera.cullingMask = 0;
            camera.depth = 100;

            // A canvas on that monitor showing our texture, full screen.
            var canvasObject = new GameObject("Canvas");
            canvasObject.transform.SetParent(_root.transform, false);
            var canvas = canvasObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.targetDisplay = index;
            canvas.sortingOrder = 1000;

            var imageObject = new GameObject("Image");
            imageObject.transform.SetParent(canvasObject.transform, false);
            var image = imageObject.AddComponent<RawImage>();
            image.texture = _texture;
            image.raycastTarget = false;
            var rect = image.rectTransform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            Main.Log($"Second monitor: turned on monitor {index + 1} ({display.systemWidth} x {display.systemHeight})");
        }
        catch (Exception ex)
        {
            Main.Log("Second monitor failed: " + ex);
            DmOverlay.Show("Turning on that monitor failed - see the log.");
        }
    }

    private static readonly Color Background = new(0.05f, 0.05f, 0.07f, 1f);

    // --- Every frame (DmOverlay.Update, before the toolbar and menu) ------------------------------

    internal static void Update()
    {
        if (_turnOnPending > 0)
        {
            var index = _turnOnPending;
            _turnOnPending = -1;

            if (_display <= 0)
            {
                TurnOn(index);
            }
        }

        HideGameLog(UiOnMonitor);

        // The monitor is on but the DM UI isn't there right now (main menu, not the DM): a blank
        // screen, not the last menu picture frozen on it.
        if (_display > 0 && _texture != null)
        {
            if (UiOnMonitor)
            {
                _blank = false;
            }
            else if (!_blank)
            {
                _blank = true;
                var previousTarget = RenderTexture.active;
                RenderTexture.active = _texture;
                GL.Clear(true, true, Background);
                RenderTexture.active = previousTarget;
            }
        }

        // A click on the map (not on the DM toolbar / menu / log) ends typing in a DM menu text box,
        // so the game's keys work again.
        if ((Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1)) && !(UiOnMonitor && _mouseOn)
            && !DmToolbar.IsMouseOver() && !DmSpawnMenu.IsMouseOverMenu() && !DmLog.IsMouseOver())
        {
            GUIUtility.keyboardControl = 0;
        }

        if (!UiOnMonitor)
        {
            _mouseOn = false;
            _mouse = Far;
            Queue.Clear();
            return;
        }

        var relative = Display.RelativeMouseAt(Input.mousePosition);
        var display = Display.displays[_display];
        _mouseOn = (int)relative.z == _display;


        var previous = _mouse;
        var point = new Vector2(relative.x * _texture.width / Mathf.Max(1, display.systemWidth),
            _texture.height - relative.y * _texture.height / Mathf.Max(1, display.systemHeight));

        // Off the monitor: keep the last point while a button is held (drags, scrollbars), else far.
        _mouse = _mouseOn ? point : Input.GetMouseButton(0) ? previous : Far;

        var modifiers = EventModifiers.None;

        if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
        {
            modifiers |= EventModifiers.Shift;
        }

        if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl))
        {
            modifiers |= EventModifiers.Control;
        }

        for (var button = 0; button < 2; button++)
        {
            if (_mouseOn && Input.GetMouseButtonDown(button))
            {
                Queue.Enqueue(new Event { type = EventType.MouseDown, button = button, clickCount = 1, mousePosition = _mouse, modifiers = modifiers });
            }

            if (Input.GetMouseButtonUp(button))
            {
                Queue.Enqueue(new Event { type = EventType.MouseUp, button = button, clickCount = 1, mousePosition = _mouse, modifiers = modifiers });
            }
        }

        // Dragging (scrollbars, sliders): one drag event per frame, the latest position.
        if (Input.GetMouseButton(0) && (_mouse - previous).sqrMagnitude > 0.01f && GUIUtility.hotControl != 0)
        {
            var drag = new Event { type = EventType.MouseDrag, button = 0, mousePosition = _mouse, delta = _mouse - previous, modifiers = modifiers };
            var list = new List<Event>(Queue);
            list.RemoveAll(e => e.type == EventType.MouseDrag);
            list.Add(drag);
            Queue.Clear();

            foreach (var e in list)
            {
                Queue.Enqueue(e);
            }
        }

        var wheel = Input.mouseScrollDelta.y;

        if (_mouseOn && !Mathf.Approximately(wheel, 0f))
        {
            Queue.Enqueue(new Event { type = EventType.ScrollWheel, mousePosition = _mouse, delta = new Vector2(0f, -wheel * 3f), modifiers = modifiers });
        }
    }

    // The game's combat log (GuiConsoleScreen) on this PC: hidden (scale 0) while our copy is on the
    // second monitor, back when not.
    private static void HideGameLog(bool hide)
    {
        try
        {
            if (hide)
            {
                var screen = Gui.GuiService?.GetScreen<GuiConsoleScreen>();

                if (screen == null)
                {
                    return;
                }

                if (_hiddenLog != screen.transform)
                {
                    _hiddenLog = screen.transform;
                }

                if (_hiddenLog.localScale != Vector3.zero)
                {
                    _hiddenLog.localScale = Vector3.zero;
                }
            }
            else if (_hiddenLog != null)
            {
                _hiddenLog.localScale = Vector3.one;
                _hiddenLog = null;
            }
        }
        catch
        {
            _hiddenLog = null;
        }
    }

    // --- Drawing (DmOverlay.OnGUI) ----------------------------------------------------------------

    // Draws the DM UI: on the main screen as usual, or - when it is on the second monitor - with
    // main-screen mouse events kept away, replayed second-monitor mouse events, and the Repaint
    // going into the monitor's texture.
    internal static void DrawUi(Action draw)
    {
        if (!UiOnMonitor)
        {
            draw();
            return;
        }

        var real = Event.current;

        switch (real.type)
        {
            case EventType.MouseDown:
            case EventType.MouseUp:
            case EventType.MouseDrag:
            case EventType.MouseMove:
            case EventType.ScrollWheel:
            case EventType.ContextClick:
            case EventType.MouseEnterWindow:
            case EventType.MouseLeaveWindow:
                return; // main-screen mouse: not for the DM UI

            case EventType.Repaint:
                // Replayed mouse events use the Repaint slot (after this frame's Layout); the texture
                // keeps the last picture meanwhile. Drags alternate with repaints so the picture keeps
                // moving.
                if (Queue.Count > 0 && !(_lastWasReplay && Queue.Peek().type == EventType.MouseDrag))
                {
                    _lastWasReplay = true;
                    var replay = Queue.Dequeue();

                    // A click takes the keyboard away from a text box, unless it is on that box
                    // (the box takes it back while handling the click).
                    if (replay.type == EventType.MouseDown)
                    {
                        GUIUtility.keyboardControl = 0;
                    }

                    var clips = ClipCount();

                    try
                    {
                        Event.current = replay;
                        draw();
                    }
                    catch (Exception ex)
                    {
                        Main.Log("Second monitor event failed: " + ex.Message);
                    }
                    finally
                    {
                        Event.current = real;
                        CloseLeftOpenClips(clips);
                    }

                    return;
                }

                _lastWasReplay = false;
                Render(draw, real);
                return;

            default:
                // Layout, keys, commands: pass through, with the mouse where it is on the monitor.
                var saved = real.mousePosition;
                real.mousePosition = _mouse;

                try
                {
                    draw();
                }
                finally
                {
                    real.mousePosition = saved;
                }

                return;
        }
    }

    // The "pushing more GUIClips than you are popping" error (v0.20.2; 255 in one session, one per
    // click / scroll on monitor 2): when a click is used inside one of the menu's panel areas,
    // Unity's GUILayout.EndArea skips closing that area (it checks for a used event). Normally the
    // whole OnGUI event is then "used" and Unity doesn't check the balance; a replayed click runs
    // inside the frame's Repaint, which isn't used, so Unity complained. After a replayed event we
    // close whatever it left open, back to where it started.
    private static MethodInfo _clipCount;
    private static bool _clipCountLooked;

    private static int ClipCount()
    {
        if (!_clipCountLooked)
        {
            _clipCountLooked = true;
            _clipCount = typeof(GUI).Assembly.GetType("UnityEngine.GUIClip")
                ?.GetMethod("Internal_GetCount", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

            if (_clipCount == null)
            {
                Main.Log("Second monitor: Unity's GUIClip count not found - clicks there may log GUIClip errors");
            }
        }

        try
        {
            return _clipCount == null ? -1 : (int)_clipCount.Invoke(null, null);
        }
        catch
        {
            return -1;
        }
    }

    private static void CloseLeftOpenClips(int before)
    {
        if (before < 0)
        {
            return;
        }

        for (var left = ClipCount() - before; left > 0; left--)
        {
            GUI.EndGroup();
        }
    }

    // True while the DM UI is being drawn into the second monitor's picture.
    internal static bool Rendering;

    // Monitor 2's picture is being drawn while the mouse is not on monitor 2: nothing may look
    // hovered and no hover text shows (v0.21.10 ghost hover fix; confirmed by Pyrae's test and the log 11-26).
    internal static bool HoverOff => Rendering && !_mouseOn;

    private static void Render(Action draw, Event real)
    {
        var previous = RenderTexture.active;
        var saved = real.mousePosition;

        try
        {
            RenderTexture.active = _texture;
            GL.PushMatrix();
            GL.LoadPixelMatrix(0, _texture.width, _texture.height, 0);
            GL.Clear(true, true, Background);
            // Ghost hover (Pyrae 11-26) - a cause found with the v0.21.7-v0.21.9 logs: inside the
            // menu's areas and scrolling lists Unity takes the mouse from its own record of it, which
            // is always the real mouse in the pixels of whichever monitor it is on, and which no event
            // of ours changes. With the mouse on monitor 2 that record is right; with it on the game
            // screen, monitor 2's picture hovered at the game-screen pixels. So while the mouse is off
            // monitor 2 the picture is drawn with no hover at all (DmMonitorHoverOffPatch, DmTooltip).
            var ghostFree = new Event(real) { mousePosition = _mouse };
            Event.current = ghostFree;
            Rendering = true;
            draw();
        }
        catch (Exception ex)
        {
            Main.Log("Second monitor drawing failed: " + ex.Message);
        }
        finally
        {
            Rendering = false;
            Event.current = real;
            real.mousePosition = saved;
            GL.PopMatrix();
            RenderTexture.active = previous;
        }
    }
}

// Ghost hover fix (v0.21.10): while monitor 2's picture is drawn with the mouse off monitor 2, every
// control is drawn as not hovered. Unity's own hover check (for controls with an ID, in native code)
// would use the mouse's game-screen pixels (see DmMonitor.Render), so the draw goes through Unity's
// other native call, which takes the hover answer from us. With the mouse on monitor 2 nothing changes.
[HarmonyPatch]
internal static class DmMonitorHoverOffPatch
{
    private static Action<GUIStyle, Rect, GUIContent, bool, bool, bool, bool> _drawWithHover;

    private static IEnumerable<MethodBase> TargetMethods()
    {
        var internalDraw = AccessTools.Method(typeof(GUIStyle), "Internal_Draw",
            new[] { typeof(Rect), typeof(GUIContent), typeof(bool), typeof(bool), typeof(bool), typeof(bool) });
        var draw = AccessTools.Method(typeof(GUIStyle), "Draw",
            new[] { typeof(Rect), typeof(GUIContent), typeof(int), typeof(bool), typeof(bool), typeof(bool), typeof(bool) });

        if (internalDraw == null || draw == null)
        {
            Main.Log("Second monitor: Unity's GUIStyle.Draw not found - hover may show where the mouse is on the game screen");
            yield break;
        }

        _drawWithHover = AccessTools.MethodDelegate<Action<GUIStyle, Rect, GUIContent, bool, bool, bool, bool>>(internalDraw);
        yield return draw;
    }

    private static bool Prefix(GUIStyle __instance, Rect position, GUIContent content, int controlId, bool isActive,
        bool on, bool hasKeyboardFocus)
    {
        if (!DmMonitor.HoverOff || _drawWithHover == null)
        {
            return true;
        }

        try
        {
            _drawWithHover(__instance, position, content, false, isActive, on, hasKeyboardFocus);
            return false;
        }
        catch
        {
            return true;
        }
    }
}

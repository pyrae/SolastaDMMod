using UnityEngine;

namespace SolastaDMMod;

// Runs the DM tools every frame, watches the DM hotkeys (Ctrl+Shift+H pause, Ctrl+Shift+U DM menu -
// backups for the toolbar buttons) and shows a short message at the top of the screen.
internal sealed class DmOverlay : MonoBehaviour
{
    private const float ShowSeconds = 8f;

    private static string _message;
    private static float _hideAt;
    private GUIStyle _textStyle;
    private System.Action _drawMessages;

    private static DisplaySettings? _preview;     // "Preview here" in Settings: show with the players' look
    private static bool _wasOnLocation;           // to close the DM menu once when leaving a map

    internal static void Show(string message) => Show(message, null);

    internal static void Show(string message, DisplaySettings? preview)
    {
        _message = message;
        _preview = preview;
        _hideAt = Time.realtimeSinceStartup + ShowSeconds;
    }

    private void Update()
    {
        // Leaving a map clears any pause (held commands belong to the old map). The DM menu closes
        // once on leaving; on the campaign map it may be opened again for the Travel tab (v0.21.0).
        var onLocation = Gui.GameLocation != null;

        if (!onLocation)
        {
            DmGuard.Run("Pause", DmPause.ResetLocal);
            DmGuard.Run("Party wipe", DmWipe.ResetLocal);
            DmGuard.Run("Surprise", DmSurprise.ResetLocal);
            DmGuard.Run("Rolls", DmRolls.ResetLocal);

            if (_wasOnLocation)
            {
                DmGuard.Run("DM menu", DmSpawnMenu.ResetLocal);
            }
        }
        else if (!_wasOnLocation)
        {
            DmGuard.Run("DM menu", DmSpawnMenu.ResetLocal);   // arriving on a map (e.g. a travel fight): menu starts fresh
        }

        _wasOnLocation = onLocation;

        // Each on its own: an error in one never stops the ones after it (v0.30.1).
        DmGuard.Run("Stuck keys", DmStuckKeys.Update);   // every PC: a Shift / Ctrl / Alt the game wrongly thinks is held
        DmGuard.Run("Combat log", DmCombatLog.Track);
        DmGuard.Run("DM menu", DmKeys.Update);   // first: notes an Esc meant for the DM tools before they cancel
        DmGuard.Run("DM menu", DmSpawnMenu.Update);
        DmGuard.Run("Toolbar", DmToolbar.Update);
        DmGuard.Run("Cast spell", DmSpellTool.Update);
        DmGuard.Run("Teleport", DmTeleport.Update);
        DmGuard.Run("Control", DmControl.Update);
        DmGuard.Run("Items", DmItems.Update);
        DmGuard.Run("Turns", DmTurns.Update);
        DmGuard.Run("Session", DmSession.Update);
        DmGuard.Run("Fog", DmFog.Update);
        DmGuard.Run("Second monitor", DmMonitor.Update);
        DmGuard.Run("Combat log", DmLog.Update);
        DmGuard.Run("Hide", DmHide.Update);
        DmGuard.Run("Party", DmSideline.Update);
        DmGuard.Run("Notes", DmNotes.Update);
        DmGuard.Run("Startup", Main.CheckPatchOrderOnce);
        DmGuard.Run("Edit Spawn", DmLooksPanel.Update);
        DmGuard.Run("Surprise", DmSurprise.Update);
        DmGuard.Run("Travel", DmTravel.Update);
        DmGuard.Run("Votes", DmVote.Update);
        DmGuard.Run("Camera", DmCamera.Update);
        DmGuard.Run("DM menu", Hotkeys);
        DmGuard.Run("Messages", DmErrors.TellDm);
    }

    private static void Hotkeys()
    {
        // Esc cancels placing monsters (the menu itself handles Esc while open).
        if (DmSpawnMenu.IsPlacing && Input.GetKeyDown(KeyCode.Escape))
        {
            DmSpawnMenu.HandleRightClick();
        }

        var ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        var shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

        if (!ctrl || !shift)
        {
            return;
        }

        // Ctrl + Shift + H: DM pause / unpause (host only)
        if (Input.GetKeyDown(KeyCode.H))
        {
            DmPause.RequestToggle();
        }

        // Ctrl + Shift + U: open / close the DM menu (host only)
        if (Input.GetKeyDown(KeyCode.U))
        {
            DmSpawnMenu.Toggle();
        }
    }

    private void OnGUI()
    {
        // Map things - always on the main screen.
        // Each on its own: an error in one never stops the ones after it (v0.30.1).
        DmGuard.Draw("Fog", null, DmFog.OnGUI);          // "unseen" tags - under everything else
        DmGuard.Draw("Spawn mobs", "map marks", DmSpawnMenu.DrawMarks);
        DmGuard.Draw("Notes", "map", DmNotes.OnGUI);     // map notes (v0.24.0) - every PC

        // The DM menu and toolbar: here, unless they are on the DM's second monitor (drawn last).
        if (!DmMonitor.UiOnMonitor)
        {
            DrawDmUi();
        }

        DmGuard.Draw("Cast spell", "map", DmSpellTool.OnGUI);
        DmGuard.Draw("Teleport", "map", DmTeleport.OnGUI);
        DmGuard.Draw("Control", "map", DmControl.OnGUI);
        DmGuard.Draw("Messages", null, _drawMessages ??= DrawMessages);
        DmGuard.Draw("Zoom", null, DmZoom.OnGUI);
        DmGuard.Draw("Votes", null, DmVote.OnGUI);   // vote counts on the game's own choices (every PC, main screen)
        DmGuard.Draw("PC Menu", null, DmPlayerMenu.OnGUI);   // players' PC Menu (players' PCs only, v0.22.0)

        if (DmMonitor.UiOnMonitor)
        {
            DmMonitor.DrawUi(() =>
            {
                DrawDmUi();
                DmGuard.Draw("Hover text", null, DmTooltip.Draw);
            });
        }
        else
        {
            // Hover description of a spell / monster list row - drawn last, on top of everything.
            DmGuard.Draw("Hover text", null, DmTooltip.Draw);
        }
    }

    private void DrawMessages()
    {
        // Look of the top-of-screen messages: DM menu -> Settings (players' PCs get the DM's choice).
        var showMessage = !string.IsNullOrEmpty(_message) && Time.realtimeSinceStartup <= _hideAt;
        var settings = showMessage && _preview.HasValue ? _preview.Value : DmSettings.Current;
        var y = 40f;

        if (showMessage)
        {
            y += DrawBox(_message, 22f, 900f, 70f, settings, y, bold: false) + 10f;
        }

        if (DmPause.IsPaused && DmCues.CueText != null && !DmWipe.Pending && !DmSurprise.Pending)
        {
            DrawBox(DmCues.Banner(), 30f, 760f, 56f, settings, y, bold: true);   // DM cue pause (v0.23.0)
        }
        else if (DmPause.IsPaused)
        {
            DrawBox(DmWipe.Pending ? "PARTY WIPE - DM DECIDING" : DmSurprise.Pending ? "MONSTERS SPOTTED - DM DECIDING" : "PAUSED BY DM", 30f, 520f, 56f, settings, y, bold: true);
        }
        else if (DmTravel.Pending)
        {
            // Campaign map: a travel encounter waits for the DM (every PC; Pyrae 2026-11-25: DM-cue format).
            DrawBox("ENCOUNTER - DM", 30f, 520f, 56f, settings, y, bold: true);
        }
    }

    // DM menu, toolbar and (second monitor only) the combat log copy.
    private static void DrawDmUi()
    {
        // The toolbar and log are drawn on top of the menu, but the menu sees mouse events first:
        // while the mouse is over one of them, hide mouse events from the menu so a click doesn't also
        // press the menu underneath (Pyrae, 2026-11-07).
        var e = Event.current;
        var hideFromMenu = (e.isMouse || e.type == EventType.ScrollWheel) && MouseOverToolbarOrLog();
        DmTooltip.Begin();
        var eventType = e.type;

        if (hideFromMenu)
        {
            e.type = EventType.Ignore;
        }

        DmGuard.Draw("DM menu", null, DmSpawnMenu.OnGUI);

        if (hideFromMenu)
        {
            e.type = eventType;
        }

        DmGuard.Draw("Combat log", null, DmLog.OnGUI);
        DmGuard.Draw("Toolbar", null, DmToolbar.OnGUI);
    }

    private static bool MouseOverToolbarOrLog()
    {
        try
        {
            return DmToolbar.IsMouseOver() || DmLog.IsMouseOver();
        }
        catch (System.Exception ex)
        {
            DmErrors.Report("Toolbar", "finding the mouse", ex);
            return false;
        }
    }

    // Box and text drawn separately, each with its own size and opacity. The box grows taller if
    // the text needs more room, so text is never cut off. Returns the box height.
    private float DrawBox(string text, float baseFont, float baseWidth, float baseHeight, DisplaySettings s, float y, bool bold)
    {
        _textStyle ??= new GUIStyle(GUI.skin.label)
        {
            alignment = TextAnchor.MiddleCenter,
            wordWrap = true
        };

        _textStyle.normal.textColor = GUI.skin.box.normal.textColor;
        _textStyle.fontSize = Mathf.RoundToInt(baseFont * s.TextScale);
        _textStyle.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;

        var width = Mathf.Min(baseWidth * s.BoxScale, Screen.width - 40f);
        var textHeight = _textStyle.CalcHeight(new GUIContent(text), width - 16f) + 12f;
        var height = Mathf.Max(baseHeight * s.BoxScale, textHeight);
        var rect = new Rect((Screen.width - width) / 2f, y, width, height);

        var oldColor = GUI.color;

        if (s.BoxOpacity > 0f)
        {
            // The game's box image is see-through, so paint a solid dark background first:
            // at 100% the box is fully solid.
            GUI.color = new Color(0.07f, 0.07f, 0.09f, s.BoxOpacity);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = new Color(oldColor.r, oldColor.g, oldColor.b, s.BoxOpacity);
            GUI.Box(rect, string.Empty);   // the frame
        }

        GUI.color = new Color(oldColor.r, oldColor.g, oldColor.b, s.TextOpacity);
        GUI.Label(new Rect(rect.x + 8f, rect.y, rect.width - 16f, rect.height), text, _textStyle);
        GUI.color = oldColor;
        return height;
    }
}

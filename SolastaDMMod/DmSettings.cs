using System;
using UnityEngine;

namespace SolastaDMMod;

// How the messages at the top of the screen look (the short info messages and the
// PAUSED / PARTY WIPE banner): text size, text opacity, box size, box opacity.
internal struct DisplaySettings
{
    internal float TextScale, TextOpacity, BoxScale, BoxOpacity;

    internal static DisplaySettings Defaults => new() { TextScale = 2f, TextOpacity = 1f, BoxScale = 1.5f, BoxOpacity = 1f };

    internal float[] ToArray() => new[] { TextScale, TextOpacity, BoxScale, BoxOpacity };

    internal static DisplaySettings FromArray(float[] values) =>
        values is not { Length: >= 4 }
            ? Defaults
            : new DisplaySettings
            {
                TextScale = Mathf.Clamp(values[0], 0.5f, 3f),
                TextOpacity = Mathf.Clamp(values[1], 0.2f, 1f),
                BoxScale = Mathf.Clamp(values[2], 0.5f, 3f),
                BoxOpacity = Mathf.Clamp(values[3], 0f, 1f)
            };
}

// "Settings" tab of the DM menu. Two sets of display settings:
//   * My PC (the DM) - used on the DM's own screen.
//   * Players' PCs - since v0.22.1 (Pyrae 11-27) each player sets his own in his PC Menu ->
//     Settings (DmPlayerMenu); they start from the last ones the DM sent with older versions.
// Saved with Unity PlayerPrefs on each PC.
internal static class DmSettings
{
    private const string MineKey = "SolastaDMMod.Settings.Mine.";
    private const string ReceivedKey = "SolastaDMMod.Settings.FromDm.";     // on a player's PC
    private const string Sample = "Sample message - this is how DM messages will look.";

    private static bool _loaded;
    private static DisplaySettings _mine, _received;

    // What this PC uses right now.
    internal static DisplaySettings Current
    {
        get
        {
            Load();
            return DmNetwork.IsMultiplayer && !DmNetwork.IsHost ? _received : _mine;
        }
    }

    private static float _resetFogConfirmUntil;

    // --- Panel -----------------------------------------------------------------------------------

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        Load();

        GUILayout.Label("Messages at the top of the screen (info messages and the PAUSED banner)", labelStyle);
        GUILayout.Space(6);
        GUILayout.BeginHorizontal();

        // My PC
        GUILayout.BeginVertical(GUI.skin.box, GUILayout.Width(515));
        GUILayout.Label("MY PC (DM)", labelStyle);

        if (DrawSliders(ref _mine, labelStyle))
        {
            Save(MineKey, _mine);
            DmOverlay.Show(Sample);
        }

        GUILayout.Space(6);
        GUILayout.BeginHorizontal();

        if (GUILayout.Button("Show sample", buttonStyle, GUILayout.Width(200), GUILayout.Height(32)))
        {
            DmOverlay.Show(Sample);
        }

        if (GUILayout.Button("Defaults", buttonStyle, GUILayout.Width(140), GUILayout.Height(32)))
        {
            _mine = DisplaySettings.Defaults;
            Save(MineKey, _mine);
            DmOverlay.Show(Sample);
        }

        GUILayout.EndHorizontal();
        GUILayout.EndVertical();
        GUILayout.Space(12);

        // Players' PCs: since v0.22.1 each player sets his own in the PC Menu's Settings tab (Pyrae 11-27).
        GUILayout.BeginVertical(GUI.skin.box, GUILayout.Width(515));
        GUILayout.Label("PLAYERS' PCs", labelStyle);
        GUILayout.Label("Each player sets his own in his PC Menu -> Settings.", labelStyle);
        GUILayout.EndVertical();

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        // DM cues (v0.23.0): what players see while a "- **DM**" cue has paused the game.
        GUILayout.Space(16);
        GUILayout.Label("DM CUE PAUSE - what players see while a \"- **DM**\" cue has paused the game (you see the cue itself)", labelStyle);
        GUILayout.BeginHorizontal();
        // Only the part before " - **DM**" can be changed (Pyrae 11-27).
        var cuePrefix = GUILayout.TextField(DmCues.PlayerPrefix, 60, GUILayout.Width(480), GUILayout.Height(32));

        if (cuePrefix != DmCues.PlayerPrefix)
        {
            DmCues.PlayerPrefix = cuePrefix;
        }

        GUILayout.Label(DmCues.Suffix, labelStyle, GUILayout.Width(120));

        if (GUILayout.Button("Default", buttonStyle, GUILayout.Width(140), GUILayout.Height(32)))
        {
            DmCues.PlayerPrefix = DmCues.DefaultPlayerPrefix;
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.Space(16);
        GUILayout.Label("LISTS", labelStyle);
        GUILayout.BeginHorizontal();

        if (GUILayout.Button("Export lists (CSV)", buttonStyle, GUILayout.Width(260), GUILayout.Height(34)))
        {
            DmExport.Export();
        }

        GUILayout.Label("  Writes monsters.csv, spells.csv and items.csv to Mods\\SolastaDMMod\\Export (open in Excel).", labelStyle);
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        // DM fog view (toolbar "Fog" button) - this PC only.
        GUILayout.Space(16);
        GUILayout.Label("DM FOG VIEW (toolbar \"Fog\" button) - your screen only", labelStyle);
        GUILayout.BeginHorizontal();
        var strength = Slider("Fog strength", DmFog.Strength, 0f, 1f, 20f, DmFog.StrengthText, labelStyle);

        if (!Mathf.Approximately(strength, DmFog.Strength))
        {
            DmFog.SetStrength(strength);
        }

        GUILayout.Label("  0% = clear, 100% = solid", labelStyle);
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        // Reset fog: everyone's map becomes unexplored again - needs a second click to confirm.
        GUILayout.BeginHorizontal();
        var confirming = Time.realtimeSinceStartup < _resetFogConfirmUntil;

        if (GUILayout.Button(confirming ? "Click again to reset the fog" : "Reset fog...", buttonStyle, GUILayout.Width(300), GUILayout.Height(34)))
        {
            if (confirming)
            {
                _resetFogConfirmUntil = 0f;
                DmFogReset.Request();
            }
            else
            {
                _resetFogConfirmUntil = Time.realtimeSinceStartup + 5f;
            }
        }

        GUILayout.Label(confirming
            ? "  The whole map becomes unexplored again on every PC (saved with the game)."
            : "  Makes the whole current map unexplored again, for everyone.", labelStyle);
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        DmMonitor.DrawSettings(labelStyle, buttonStyle);
    }

    // Returns true if anything changed.
    private static bool DrawSliders(ref DisplaySettings s, GUIStyle labelStyle)
    {
        var before = s;
        s.TextScale = Slider("Text size", s.TextScale, 0.5f, 3f, 10f, $"{s.TextScale:0.0}x", labelStyle);
        s.TextOpacity = Slider("Text opacity", s.TextOpacity, 0.2f, 1f, 20f, $"{s.TextOpacity * 100f:0}%", labelStyle);
        s.BoxScale = Slider("Box size", s.BoxScale, 0.5f, 3f, 10f, $"{s.BoxScale:0.0}x", labelStyle);
        s.BoxOpacity = Slider("Box opacity", s.BoxOpacity, 0f, 1f, 20f, $"{s.BoxOpacity * 100f:0}%", labelStyle);

        return !Mathf.Approximately(before.TextScale, s.TextScale) || !Mathf.Approximately(before.TextOpacity, s.TextOpacity)
               || !Mathf.Approximately(before.BoxScale, s.BoxScale) || !Mathf.Approximately(before.BoxOpacity, s.BoxOpacity);
    }

    private static float Slider(string label, float value, float min, float max, float steps, string shown, GUIStyle labelStyle)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(label, labelStyle, GUILayout.Width(140));
        var v = GUILayout.HorizontalSlider(value, min, max, GUILayout.Width(230));
        GUILayout.Label(shown, labelStyle, GUILayout.Width(80));
        GUILayout.EndHorizontal();
        return Mathf.Round(v * steps) / steps;   // 0.1x / 5% steps
    }

    // --- A player's own settings (PC Menu -> Settings, v0.22.1) -----------------------------------

    internal static void Update()
    {
    }

    internal static void DrawPlayerPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        Load();
        GUILayout.Label("Messages at the top of the screen (DM messages and the PAUSED banner)", labelStyle);
        GUILayout.Space(6);

        if (DrawSliders(ref _received, labelStyle))
        {
            Save(ReceivedKey, _received);
            DmOverlay.Show(Sample);
        }

        GUILayout.Space(6);
        GUILayout.BeginHorizontal();

        if (GUILayout.Button("Show sample", buttonStyle, GUILayout.Width(200), GUILayout.Height(32)))
        {
            DmOverlay.Show(Sample);
        }

        if (GUILayout.Button("Defaults", buttonStyle, GUILayout.Width(140), GUILayout.Height(32)))
        {
            _received = DisplaySettings.Defaults;
            Save(ReceivedKey, _received);
            DmOverlay.Show(Sample);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
    }

    // Older DM versions sent their choice; kept so a mixed setup doesn't break (nothing sends it now).
    internal static void OnReceived(float[] values, bool showSample)
    {
        if (DmNetwork.IsHost)
        {
            return;
        }

        Load();
        _received = DisplaySettings.FromArray(values);
        Save(ReceivedKey, _received);

        if (showSample)
        {
            DmOverlay.Show(Sample);
        }
    }

    // --- Storage ----------------------------------------------------------------------------------

    private static void Load()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        _mine = Read(MineKey);
        _received = Read(ReceivedKey);
    }

    private static DisplaySettings Read(string key)
    {
        var d = DisplaySettings.Defaults;

        return DisplaySettings.FromArray(new[]
        {
            PlayerPrefs.GetFloat(key + "TextScale", d.TextScale),
            PlayerPrefs.GetFloat(key + "TextOpacity", d.TextOpacity),
            PlayerPrefs.GetFloat(key + "BoxScale", d.BoxScale),
            PlayerPrefs.GetFloat(key + "BoxOpacity", d.BoxOpacity)
        });
    }

    private static void Save(string key, DisplaySettings s)
    {
        PlayerPrefs.SetFloat(key + "TextScale", s.TextScale);
        PlayerPrefs.SetFloat(key + "TextOpacity", s.TextOpacity);
        PlayerPrefs.SetFloat(key + "BoxScale", s.BoxScale);
        PlayerPrefs.SetFloat(key + "BoxOpacity", s.BoxOpacity);
        PlayerPrefs.Save();
    }
}

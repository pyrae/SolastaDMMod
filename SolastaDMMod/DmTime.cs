using System;
using System.Collections;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// Tell and advance time (v0.23.0, work list item 3 - Pyrae 2026-11-27).
//   * DM menu -> Time tab: the day and time, -/+ boxes for days / hours / minutes and "Advance time",
//     plus "Skip to dawn" and "Skip to night".
//   * Players see "Day 3 · 2:20 PM" in their PC Menu box (view only - DmPlayerMenu).
//   * Not during a fight (Pyrae): the game doesn't count spells / conditions down in combat.
//   * Everyone gets a log line and a top-of-screen message: "8 hours pass - it is now 10:00 PM, day 3".
//
// The game's own way (FunctorSkipTime, the skip-time step its campaigns use): GameTime.UpdateTime(seconds).
// That fires the game's second / round / hour / day ticks, so spell and condition durations run out
// (GameLocationManager.RealTimeRoundTicked -> TickRounds, outside battle), timed activators count,
// outdoor lighting follows the hour (GameLocationVisibilityManager), and the party's time is counted.
// Dawn = the game's dawn hour (GameTime.DawnHour, 8 AM - also its "new day"); night = the first hour
// after noon whose lighting matches midnight's (GameConfiguration.Lighting, the game's own data).
// A synced command, so every PC moves its clock at the same tick. (UB's "increase game time" buttons
// change only the PC that clicks them.)
internal static class DmTime
{
    internal static GameTime Clock => Gui.GameCampaign != null ? Gui.GameCampaign.GameTime : null;

    internal static string Now()
    {
        var t = Clock;
        return t == null ? string.Empty : $"Day {t.CampaignDay} · {ShortTime(t.TimeInfo.Hour, t.TimeInfo.Minute)}";
    }

    internal static string ShortTime(int hour, int minute)
    {
        var h12 = hour % 12 == 0 ? 12 : hour % 12;
        return $"{h12}:{minute:00} {(hour < 12 ? "AM" : "PM")}";
    }

    // "Day 3 14:20:05" - for the combat log file.
    internal static string Stamp()
    {
        var t = Clock;
        return t == null ? "Day ? --:--:--" : $"Day {t.CampaignDay} {t.TimeInfo.Hour:00}:{t.TimeInfo.Minute:00}:{t.TimeInfo.Second:00}";
    }

    private static bool InBattle => ServiceRepository.GetService<IGameLocationBattleService>() is { IsBattleInProgress: true };

    internal static int NightHour()
    {
        try
        {
            var lighting = GameConfiguration.Lighting;
            var midnight = lighting.GetLightingState(0);

            for (var h = 12; h < 24; h++)
            {
                if (lighting.GetLightingState(h) == midnight)
                {
                    return h;
                }
            }
        }
        catch (Exception ex)
        {
            Main.Log("Time: reading the game's night hour failed: " + ex.Message);
        }

        return 20;
    }

    // Seconds from now until the next hh:00 (tomorrow if it's already past) - FunctorSkipTime's formula.
    private static int SecondsUntil(int hour)
    {
        var t = Clock;
        var into = t.TimeInfo.Minute * 60 + t.TimeInfo.Second;
        return hour > t.TimeInfo.Hour ? 3600 * (hour - t.TimeInfo.Hour) - into : 3600 * (24 - t.TimeInfo.Hour + hour) - into;
    }

    // --- DM side ----------------------------------------------------------------------------------

    internal static void RequestSkip(int seconds)
    {
        if (!DmNetwork.IsMultiplayer || !DmNetwork.IsHost || Clock == null)
        {
            DmOverlay.Show("Time: only the host (DM), in multiplayer.");
            return;
        }

        if (InBattle)
        {
            DmOverlay.Show("Time can't be moved during a fight.");
            return;
        }

        if (seconds <= 0)
        {
            DmOverlay.Show("Time: set some days, hours or minutes first.");
            return;
        }

        DmNetwork.Send(DmNetwork.DmCommand.TimeSkip, seconds);
    }

    // --- Every PC, same tick ----------------------------------------------------------------------

    internal static IEnumerator SkipAsync(string sender, int seconds)
    {
        try
        {
            var clock = Clock;

            if (clock == null || InBattle || seconds <= 0)
            {
                Main.Log($"Time skip by {sender} ignored (no clock, in a fight, or nothing to skip)");
                yield break;
            }

            var paused = clock.Paused;

            if (paused)
            {
                clock.Play();   // UpdateTime does nothing while the game clock is paused
            }

            clock.UpdateTime(seconds);
            ServiceRepository.GetService<IGameLocationVisibilityService>()?.ForceUpdateGlobalIllumination(clock.TimeInfo.Hour);

            if (paused)
            {
                clock.Pause();
            }

            var text = $"{Span(seconds)} pass{(seconds == 3600 || seconds == 60 || seconds == 86400 ? "es" : string.Empty)} - it is now {ShortTime(clock.TimeInfo.Hour, clock.TimeInfo.Minute)}, day {clock.CampaignDay}";
            Main.Log($"Time skip by {sender}: {text}");
            DmRolls.ConsoleLine(text);
            DmOverlay.Show(text);
        }
        catch (Exception ex)
        {
            Main.Log("Time skip failed: " + ex);
        }
    }

    private static string Span(int seconds)
    {
        var d = seconds / 86400;
        var h = seconds % 86400 / 3600;
        var m = seconds % 3600 / 60;
        var parts = new System.Collections.Generic.List<string>();

        if (d > 0)
        {
            parts.Add(d == 1 ? "1 day" : $"{d} days");
        }

        if (h > 0)
        {
            parts.Add(h == 1 ? "1 hour" : $"{h} hours");
        }

        if (m > 0 || parts.Count == 0)
        {
            parts.Add(m == 1 ? "1 minute" : $"{m} minutes");
        }

        return string.Join(" ", parts);
    }

    // --- DM menu -> Time tab ----------------------------------------------------------------------

    private static int _days, _hours, _minutes;
    private static string _dText = "0", _hText = "0", _mText = "0";
    private static GUIStyle _big, _head;

    private static void Stepper(string label, ref int value, ref string text, int max, GUIStyle labelStyle)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(label, _head, GUILayout.Width(110));

        if (GUILayout.Button("-", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(34), GUILayout.Height(30)))
        {
            value = Mathf.Max(0, value - 1);
            text = value.ToString(CultureInfo.InvariantCulture);
        }

        var typed = GUILayout.TextField(text, 3, GUILayout.Width(60), GUILayout.Height(30));

        if (typed != text)
        {
            text = typed;

            if (int.TryParse(typed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v >= 0)
            {
                value = Mathf.Min(v, max);
            }
            else if (typed.Length == 0)
            {
                value = 0;
            }
        }

        if (GUILayout.Button("+", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(34), GUILayout.Height(30)))
        {
            value = Mathf.Min(max, value + 1);
            text = value.ToString(CultureInfo.InvariantCulture);
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
    }

    internal static void DrawPanel(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        _head ??= new GUIStyle(labelStyle) { fontStyle = FontStyle.Bold };
        _big ??= new GUIStyle(labelStyle) { fontSize = 30, fontStyle = FontStyle.Bold };

        var clock = Clock;

        if (clock == null || Gui.GameLocation == null)
        {
            GUILayout.Label("Time works on a map.", labelStyle);
            return;
        }

        GUILayout.Label(Now(), _big, GUILayout.Height(44));
        GUILayout.Space(8);

        var fighting = InBattle;

        if (fighting)
        {
            GUILayout.Label("A fight is on - time can't be moved until it ends.", labelStyle);
        }

        GUI.enabled = !fighting;

        Stepper("Days:", ref _days, ref _dText, 99, labelStyle);
        Stepper("Hours:", ref _hours, ref _hText, 23, labelStyle);
        Stepper("Minutes:", ref _minutes, ref _mText, 59, labelStyle);

        GUILayout.Space(6);
        GUILayout.BeginHorizontal();
        GUILayout.Space(110);

        if (DmRolls.GoButton("Advance time", buttonStyle, 200))
        {
            RequestSkip(_days * 86400 + _hours * 3600 + _minutes * 60);
        }

        if (GUILayout.Button("Clear", DmSpawnMenu.SmallButtonStyle, GUILayout.Width(80), GUILayout.Height(34)))
        {
            _days = _hours = _minutes = 0;
            _dText = _hText = _mText = "0";
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();

        GUILayout.Space(10);
        GUILayout.BeginHorizontal();
        GUILayout.Space(110);
        var dawn = GameTime.DawnHour;
        var night = NightHour();

        if (DmRolls.GoButton($"Skip to dawn ({ShortTime(dawn, 0)})", buttonStyle, 260))
        {
            RequestSkip(SecondsUntil(dawn));
        }

        if (DmRolls.GoButton($"Skip to night ({ShortTime(night, 0)})", buttonStyle, 260))
        {
            RequestSkip(SecondsUntil(night));
        }

        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
        GUI.enabled = true;

        GUILayout.Space(10);
        GUILayout.Label("Spells, conditions, timed activators (e.g. the 12-hour \"Event\" timer) and outdoor light all follow the clock.", labelStyle);
        GUILayout.FlexibleSpace();
    }
}

// Auto-pause on DM cues (v0.23.0, work list item 4 - Pyrae 2026-11-27): a Lore Area / Activated Lore
// whose text ends in "- **DM**" pauses the game the moment it shows (every cue, Rubble included - he
// narrates an event each time). Every PC runs the game's lore step (FunctorDisplayLore) at the same
// tick, so each pauses itself (like the surprise pause); the DM unpauses with his normal Pause button.
// Banner: the DM sees "PAUSED - <cue>"; players see the DM's text from Settings (default
// "Somethings Up... - **DM**"), sent by the DM's PC. Multiplayer only (single player has no unpause).
internal static class DmCues
{
    internal const string Marker = "- **DM**";
    internal const string Suffix = " - **DM**";                 // fixed end of the players' banner (Pyrae 11-27)
    internal const string DefaultPlayerPrefix = "Somethings Up...";
    internal const string DefaultPlayerText = DefaultPlayerPrefix + Suffix;
    private const string PlayerTextKey = "SolastaDMMod.Cues.PlayerText";

    internal static string CueText;          // the cue that paused the game (null = a normal pause)
    internal static string PlayerBanner;     // what players see (sent by the DM)

    // v0.23.1 (Pyrae 11-27): only the part before " - **DM**" is editable; the end is fixed.
    internal static string PlayerPrefix
    {
        get
        {
            var saved = PlayerPrefs.GetString(PlayerTextKey, DefaultPlayerPrefix);
            return saved.EndsWith(Suffix, StringComparison.Ordinal) ? saved.Substring(0, saved.Length - Suffix.Length) : saved;
        }
        set
        {
            PlayerPrefs.SetString(PlayerTextKey, value ?? string.Empty);
            PlayerPrefs.Save();
        }
    }

    internal static string PlayerText => PlayerPrefix + Suffix;

    // v0.23.1 measuring (cue pause didn't fire in the 11-27 test): is the lore step hooked?
    internal static void ReportHook()
    {
        try
        {
            var method = AccessTools.Method(typeof(FunctorDisplayLore), nameof(FunctorDisplayLore.Execute));
            var info = method == null ? null : Harmony.GetPatchInfo(method);
            Main.Log($"DM cue watch: lore step {(method == null ? "NOT FOUND" : "found")}, our hook {(info != null && info.Prefixes.Count > 0 ? "installed" : "NOT installed")}");
        }
        catch (Exception ex)
        {
            Main.Log("DM cue watch check failed: " + ex.Message);
        }
    }

    internal static bool IsCue(string text) => !string.IsNullOrEmpty(text) && text.TrimEnd().EndsWith(Marker, StringComparison.Ordinal);

    internal static void OnLore(string text)
    {
        // v0.23.1 measuring: every lore text exactly as the game hands it to its lore step.
        var tail = text == null ? string.Empty : string.Join(" ", text.Substring(Math.Max(0, text.Length - 10)).Select(c => ((int)c).ToString("X")));
        Main.Log($"Lore shown: \"{text}\" (length {text?.Length ?? 0}, last chars {tail}) - cue: {(IsCue(text) ? "yes" : "no")}, multiplayer: {DmNetwork.IsMultiplayer}");

        DmCombatLog.WriteLore(text);

        if (!IsCue(text) || !DmNetwork.IsMultiplayer)
        {
            return;
        }

        CueText = text.Trim();
        DmPause.PauseFor("DM cue: " + CueText);

        if (DmNetwork.IsHost)
        {
            DmNetwork.Send(DmNetwork.DmCommand.CueBanner, PlayerText);
        }
    }

    // The DM's banner text arrived. If this PC somehow didn't see the cue itself, pause it now too -
    // DmPause only stops commands being SENT, never how they run, so a slightly later pause can't desync.
    internal static void OnBanner(string text)
    {
        PlayerBanner = string.IsNullOrEmpty(text) ? DefaultPlayerText : text;

        if (DmNetwork.IsHost)
        {
            return;
        }

        CueText ??= Marker;

        if (!DmPause.IsPaused)
        {
            DmPause.PauseFor("DM cue (message from the DM)");
        }
    }

    internal static string Banner() =>
        DmNetwork.IsHost ? "PAUSED - " + CueText : string.IsNullOrEmpty(PlayerBanner) ? DefaultPlayerText : PlayerBanner;
}

[HarmonyPatch(typeof(FunctorDisplayLore), nameof(FunctorDisplayLore.Execute))]
internal static class DmCuesLorePatch
{
    private static void Prefix(FunctorParametersDescription functorParameters)
    {
        try
        {
            DmCues.OnLore(functorParameters?.StringParameter);
        }
        catch (Exception ex)
        {
            Main.Log("DM cue check failed: " + ex.Message);
        }
    }
}

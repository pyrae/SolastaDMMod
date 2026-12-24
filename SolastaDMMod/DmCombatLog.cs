using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;

namespace SolastaDMMod;

// Combat log to a text file (v0.23.0, work list item 5 - Pyrae 2026-11-27; one timeline in v0.23.1).
//   * Only the DM's PC (the host in multiplayer) - its log has everything, secret rolls included.
//   * Every line of the game's log (fights, rolls, loot, lore lines, DM mod lines), stamped with the
//     game time: "[Day 3 14:20:05] Jeybin rolls a DEX (Thieves' Tools) ability check ...".
//   * v0.23.1 (Pyrae 11-27): ONE file per playthrough (campaign + the game's playthrough ID, the same in
//     every save of one playthrough): Logs\CombatLog_<campaign>_<id>.txt, carried on across game
//     sessions. One timeline: when the game time goes BACK (an earlier save was loaded), every line
//     later than the loaded time is removed first - so the file always follows the story actually played.
//     v0.23.2: no save / load lines at all (not part of the story). Lines go straight to disk (nothing builds up in
//     memory); the file is only read in full when an earlier save is loaded, to cut it.
// Hook: every log line goes through GameRecordTable.AddEntry (the game's console is a GameRecordTable);
// the text is built the way the monitor-2 log copy builds it (DmLog.PlainText).
internal static class DmCombatLog
{
    private static readonly Regex StampRegex = new(@"^\[Day (\d+) (\d\d):(\d\d):(\d\d)\]", RegexOptions.Compiled);

    private static string _file;          // the current playthrough's file
    private static long _last = -1;       // game time (seconds) of the newest line in it
    private static bool _failed;

    private static long Seconds(int day, int h, int m, int s) => (long)day * 86400 + h * 3600 + m * 60 + s;

    private static long NowSeconds()
    {
        var t = DmTime.Clock;
        return t == null ? -1 : Seconds(t.CampaignDay, t.TimeInfo.Hour, t.TimeInfo.Minute, t.TimeInfo.Second);
    }

    private static long LineSeconds(string line)
    {
        var m = StampRegex.Match(line);
        return m.Success
            ? Seconds(Number(m, 1), Number(m, 2), Number(m, 3), Number(m, 4))
            : -1;
    }

    private static int Number(Match m, int group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);

    private static string Safe(string text)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string((text ?? "Unknown").Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length == 0 ? "Unknown" : clean;
    }

    private static string FileForPlaythrough()
    {
        var campaign = ServiceRepository.GetService<ISessionService>()?.Session?.UserCampaignName;
        var guid = ServiceRepository.GetService<IGameService>()?.Game?.GameCampaign?.CampaignGuid;
        var id = string.IsNullOrEmpty(guid) ? "noid" : Safe(guid).Substring(0, Math.Min(8, Safe(guid).Length));
        var folder = Path.Combine(Main.ModEntry.Path, "Logs");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"CombatLog_{Safe(string.IsNullOrEmpty(campaign) ? "Campaign" : campaign)}_{id}.txt");
    }

    internal static void Write(GameConsoleEntry entry)
    {
        if (_failed || !DmNetwork.DmTools || !DmNetwork.IsHost || entry == null)
        {
            return;
        }

        try
        {
            var text = DmLog.PlainText(entry);

            if (string.IsNullOrWhiteSpace(text) || IsSaveLine(entry, text))
            {
                return;
            }

            WriteLine((entry.Indent ? "    " : string.Empty) + text);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    // v0.23.3 (Pyrae 11-27): lore and DM cue text shown on screen goes in the file too ("for now").
    internal static void WriteLore(string text)
    {
        if (_failed || !DmNetwork.DmTools || !DmNetwork.IsHost || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            WriteLine("Lore shown: " + text.Trim());
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    // v0.23.3 (Pyrae 11-27): every map that finishes loading (a new game, a loaded save, a map change).
    //   * The file is made right away (no waiting for the first story line).
    //   * Once per game session per playthrough: "===== Session started <real date and time> =====", so the
    //     real time a campaign took can be read from the file. It carries no game-time stamp, so the
    //     one-timeline cut never removes it.
    //   * An earlier save was loaded: the later lines are cut now, not at the next story line.
    internal static void OnMapReady()
    {
        if (_failed || !DmNetwork.DmTools || !DmNetwork.IsHost)
        {
            return;
        }

        try
        {
            Open();

            if (_sessionWritten.Add(_file))
            {
                File.AppendAllText(_file,
                    $"===== Session started {DateTime.Now:ddd yyyy-MM-dd h:mm tt} (real date and time) - game time {DmTime.Stamp()} ====={Environment.NewLine}",
                    new UTF8Encoding(false));
                _lastStamp[_file] = DmTime.Stamp();
                Main.Log("Combat log: session started line written");
            }

            var now = NowSeconds();

            if (now >= 0 && _last >= 0 && now < _last)
            {
                Cut(now);
                _last = now;
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private static readonly HashSet<string> _sessionWritten = new();

    // v0.23.4 (Pyrae 11-27): "===== Session ended ... =====" when Solasta quits (only then - reloads inside
    // one launch are the same session). The game time is noted every 2 seconds while a playthrough is open,
    // since at quit the game may already be back at the main menu with no clock. A crash writes no end
    // line (Pyrae will have Claude add one from the crash time).
    private static readonly Dictionary<string, string> _lastStamp = new();
    private static float _nextTrack;

    internal static void Track()
    {
        if (_file == null || UnityEngine.Time.realtimeSinceStartup < _nextTrack)
        {
            return;
        }

        _nextTrack = UnityEngine.Time.realtimeSinceStartup + 2f;

        if (DmTime.Clock != null && _sessionWritten.Contains(_file))
        {
            _lastStamp[_file] = DmTime.Stamp();
        }
    }

    internal static void OnQuit()
    {
        foreach (var file in _sessionWritten)
        {
            try
            {
                var stamp = file == _file && DmTime.Clock != null
                    ? DmTime.Stamp()
                    : _lastStamp.TryGetValue(file, out var s) ? s : "unknown";
                File.AppendAllText(file,
                    $"===== Session ended {DateTime.Now:ddd yyyy-MM-dd h:mm tt} (real date and time) - game time {stamp} ====={Environment.NewLine}",
                    new UTF8Encoding(false));
                Main.Log("Combat log: session ended line written");
            }
            catch (Exception ex)
            {
                DmErrors.Report("Combat log", "session ended line", ex);
            }
        }
    }

    private static void Fail(Exception ex)
    {
        _failed = true;   // don't retry every line
        DmErrors.Report("Combat log", "writing the file (stopped for this session)", ex);
    }

    // Finds (or makes) the current playthrough's file and where its timeline ends.
    private static void Open()
    {
        var file = FileForPlaythrough();

        if (file == _file)
        {
            return;
        }

        _file = file;
        _last = -1;

        if (File.Exists(file))
        {
            foreach (var line in File.ReadLines(file))
            {
                var s = LineSeconds(line);

                if (s >= 0)
                {
                    _last = s;
                }
            }
        }
        else
        {
            File.WriteAllText(file, $"Combat log - DM mod v{Main.ModEntry.Info.Version} - started {DateTime.Now:yyyy-MM-dd HH:mm:ss} (times in brackets are game time; one timeline - loading an earlier save removes the later lines){Environment.NewLine}", new UTF8Encoding(false));
        }

        Main.Log("Combat log file: " + file);
    }

    private static void WriteLine(string text)
    {
        Open();

        var now = NowSeconds();

        if (now >= 0 && _last >= 0 && now < _last)
        {
            Cut(now);
        }

        File.AppendAllText(_file, $"[{DmTime.Stamp()}] " + text + Environment.NewLine, new UTF8Encoding(false));
        _last = Math.Max(now, 0);
    }

    // v0.23.2 (Pyrae 11-27): save / load lines aren't part of the story - left out of the file.
    // The game's "Game saved / auto saved / quick saved" lines (GameConsole.GameSaved) carry a Load
    // button (click action LoadSavedGame); with a gamepad they have no button, so the text is checked too.
    private static string[] _saveTexts;

    private static bool IsSaveLine(GameConsoleEntry entry, string text)
    {
        if (entry.ClickAction == GameConsoleEntry.ConsoleClickAction.LoadSavedGame)
        {
            return true;
        }

        _saveTexts ??= new[] { "Feedback/&GameSavedLine", "Feedback/&GameAutoSavedLine", "Feedback/&GameQuickSavedLine" }
            .Select(k =>
            {
                try
                {
                    return Gui.Localize(k);
                }
                catch
                {
                    // Safe to ignore: without the text, a "game saved" line may show up in the file.
                    return null;
                }
            })
            .Where(t => !string.IsNullOrEmpty(t))
            .ToArray();

        return _saveTexts.Any(t => text.StartsWith(t, StringComparison.Ordinal));
    }

    // An earlier save was loaded: keep only what happened up to its game time.
    private static void Cut(long now)
    {
        var kept = new List<string>();
        var removed = 0;

        foreach (var line in File.ReadLines(_file))
        {
            var s = LineSeconds(line);

            if (s > now)
            {
                removed++;
            }
            else
            {
                kept.Add(line);
            }
        }

        File.WriteAllLines(_file, kept, new UTF8Encoding(false));
        Main.Log($"Combat log: earlier save loaded - removed {removed} later line(s)");
    }
}

[HarmonyPatch(typeof(GameRecordTable), nameof(GameRecordTable.AddEntry))]
internal static class DmCombatLogPatch
{
    private static void Postfix(GameRecordTable __instance, GameRecordEntry entry)
    {
        if (__instance is GameConsole && entry is GameConsoleEntry consoleEntry)
        {
            DmCombatLog.Write(consoleEntry);
        }
    }
}

// v0.23.3: the file and the "Session started" line as soon as a map is ready (see DmCombatLog.OnMapReady).
[HarmonyPatch(typeof(GameLocationManager), nameof(GameLocationManager.ReadyLocation))]
internal static class DmCombatLogMapReadyPatch
{
    private static void Postfix()
    {
        DmCombatLog.OnMapReady();
    }
}

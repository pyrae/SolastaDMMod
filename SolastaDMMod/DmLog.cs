using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// Copy of the game's combat log for the DM's second monitor (v0.19.0, Pyrae 2026-11-08). Reads the
// game's own log (Game.GameConsole - the same entries its log panel shows) and lays each line out
// the way the game does: the line's text with its {0} {1}... parameters (names, spells, rolls) in
// their own colours and highlight boxes. Hovering a parameter shows the game's hover text (roll
// details, advantage reasons) or, for a spell / item / monster / power, its title and description.
// Movable and resizable; sticks to the newest line unless scrolled up.
internal static class DmLog
{
    private const float TitleHeight = 22f;
    private const float Pad = 8f;
    private const string PrefKeyBase = "SolastaDMMod.Log.";
    private static readonly Vector2 MinSize = new(360f, 240f);

    private static Rect _rect = new(-1f, -1f, 900f, 1200f);
    private static string _loadedFor;
    private static bool _dragging, _resizing;
    private static Vector2 _dragOffset;
    private static Vector2 _scroll;
    private static bool _stick = true;

    private static GUIStyle _textStyle, _titleStyle;

    private sealed class Piece
    {
        internal Rect Rect;
        internal string Text;
        internal Color Color;
        internal Color? Background;
        internal string Tooltip;
    }

    private static readonly List<Piece> Pieces = new();
    private static float _contentHeight;
    private static int _builtCount = -1;
    private static float _builtWidth = -1f;
    private static GameRecordEntry _builtLast;
    private static float _rebuildAt;

    private static readonly AccessTools.FieldRef<GameConsoleEntry, string> BaseLine =
        AccessTools.FieldRefAccess<GameConsoleEntry, string>("baseLine");

    private static readonly AccessTools.FieldRef<GameConsoleEntry, ConsoleStyleDuplet.ParameterType> BaseType =
        AccessTools.FieldRefAccess<GameConsoleEntry, ConsoleStyleDuplet.ParameterType>("baseType");

    private static readonly Regex Tags = new("<[^>]*>", RegexOptions.Compiled);

    private static bool Visible => DmMonitor.UiOnMonitor;

    internal static bool IsMouseOver() => Visible && (_dragging || _resizing || _rect.Contains(DmMonitor.UiMouse));

    // --- Every frame: move / resize (DmOverlay.Update) --------------------------------------------

    internal static void Update()
    {
        if (!_dragging && !_resizing)
        {
            return;
        }

        if (!Input.GetMouseButton(0))
        {
            _dragging = false;
            _resizing = false;
            Save();
            return;
        }

        var mouse = DmMonitor.UiMouse;

        if (_dragging)
        {
            _rect.position = mouse - _dragOffset;
        }
        else
        {
            // Stops at the screen edge (the window never slides the other way; Pyrae, 2026-11-08).
            _rect.size = new Vector2(
                Mathf.Clamp(mouse.x - _rect.x + 6, MinSize.x, Mathf.Max(MinSize.x, DmMonitor.UiWidth - _rect.x)),
                Mathf.Clamp(mouse.y - _rect.y + 6, MinSize.y, Mathf.Max(MinSize.y, DmMonitor.UiHeight - _rect.y)));
        }

        KeepOnScreen();
    }

    // --- Drawing (inside DmMonitor.DrawUi) --------------------------------------------------------

    internal static void OnGUI()
    {
        if (!Visible)
        {
            return;
        }

        Load();
        EnsureStyles();
        KeepOnScreen();

        var e = Event.current;
        GUI.Box(_rect, string.Empty);
        GUI.Box(_rect, string.Empty);

        if (DmGrip.Pressed(e, _rect))
        {
            _resizing = true;   // v0.25.0: 48 px corner, checked first
        }

        var title = new Rect(_rect.x, _rect.y, _rect.width, TitleHeight);
        GUI.Label(title, "Combat log  (drag to move, corner to resize)", _titleStyle);

        if (e.type == EventType.MouseDown && e.button == 0 && title.Contains(e.mousePosition))
        {
            _dragging = true;
            _dragOffset = e.mousePosition - _rect.position;
            e.Use();
        }

        var view = new Rect(_rect.x + Pad, _rect.y + TitleHeight + 4, _rect.width - Pad * 2, _rect.height - TitleHeight - 28);
        var width = view.width - 20f; // room for the scrollbar

        Build(width);

        var content = new Rect(0, 0, width, Mathf.Max(_contentHeight, view.height));
        var maxScroll = Mathf.Max(0f, content.height - view.height);

        if (_stick)
        {
            _scroll.y = maxScroll;
        }

        // The mouse inside the visible list (rows scrolled out of view must not show hover text).
        var mouseInView = view.Contains(e.mousePosition);

        var before = _scroll.y;
        _scroll = GUI.BeginScrollView(view, _scroll, content, false, true);

        foreach (var piece in Pieces)
        {
            // Only what is visible.
            if (piece.Rect.yMax < _scroll.y - 4 || piece.Rect.y > _scroll.y + view.height + 4)
            {
                continue;
            }

            if (e.type == EventType.Repaint)
            {
                if (piece.Background.HasValue)
                {
                    var old = GUI.color;
                    GUI.color = piece.Background.Value;
                    GUI.DrawTexture(new Rect(piece.Rect.x - 2, piece.Rect.y + 1, piece.Rect.width + 4, piece.Rect.height - 2), Texture2D.whiteTexture);
                    GUI.color = old;
                }

                _textStyle.normal.textColor = piece.Color;
                _textStyle.Draw(piece.Rect, piece.Text, false, false, false, false);

                if (mouseInView && piece.Tooltip != null && piece.Rect.Contains(e.mousePosition))
                {
                    DmTooltip.Set(piece.Tooltip);
                }
            }
        }

        GUI.EndScrollView();

        // Scrolled up by hand: stop following; back at the bottom: follow again.
        if (!Mathf.Approximately(before, _scroll.y))
        {
            _stick = _scroll.y >= maxScroll - 2f;
        }

        // Wheel over the log scrolls it (and nothing else).
        if (e.type == EventType.ScrollWheel && _rect.Contains(e.mousePosition))
        {
            _scroll.y = Mathf.Clamp(_scroll.y + e.delta.y * 20f, 0f, maxScroll);
            _stick = _scroll.y >= maxScroll - 2f;
            e.Use();
        }

        // Newest-line button when scrolled up.
        if (!_stick && GUI.Button(new Rect(_rect.x + Pad, _rect.yMax - 24, 180, 20), "Jump to newest"))
        {
            _stick = true;
        }

        // Resize grip.
        DmGrip.Draw(_rect);

        // Clicks inside the log don't fall through.
        if (e.type == EventType.MouseDown && _rect.Contains(e.mousePosition))
        {
            e.Use();
        }
    }

    // --- Layout of the lines ------------------------------------------------------------------------

    private static void Build(float width)
    {
        var console = ServiceRepository.GetService<IGameService>()?.Game?.GameConsole;
        var entries = console?.Entries;

        if (entries == null)
        {
            Pieces.Clear();
            _contentHeight = 0f;
            return;
        }

        var last = entries.Count > 0 ? entries[entries.Count - 1] : null;

        // Rebuild when lines are added or removed, the width changes, or every second (an entry
        // can be refreshed in place).
        if (entries.Count == _builtCount && Mathf.Approximately(width, _builtWidth) && last == _builtLast && Time.unscaledTime < _rebuildAt)
        {
            return;
        }

        _builtCount = entries.Count;
        _builtWidth = width;
        _builtLast = last;
        _rebuildAt = Time.unscaledTime + 1f;

        Pieces.Clear();
        var table = console.RecordTableDefinition as ConsoleTableDefinition;
        var lineHeight = Mathf.Ceil(_textStyle.lineHeight) + 4f;
        var space = _textStyle.CalcSize(new GUIContent("a a")).x - _textStyle.CalcSize(new GUIContent("aa")).x;
        var y = 2f;

        foreach (var record in entries)
        {
            if (record is not GameConsoleEntry entry || table == null)
            {
                continue;
            }

            var indent = entry.Indent ? 24f : 0f;
            var x = indent;
            var baseStyle = table.GetStyle((int)BaseType(entry));
            string text;

            try
            {
                text = Gui.Localize(BaseLine(entry) ?? string.Empty);
            }
            catch
            {
                // Safe to ignore: only a translation is missing, and the untranslated text is shown instead.
                text = BaseLine(entry) ?? string.Empty;
            }

            foreach (var (word, newLine) in Words(text))
            {
                if (newLine && x > indent)
                {
                    x = indent;
                    y += lineHeight;
                }

                foreach (var (piece, parameter) in SplitParameters(word))
                {
                    string shown;
                    TextFragmentStyleDescription style;
                    string tooltip = null;

                    if (parameter >= 0 && parameter < entry.Parameters.Count)
                    {
                        var p = entry.Parameters[parameter];
                        shown = Clean(Localize(p.ContentValue));
                        style = table.GetStyle(p.ParameterType) ?? baseStyle;
                        tooltip = TooltipFor(p.TooltipClass, p.TooltipContent);
                    }
                    else
                    {
                        shown = Clean(piece);
                        style = baseStyle;
                    }

                    if (string.IsNullOrEmpty(shown))
                    {
                        continue;
                    }

                    var size = SizeOf(shown);

                    if (x > indent && x + size.x > width)
                    {
                        x = indent;
                        y += lineHeight;
                    }

                    Pieces.Add(new Piece
                    {
                        Rect = new Rect(x, y, size.x, lineHeight),
                        Text = shown,
                        Color = style != null ? Opaque(style.TextColor) : Color.white,
                        Background = style != null && style.HasBackground ? (Color?)style.BackgroundColor : null,
                        Tooltip = tooltip
                    });

                    x += size.x;
                }

                x += space;
            }

            y += lineHeight + 4f;
        }

        _contentHeight = y + 4f;
    }

    // The log is laid out again every second and on every new line; measuring a word is the slow
    // part, and the same words come back all the time, so sizes are remembered.
    private static readonly Dictionary<string, Vector2> Sizes = new();
    private static readonly GUIContent Measure = new();

    private static Vector2 SizeOf(string text)
    {
        if (Sizes.TryGetValue(text, out var size))
        {
            return size;
        }

        if (Sizes.Count > 20000)
        {
            Sizes.Clear();
        }

        Measure.text = text;
        size = _textStyle.CalcSize(Measure);
        Sizes[text] = size;
        return size;
    }

    // The game splits a line into words at spaces; a word starting with a line break starts a new line.
    private static IEnumerable<(string word, bool newLine)> Words(string text)
    {
        foreach (var raw in text.Replace("\r", string.Empty).Split(' '))
        {
            var parts = raw.Split('\n');

            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length > 0 || i > 0)
                {
                    yield return (parts[i], i > 0);
                }
            }
        }
    }

    // "{0}," -> ("{0}", 0), (",", -1). Parameters are one digit, as in the game.
    // One log line as plain text, parameters filled in (v0.23.0: the combat log file, DmCombatLog).
    internal static string PlainText(GameConsoleEntry entry)
    {
        string text;

        try
        {
            text = Gui.Localize(BaseLine(entry) ?? string.Empty);
        }
        catch
        {
            // Safe to ignore: only a translation is missing, and the untranslated text is shown instead.
            text = BaseLine(entry) ?? string.Empty;
        }

        var result = new System.Text.StringBuilder();

        foreach (var (piece, parameter) in SplitParameters(text))
        {
            result.Append(parameter >= 0 && parameter < entry.Parameters.Count
                ? Clean(Localize(entry.Parameters[parameter].ContentValue))
                : piece);
        }

        return Clean(result.ToString()).Replace("\n", " ").Replace('\n', ' ');
    }

    private static IEnumerable<(string piece, int parameter)> SplitParameters(string word)
    {
        var start = 0;

        while (start < word.Length)
        {
            var open = word.IndexOf('{', start);

            if (open < 0 || open + 2 >= word.Length || word[open + 2] != '}' || !char.IsDigit(word[open + 1]))
            {
                yield return (word.Substring(start), -1);
                yield break;
            }

            if (open > start)
            {
                yield return (word.Substring(start, open - start), -1);
            }

            yield return (word.Substring(open, 3), word[open + 1] - '0');
            start = open + 3;
        }
    }

    private static string Localize(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains("/&"))
        {
            return value ?? string.Empty;
        }

        try
        {
            return Gui.Localize(value);
        }
        catch
        {
            // Safe to ignore: only a translation is missing, and the untranslated text is shown instead.
            return value;
        }
    }

    // IMGUI can't show the game's text-mesh tags; keep the words.
    // Coins are icons from the game's own font (coloured symbols), which IMGUI can't draw: they
    // become pp / gp / ep / sp / cp (Pyrae, 2026-11-08).
    private static string Clean(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        text = Tags.Replace(text, string.Empty).Trim('\n');

        foreach (var pair in CoinSymbols())
        {
            text = text.Replace(pair.Key, pair.Value);
        }

        return text;
    }

    private static Dictionary<string, string> _coins;

    private static Dictionary<string, string> CoinSymbols()
    {
        if (_coins != null)
        {
            return _coins;
        }

        _coins = new Dictionary<string, string>();

        try
        {
            var names = new[] { "pp", "gp", "ep", "sp", "cp" };

            for (var i = 0; i < names.Length; i++)
            {
                var currency = DatabaseRepository.GetDatabase<CurrencyDefinition>()
                    .GetElement("Currency" + (EquipmentDefinitions.Currency)i, true);
                var symbol = currency?.GuiPresentation?.SymbolString;

                if (string.IsNullOrEmpty(symbol))
                {
                    continue;
                }

                symbol = Tags.Replace(symbol, string.Empty).Trim();

                if (symbol.Length > 0 && !_coins.ContainsKey(symbol))
                {
                    _coins[symbol] = names[i];
                }
            }

            Main.Log("Combat log copy: coin symbols " + string.Join(", ", _coins.Select(p => $"{p.Key}={p.Value}")));
        }
        catch (Exception ex)
        {
            DmErrors.Report("Combat log", "coin symbols", ex);
        }

        return _coins;
    }

    private static Color Opaque(Color c) => new(c.r, c.g, c.b, 1f);

    private static string TooltipFor(string tooltipClass, string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return null;
        }

        try
        {
            GuiPresentation gui = tooltipClass switch
            {
                "SpellDefinition" => DatabaseRepository.GetDatabase<SpellDefinition>().GetElement(content, true)?.GuiPresentation,
                "PowerDefinition" => DatabaseRepository.GetDatabase<FeatureDefinitionPower>().GetElement(content, true)?.GuiPresentation,
                "ItemDefinition" => DatabaseRepository.GetDatabase<ItemDefinition>().GetElement(content, true)?.GuiPresentation,
                "MonsterDefinition" => DatabaseRepository.GetDatabase<MonsterDefinition>().GetElement(content, true)?.GuiPresentation,
                _ => null
            };

            if (gui != null)
            {
                var title = Clean(Localize(gui.Title));
                var description = Clean(DmTooltip.Description(gui, 900));
                return string.IsNullOrEmpty(description) ? "<b>" + title + "</b>" : "<b>" + title + "</b>\n\n" + description;
            }

            if (!string.IsNullOrEmpty(tooltipClass))
            {
                return null;
            }

            var text = Clean(Localize(content)).Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (Exception ex)
        {
            DmErrors.Report("Combat log", "hover text", ex);
            return null;
        }
    }

    // --- Window -------------------------------------------------------------------------------------

    private static void KeepOnScreen()
    {
        var w = DmMonitor.UiWidth;
        var h = DmMonitor.UiHeight;

        if (_rect.x < 0)
        {
            // Default: a tall column on the right.
            _rect = new Rect(w * 0.62f + 10f, 20f, w * 0.38f - 30f, h - 40f);
        }

        _rect.width = Mathf.Clamp(_rect.width, MinSize.x, w);
        _rect.height = Mathf.Clamp(_rect.height, MinSize.y, h);
        _rect.x = Mathf.Clamp(_rect.x, 0f, w - _rect.width);
        _rect.y = Mathf.Clamp(_rect.y, 0f, h - _rect.height);
    }

    private static string PrefKey => PrefKeyBase + DmMonitor.PrefSuffix;

    private static void Load()
    {
        if (_loadedFor == PrefKey)
        {
            return;
        }

        _loadedFor = PrefKey;
        _rect = PlayerPrefs.HasKey(PrefKey + "w")
            ? new Rect(PlayerPrefs.GetFloat(PrefKey + "x"), PlayerPrefs.GetFloat(PrefKey + "y"), PlayerPrefs.GetFloat(PrefKey + "w"), PlayerPrefs.GetFloat(PrefKey + "h"))
            : new Rect(-1f, -1f, 900f, 1200f);
    }

    private static void Save()
    {
        PlayerPrefs.SetFloat(PrefKey + "x", _rect.x);
        PlayerPrefs.SetFloat(PrefKey + "y", _rect.y);
        PlayerPrefs.SetFloat(PrefKey + "w", _rect.width);
        PlayerPrefs.SetFloat(PrefKey + "h", _rect.height);
        PlayerPrefs.Save();
    }

    private static void EnsureStyles()
    {
        if (_textStyle != null)
        {
            return;
        }

        _textStyle = new GUIStyle(GUI.skin.label) { fontSize = 18, richText = false, wordWrap = false, padding = new RectOffset(0, 0, 2, 2) };
        _titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, alignment = TextAnchor.MiddleCenter };
    }
}

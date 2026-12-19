using System.Globalization;
using System.Text;
using FluentDL.Core.Sources;

namespace FluentDL.Cli.Output;

/// <summary>
/// Conditional 16-color ANSI SGR styling that adapts cleanly to light and dark terminal themes
/// and becomes a zero-allocation pass-through when color is disabled.
/// </summary>
internal readonly struct AnsiStyle(bool useColor)
{
    public bool UseColor { get; } = useColor;

    public string Bold(string text) => Wrap("1", text);
    public string Dim(string text) => Wrap("2", text);
    public string Red(string text) => Wrap("31", text);
    public string Green(string text) => Wrap("32", text);
    public string Yellow(string text) => Wrap("33", text);
    public string Blue(string text) => Wrap("34", text);
    public string Cyan(string text) => Wrap("36", text);
    public string BoldCyan(string text) => Wrap("1;36", text);
    public string BoldGreen(string text) => Wrap("1;32", text);
    public string BoldYellow(string text) => Wrap("1;33", text);
    public string BoldRed(string text) => Wrap("1;31", text);

    private string Wrap(string code, string text) =>
        UseColor && text.Length > 0 ? $"\x1b[{code}m{text}\x1b[0m" : text;
}

/// <summary>
/// Terminal-safe text sanitization, East-Asian/Unicode display width measurement, truncation, and value formatting.
/// </summary>
internal static class TerminalText
{
    /// <summary>
    /// Removes ANSI escape sequences and C0/C1 control characters from untrusted catalog metadata or messages
    /// so remote track/playlist strings cannot inject terminal escape codes or break single-line table rows.
    /// </summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        var lastWasSpace = false;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];

            // Strip CSI / OSC / 2-byte ESC sequences completely.
            if (ch == '\x1b')
            {
                i = SkipEscapeSequence(text, i);
                continue;
            }

            if (ch is '\r' or '\n' or '\t')
            {
                if (!lastWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
                continue;
            }

            if (ch < 0x20 || ch == 0x7F || (ch >= 0x80 && ch <= 0x9F))
                continue;

            sb.Append(ch);
            lastWasSpace = ch == ' ';
        }

        return sb.ToString().Trim();
    }

    private static int SkipEscapeSequence(string text, int escIndex)
    {
        var next = escIndex + 1;
        if (next >= text.Length)
            return escIndex;

        var lead = text[next];
        if (lead == '[')
        {
            // CSI: ESC [ params intermediate final (0x40..0x7E)
            for (var i = next + 1; i < text.Length; i++)
            {
                var c = text[i];
                if (c >= 0x40 && c <= 0x7E)
                    return i;
            }
            return text.Length - 1;
        }

        if (lead == ']')
        {
            // OSC: ESC ] ... (BEL or ESC \)
            for (var i = next + 1; i < text.Length; i++)
            {
                if (text[i] == '\x07')
                    return i;
                if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '\\')
                    return i + 1;
            }
            return text.Length - 1;
        }

        return next;
    }

    /// <summary>Measures visible terminal column width of a sanitized string (ignoring ANSI SGR codes).</summary>
    public static int DisplayWidth(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var width = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\x1b')
            {
                i = SkipEscapeSequence(text, i) + 1;
                continue;
            }

            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var charsConsumed) == System.Buffers.OperationStatus.Done)
            {
                width += RuneCellWidth(rune);
                i += charsConsumed;
            }
            else
            {
                width += 1;
                i += 1;
            }
        }

        return width;
    }

    /// <summary>Truncates a plain (non-ANSI) string to fit within <paramref name="maxCells"/> visual columns.</summary>
    public static string Truncate(string? text, int maxCells)
    {
        if (maxCells <= 0)
            return string.Empty;

        var clean = Sanitize(text);
        if (DisplayWidth(clean) <= maxCells)
            return clean;

        if (maxCells == 1)
            return "…";

        var limit = maxCells - 1;
        var sb = new StringBuilder(clean.Length);
        var current = 0;
        foreach (var rune in clean.EnumerateRunes())
        {
            var w = RuneCellWidth(rune);
            if (current + w > limit)
                break;

            sb.Append(rune);
            current += w;
        }

        return sb.ToString().TrimEnd() + "…";
    }

    public static string PadRightCells(string text, int targetCells)
    {
        var visible = DisplayWidth(text);
        return visible >= targetCells ? text : text + new string(' ', targetCells - visible);
    }

    public static string PadLeftCells(string text, int targetCells)
    {
        var visible = DisplayWidth(text);
        return visible >= targetCells ? text : new string(' ', targetCells - visible) + text;
    }

    public static string FormatDuration(int? durationMs)
    {
        if (durationMs is null or <= 0)
            return "-";

        var totalSeconds = (int)Math.Round(durationMs.Value / 1000.0, MidpointRounding.AwayFromZero);
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;

        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:D2}:{seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes}:{seconds:D2}");
    }

    public static string FormatDurationDelta(int? deltaMs)
    {
        if (deltaMs is null)
            return "-";

        var value = deltaMs.Value;
        if (value == 0)
            return "0ms";

        if (Math.Abs(value) < 1000)
            return string.Create(CultureInfo.InvariantCulture, $"{(value > 0 ? "+" : "")}{value}ms");

        var seconds = value / 1000.0;
        return string.Create(CultureInfo.InvariantCulture, $"{(seconds > 0 ? "+" : "")}{seconds:0.0}s");
    }

    public static string FormatSourceName(string? source) => (source?.Trim().ToLowerInvariant()) switch
    {
        SourceIds.Qobuz => "Qobuz",
        SourceIds.Tidal => "TIDAL",
        SourceIds.Deezer => "Deezer",
        SourceIds.Spotify => "Spotify",
        SourceIds.YouTube => "YouTube",
        null or "" => "Unknown",
        var other => char.ToUpperInvariant(other[0]) + other[1..],
    };

    private static int RuneCellWidth(Rune rune)
    {
        var cp = rune.Value;
        if (cp == 0 || cp < 0x20 || (cp >= 0x7F && cp < 0xA0))
            return 0;

        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            return 0;

        if (IsWideCodePoint(cp))
            return 2;

        return 1;
    }

    private static bool IsWideCodePoint(int cp) =>
        (cp >= 0x1100 && cp <= 0x115F) // Hangul Jamo
        || cp == 0x2329 || cp == 0x232A
        || (cp >= 0x2E80 && cp <= 0x303E) // CJK Radicals & Punctuation
        || (cp >= 0x3040 && cp <= 0x33FF) // Hiragana, Katakana, Bopomofo, Hangul Compat, CJK Compat
        || (cp >= 0x3400 && cp <= 0x4DBF) // CJK Extension A
        || (cp >= 0x4E00 && cp <= 0xA4CF) // CJK Unified Ideographs & Yi
        || (cp >= 0xA960 && cp <= 0xA97F) // Hangul Jamo Extended-A
        || (cp >= 0xAC00 && cp <= 0xD7A3) // Hangul Syllables
        || (cp >= 0xF900 && cp <= 0xFAFF) // CJK Compatibility Ideographs
        || (cp >= 0xFE10 && cp <= 0xFE19)
        || (cp >= 0xFE30 && cp <= 0xFE6F) // CJK Compatibility Forms
        || (cp >= 0xFF01 && cp <= 0xFF60) // Fullwidth Forms
        || (cp >= 0xFFE0 && cp <= 0xFFE6)
        || (cp >= 0x1F300 && cp <= 0x1FAFF) // Emoji & Pictographs
        || (cp >= 0x20000 && cp <= 0x3FFFD); // CJK Extensions B-I
}

internal sealed record TableColumn(
    string Header,
    int MinWidth,
    int MaxWidth,
    int ShrinkWeight = 0,
    bool AlignRight = false);

internal readonly record struct TableCell(string PlainText, Func<string, string>? Styler = null);

/// <summary>
/// Renders compact, borderless terminal tables that shrink flexible text columns to fit terminal width
/// without wrapping lines or misaligning wide CJK characters.
/// </summary>
internal static class TerminalTable
{
    public static void Write(
        TextWriter output,
        IReadOnlyList<TableColumn> columns,
        IReadOnlyList<IReadOnlyList<TableCell>> rows,
        AnsiStyle style,
        int maxWidth,
        int indent = 2)
    {
        if (columns.Count == 0)
            return;

        const int gap = 2;
        var colCount = columns.Count;
        var widths = new int[colCount];

        // Start from natural content widths clamped to [MinWidth, MaxWidth].
        for (var c = 0; c < colCount; c++)
        {
            var natural = TerminalText.DisplayWidth(columns[c].Header);
            foreach (var row in rows)
            {
                if (c < row.Count)
                    natural = Math.Max(natural, TerminalText.DisplayWidth(TerminalText.Sanitize(row[c].PlainText)));
            }
            widths[c] = Math.Clamp(natural, columns[c].MinWidth, columns[c].MaxWidth);
        }

        // Fit within maxWidth by trimming shrinkable columns (higher ShrinkWeight trims first, down to MinWidth).
        var budget = Math.Max(20, maxWidth - indent - gap * (colCount - 1));
        var total = widths.Sum();
        if (total > budget)
        {
            var excess = total - budget;
            var shrinkCols = Enumerable.Range(0, colCount)
                .Where(c => columns[c].ShrinkWeight > 0 && widths[c] > columns[c].MinWidth)
                .ToList();

            while (excess > 0 && shrinkCols.Count > 0)
            {
                var weightSum = shrinkCols.Sum(c => columns[c].ShrinkWeight);
                var trimmedAny = false;
                foreach (var c in shrinkCols.OrderByDescending(c => columns[c].ShrinkWeight).ToList())
                {
                    if (excess <= 0)
                        break;

                    var room = widths[c] - columns[c].MinWidth;
                    if (room <= 0)
                    {
                        shrinkCols.Remove(c);
                        continue;
                    }

                    var share = Math.Max(1, (int)Math.Ceiling(excess * (double)columns[c].ShrinkWeight / weightSum));
                    var cut = Math.Min(room, Math.Min(excess, share));
                    widths[c] -= cut;
                    excess -= cut;
                    trimmedAny = true;

                    if (widths[c] <= columns[c].MinWidth)
                        shrinkCols.Remove(c);
                }

                if (!trimmedAny)
                    break;
            }
        }

        var prefix = indent > 0 ? new string(' ', indent) : string.Empty;
        var spacer = new string(' ', gap);

        // Header
        var headerSb = new StringBuilder(prefix);
        var ruleSb = new StringBuilder(prefix);
        for (var c = 0; c < colCount; c++)
        {
            if (c > 0)
            {
                headerSb.Append(spacer);
                ruleSb.Append(spacer);
            }

            var headerText = TerminalText.Truncate(columns[c].Header, widths[c]);
            var paddedHeader = columns[c].AlignRight
                ? TerminalText.PadLeftCells(headerText, widths[c])
                : TerminalText.PadRightCells(headerText, widths[c]);
            headerSb.Append(style.Dim(paddedHeader));
            ruleSb.Append(style.Dim(new string('─', widths[c])));
        }
        output.WriteLine(headerSb.ToString().TrimEnd());
        output.WriteLine(ruleSb.ToString().TrimEnd());

        // Data rows
        foreach (var row in rows)
        {
            var rowSb = new StringBuilder(prefix);
            for (var c = 0; c < colCount; c++)
            {
                if (c > 0)
                    rowSb.Append(spacer);

                var cell = c < row.Count ? row[c] : default;
                var truncated = TerminalText.Truncate(cell.PlainText, widths[c]);
                var styled = cell.Styler is not null ? cell.Styler(truncated) : truncated;

                // Last left-aligned column does not need trailing whitespace padding.
                if (c == colCount - 1 && !columns[c].AlignRight)
                {
                    rowSb.Append(styled);
                }
                else
                {
                    rowSb.Append(columns[c].AlignRight
                        ? TerminalText.PadLeftCells(styled, widths[c])
                        : TerminalText.PadRightCells(styled, widths[c]));
                }
            }
            output.WriteLine(rowSb.ToString().TrimEnd());
        }
    }
}

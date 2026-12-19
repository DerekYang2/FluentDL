using System.Globalization;
using System.Text;
using FluentDL.Cli.Protocol;

namespace FluentDL.Cli.Output;

/// <summary>
/// Renders <see cref="ProtocolEvent"/> download updates for interactive terminals and <c>--pretty</c> output.
/// On an interactive ANSI TTY, progress updates redraw a single transient line in place and clear cleanly before
/// any permanent track outcome or stderr diagnostic line is written.
/// </summary>
internal sealed class PrettyDownloadSink : IProtocolEventSink
{
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly CliOutputContext _context;
    private readonly AnsiStyle _style;
    private readonly object _gate = new();
    private readonly Dictionary<long, (int Position, string Label)> _items = new();

    private int _totalItems;
    private bool _hasTransientLine;
    private string? _lastTransientLine;
    private int _succeeded;
    private int _skipped;
    private int _failed;

    public PrettyDownloadSink(TextWriter stdout, TextWriter stderr, CliOutputContext context)
    {
        _stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
        _stderr = stderr ?? throw new ArgumentNullException(nameof(stderr));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _style = new AnsiStyle(context.UseColor);
    }

    /// <summary>
    /// Wraps <paramref name="inner"/> so writes clear any active in-place progress line on stdout
    /// under the same lock, preventing interleaved terminal output.
    /// </summary>
    public TextWriter WrapDiagnostics(TextWriter inner) => new CoordinatedDiagnosticsWriter(this, inner);

    public void SetBatchItems(IReadOnlyList<DownloadTrackItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        lock (_gate)
        {
            _items.Clear();
            _totalItems = items.Count;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                _items[item.Id] = (i + 1, FormatItemLabel(item));
            }
        }
    }

    public void OnEvent(ProtocolEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        lock (_gate)
        {
            switch (evt.Type)
            {
                case "status":
                    ClearTransientLineLocked();
                    if (!string.IsNullOrWhiteSpace(evt.Message))
                    {
                        _stdout.WriteLine($"{_style.Cyan("•")} {TerminalText.Sanitize(evt.Message)}");
                        _stdout.Flush();
                    }
                    break;

                case "progress":
                    RenderProgressLocked(evt);
                    break;

                case "done":
                    RenderDoneLocked(evt);
                    break;

                case "error":
                    RenderErrorLocked(evt);
                    break;
            }
        }
    }

    public void WriteSummary(bool dryRun)
    {
        lock (_gate)
        {
            ClearTransientLineLocked();
            var totalHandled = _succeeded + _skipped + _failed;
            if (totalHandled == 0)
                return;

            var actionLabel = dryRun ? "matched" : "downloaded";
            var parts = new List<string>
            {
                _succeeded > 0
                    ? _style.Green($"{_succeeded} {actionLabel}")
                    : _style.Dim($"0 {actionLabel}"),
            };
            if (_skipped > 0)
                parts.Add(_style.Dim($"{_skipped} skipped"));
            if (_failed > 0)
                parts.Add(_style.Red($"{_failed} failed"));

            var heading = dryRun ? _style.Bold("Dry run:") : _style.Bold("Done:");
            _stdout.WriteLine();
            _stdout.WriteLine($"{heading} {string.Join(", ", parts)}");
            _stdout.Flush();
        }
    }

    public void ClearTransientLine()
    {
        lock (_gate)
            ClearTransientLineLocked();
    }

    private void RenderProgressLocked(ProtocolEvent evt)
    {
        if (!_context.UseLiveProgress)
            return;

        var counter = FormatCounterLocked(evt.Id);
        var pct = evt.Percent.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{evt.Percent.Value,3}%")
            : "   ";
        var status = TerminalText.Sanitize(evt.Status);
        var label = ResolveLabelLocked(evt.Id);

        var plain = string.IsNullOrEmpty(label)
            ? $"  {counter} {pct}  {status}"
            : $"  {counter} {pct}  {status}  {label}";

        // Strictly stay under terminal width so '\r' always returns to the start of the same line.
        var maxCells = Math.Max(20, _context.Width - 1);
        var truncated = TerminalText.Truncate(plain, maxCells);
        if (string.Equals(truncated, _lastTransientLine, StringComparison.Ordinal))
            return;

        _lastTransientLine = truncated;
        _hasTransientLine = true;
        _stdout.Write($"\r\x1b[2K{_style.Dim(truncated)}");
        _stdout.Flush();
    }

    private void RenderDoneLocked(ProtocolEvent evt)
    {
        ClearTransientLineLocked();

        var tone = evt.Tone?.Trim().ToLowerInvariant();
        if (tone == "muted")
            _skipped++;
        else
            _succeeded++;

        var icon = tone switch
        {
            "warning" => _style.Yellow("~"),
            "muted" => _style.Dim("·"),
            _ => _style.Green("✓"),
        };

        var counter = FormatCounterLocked(evt.Id);
        var label = ResolveLabelLocked(evt.Id);
        var status = TerminalText.Sanitize(evt.Status);

        var header = new StringBuilder("  ");
        header.Append(icon).Append(' ');
        if (!string.IsNullOrEmpty(counter))
            header.Append(_style.Dim(counter)).Append(' ');

        if (!string.IsNullOrEmpty(label))
        {
            header.Append(tone == "muted" ? _style.Dim(label) : label);
            if (!string.IsNullOrEmpty(status))
                header.Append(' ').Append(_style.Dim("·")).Append(' ').Append(StyleStatus(status, tone));
        }
        else if (!string.IsNullOrEmpty(status))
        {
            header.Append(StyleStatus(status, tone));
        }

        if (!string.IsNullOrWhiteSpace(evt.Path))
        {
            var cleanPath = TerminalText.Sanitize(evt.Path);
            var inline = $" → {cleanPath}";
            if (TerminalText.DisplayWidth(header.ToString()) + TerminalText.DisplayWidth(inline) <= _context.Width)
            {
                header.Append(_style.Dim(inline));
                _stdout.WriteLine(header.ToString());
            }
            else
            {
                _stdout.WriteLine(header.ToString());
                _stdout.WriteLine($"      {_style.Dim($"→ {cleanPath}")}");
            }
        }
        else
        {
            _stdout.WriteLine(header.ToString());
        }

        _stdout.Flush();
    }

    private void RenderErrorLocked(ProtocolEvent evt)
    {
        ClearTransientLineLocked();

        var message = TerminalText.Sanitize(evt.Message);
        if (evt.Id is null)
        {
            _stderr.WriteLine($"{_style.BoldRed("Error:")} {message}");
            _stderr.Flush();
            return;
        }

        _failed++;
        var counter = FormatCounterLocked(evt.Id);
        var label = ResolveLabelLocked(evt.Id);

        var sb = new StringBuilder("  ");
        sb.Append(_style.Red("✕")).Append(' ');
        if (!string.IsNullOrEmpty(counter))
            sb.Append(_style.Dim(counter)).Append(' ');
        if (!string.IsNullOrEmpty(label))
            sb.Append(label).Append(' ').Append(_style.Dim("·")).Append(' ');
        sb.Append(_style.Red(message));

        _stdout.WriteLine(sb.ToString());
        _stdout.Flush();
    }

    private string StyleStatus(string status, string? tone) => tone switch
    {
        "warning" => _style.Yellow(status),
        "muted" => _style.Dim(status),
        _ => _style.Green(status),
    };

    private string FormatCounterLocked(long? id)
    {
        if (id is null || _totalItems <= 0)
            return string.Empty;

        if (_items.TryGetValue(id.Value, out var entry))
            return string.Create(CultureInfo.InvariantCulture, $"[{entry.Position}/{_totalItems}]");

        return string.Empty;
    }

    private string ResolveLabelLocked(long? id)
    {
        if (id is null)
            return string.Empty;

        return _items.TryGetValue(id.Value, out var entry)
            ? entry.Label
            : string.Create(CultureInfo.InvariantCulture, $"#{id.Value}");
    }

    private static string FormatItemLabel(DownloadTrackItem item)
    {
        var title = TerminalText.Sanitize(item.Title);
        var artists = item.Artists
            .Select(TerminalText.Sanitize)
            .Where(a => !string.IsNullOrEmpty(a))
            .ToArray();

        if (!string.IsNullOrEmpty(title) && artists.Length > 0)
            return $"{title} - {string.Join(", ", artists)}";
        if (!string.IsNullOrEmpty(title))
            return title;
        if (!string.IsNullOrWhiteSpace(item.Isrc))
            return $"ISRC {TerminalText.Sanitize(item.Isrc)}";
        return string.Create(CultureInfo.InvariantCulture, $"Track #{item.Id}");
    }

    private void ClearTransientLineLocked()
    {
        if (!_hasTransientLine)
            return;

        _stdout.Write("\r\x1b[2K");
        _stdout.Flush();
        _hasTransientLine = false;
        _lastTransientLine = null;
    }

    private sealed class CoordinatedDiagnosticsWriter(PrettyDownloadSink owner, TextWriter inner) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;

        public override void Write(char value)
        {
            lock (owner._gate)
            {
                owner.ClearTransientLineLocked();
                inner.Write(value);
            }
        }

        public override void Write(string? value)
        {
            lock (owner._gate)
            {
                owner.ClearTransientLineLocked();
                inner.Write(value);
            }
        }

        public override void WriteLine(string? value)
        {
            lock (owner._gate)
            {
                owner.ClearTransientLineLocked();
                inner.WriteLine(value);
            }
        }

        public override void Flush()
        {
            lock (owner._gate)
                inner.Flush();
        }
    }
}

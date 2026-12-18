using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentDL.Cli.Protocol;

/// <summary>Optional sink for rendering <see cref="ProtocolEvent"/> instances in non-JSONL modes.</summary>
public interface IProtocolEventSink
{
    void OnEvent(ProtocolEvent evt);
    void SetBatchItems(IReadOnlyList<DownloadTrackItem> items) { }
    void WriteSummary(bool dryRun) { }
    void ClearTransientLine() { }
}

/// <summary>
/// Thread-safe event writer for batch download progress events on stdout.
/// By default writes one compact JSON object per line and flushes immediately; when constructed with an
/// <see cref="IProtocolEventSink"/>, delegates rendering (for example interactive TTY pretty output).
/// </summary>
public sealed class ProtocolWriter
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly TextWriter? _output;
    private readonly IProtocolEventSink? _sink;
    private readonly object _gate = new();

    public bool IsPretty => _sink is not null;

    public ProtocolWriter(TextWriter output)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
    }

    public ProtocolWriter(IProtocolEventSink sink)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
    }

    public void SetBatchItems(IReadOnlyList<DownloadTrackItem> items) =>
        _sink?.SetBatchItems(items);

    public void WriteSummary(bool dryRun) =>
        _sink?.WriteSummary(dryRun);

    public void ClearTransientLine() =>
        _sink?.ClearTransientLine();

    public void Status(string message) =>
        Write(new ProtocolEvent
        {
            Type = "status",
            Message = message,
        });

    public void Progress(long id, string status, int? percent = null, string? tone = null) =>
        Write(new ProtocolEvent
        {
            Type = "progress",
            Id = id,
            Status = status,
            Percent = percent.HasValue ? Math.Clamp(percent.Value, 0, 100) : null,
            Tone = tone,
        });

    public void Done(long id, string status, string? path, bool? remove = null, string? tone = null) =>
        Write(new ProtocolEvent
        {
            Type = "done",
            Id = id,
            Status = status,
            Path = string.IsNullOrWhiteSpace(path) ? null : path,
            Remove = remove,
            Tone = tone,
        });

    public void Error(long id, string message, string? tone = null) =>
        Write(new ProtocolEvent
        {
            Type = "error",
            Id = id,
            Message = message,
            Tone = tone,
        });

    public void RunError(string message) =>
        Write(new ProtocolEvent
        {
            Type = "error",
            Message = message,
        });

    public void Write(ProtocolEvent evt)
    {
        if (_sink is not null)
        {
            _sink.OnEvent(evt);
            return;
        }

        var line = JsonSerializer.Serialize(evt, WriteOptions);
        lock (_gate)
        {
            _output!.WriteLine(line);
            _output.Flush();
        }
    }
}

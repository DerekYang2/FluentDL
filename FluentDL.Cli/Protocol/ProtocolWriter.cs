using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentDL.Cli.Protocol;

/// <summary>
/// Thread-safe JSONL writer for Hydrate Player's Wishlist External Actions stdout protocol.
/// Writes one compact JSON object per line and flushes immediately.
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

    private readonly TextWriter _output;
    private readonly object _gate = new();

    public ProtocolWriter(TextWriter output)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
    }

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
        var line = JsonSerializer.Serialize(evt, WriteOptions);
        lock (_gate)
        {
            _output.WriteLine(line);
            _output.Flush();
        }
    }
}

namespace FluentDL.Cli.Audio;

public sealed record AudioMetadata(
    string Codec,
    int BitrateKbps,
    int BitDepth,
    int SampleRate);

/// <summary>
/// Reads audio codec, bitrate, bit depth, and sample rate via <see cref="TagLib.File.Create(string)"/> with
/// best-effort fallbacks for formats TagLibSharp cannot inspect (such as WebM/Opus).
/// </summary>
public static class AudioMetadataReader
{
    public static AudioMetadata Read(string filePath, string? codecHint = null, int? fallbackDurationMs = null)
    {
        var ext = Path.GetExtension(filePath);
        var bitrateKbps = 0;
        var bitDepth = 0;
        var sampleRate = 0;
        string? tagLibDescription = null;
        double tagLibDurationSeconds = 0;

        try
        {
            using var tfile = TagLib.File.Create(filePath);
            if (tfile.Properties is { } props)
            {
                if (props.AudioBitrate > 0)
                    bitrateKbps = props.AudioBitrate;
                if (props.BitsPerSample > 0)
                    bitDepth = props.BitsPerSample;
                if (props.AudioSampleRate > 0)
                    sampleRate = props.AudioSampleRate;
                if (props.Duration.TotalSeconds > 0)
                    tagLibDurationSeconds = props.Duration.TotalSeconds;

                tagLibDescription = props.Description;
                if (string.IsNullOrWhiteSpace(tagLibDescription) && props.Codecs is not null)
                {
                    var codecNames = props.Codecs
                        .Where(c => c is TagLib.IAudioCodec && !string.IsNullOrWhiteSpace(c.Description))
                        .Select(c => c.Description);
                    tagLibDescription = string.Join(" ", codecNames);
                }
            }
        }
        catch
        {
            // Best-effort fallback below (TagLibSharp does not support every container such as WebM).
        }

        var codec = NormalizeCodec(ext, codecHint, tagLibDescription, bitDepth);

        if (sampleRate == 0 && string.Equals(codec, "Opus", StringComparison.OrdinalIgnoreCase))
            sampleRate = 48_000;

        if (bitrateKbps == 0)
        {
            var durationSeconds = tagLibDurationSeconds > 0
                ? tagLibDurationSeconds
                : fallbackDurationMs is > 0 ? fallbackDurationMs.Value / 1000.0 : 0;

            if (durationSeconds > 0)
            {
                try
                {
                    var length = new FileInfo(filePath).Length;
                    if (length > 0)
                        bitrateKbps = Math.Max(1, (int)Math.Round((length * 8.0) / durationSeconds / 1000.0));
                }
                catch
                {
                    // Ignore file info errors.
                }
            }
        }

        return new AudioMetadata(codec, bitrateKbps, bitDepth, sampleRate);
    }

    internal static string NormalizeCodec(string? extension, string? codecHint, string? tagLibDescription, int bitDepth = 0)
    {
        var ext = (extension ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        var hint = CleanHint(codecHint);
        var desc = tagLibDescription ?? string.Empty;

        if (ext == "flac" || desc.Contains("FLAC", StringComparison.OrdinalIgnoreCase) || hint.Equals("flac", StringComparison.OrdinalIgnoreCase))
            return "FLAC";

        if (ext == "alac" || desc.Contains("ALAC", StringComparison.OrdinalIgnoreCase) || desc.Contains("Apple Lossless", StringComparison.OrdinalIgnoreCase) || hint.Equals("alac", StringComparison.OrdinalIgnoreCase))
            return "ALAC";

        if (ext is "aiff" or "aif" || desc.Contains("AIFF", StringComparison.OrdinalIgnoreCase))
            return "AIFF";

        if (ext == "wav" || desc.Contains("PCM", StringComparison.OrdinalIgnoreCase))
            return "WAV";

        if (hint.StartsWith("opus", StringComparison.OrdinalIgnoreCase)
            || ext == "opus"
            || desc.Contains("Opus", StringComparison.OrdinalIgnoreCase))
        {
            return "Opus";
        }

        if (hint.StartsWith("vorbis", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Vorbis", StringComparison.OrdinalIgnoreCase))
        {
            return "Vorbis";
        }

        if (hint.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase)
            || hint.Equals("aac", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("AAC", StringComparison.OrdinalIgnoreCase)
            || ext == "aac")
        {
            return "AAC";
        }

        if (ext == "m4a" || ext == "mp4")
            return bitDepth > 0 && desc.Contains("Lossless", StringComparison.OrdinalIgnoreCase) ? "ALAC" : "AAC";

        if (ext == "mp3" || desc.Contains("MP3", StringComparison.OrdinalIgnoreCase) || desc.Contains("MPEG", StringComparison.OrdinalIgnoreCase))
            return "MP3";

        if (ext == "webm")
            return "Opus";

        if (ext is "ogg" or "oga")
            return "OGG";

        if (!string.IsNullOrEmpty(hint))
            return hint.ToUpperInvariant();

        return string.IsNullOrEmpty(ext) ? "Unknown" : ext.ToUpperInvariant();
    }

    private static string CleanHint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "NA", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return trimmed;
    }
}

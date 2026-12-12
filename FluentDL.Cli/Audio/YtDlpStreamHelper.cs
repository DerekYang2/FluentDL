using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FluentDL.Cli.Protocol;

namespace FluentDL.Cli.Audio;

public sealed record YtDlpPreviewResult(string Url, string ContentType);

public sealed record YtDlpDownloadResult(
    string FilePath,
    string Codec,
    int BitrateKbps,
    int BitDepth,
    int SampleRate,
    string? VideoId);

public sealed record YtDlpUpdateResult(
    bool Updated,
    bool AlreadyLatest,
    string? Path,
    string? Version,
    string Output,
    string? Error = null)
{
    public bool Succeeded => Error is null && (Updated || AlreadyLatest);
}

public interface IYtDlpStreamClient
{
    bool IsAvailable { get; }
    Task<YtDlpPreviewResult?> ResolvePreviewUrlAsync(StreamRequest request, CancellationToken ct);
    Task<YtDlpDownloadResult?> DownloadToStagingAsync(StreamRequest request, string stagingDirectory, CancellationToken ct);
}

/// <summary>
/// Resolves <c>yt-dlp</c> (<c>yt-dlp.exe</c> on Windows), extracts preview stream URLs, downloads YouTube audio directly into a
/// caller-owned staging directory, and updates yt-dlp with safe argument handling and process-tree cleanup.
/// </summary>
public sealed partial class YtDlpStreamHelper : IYtDlpStreamClient
{
    public const string WebmPreferredFormat = "bestaudio[acodec=opus]/bestaudio[acodec^=opus]/bestaudio[acodec^=mp4a]";
    public const string Mp4PreferredFormat = "bestaudio[acodec^=mp4a]";
    public const string PreviewWebmPreferredFormat = "bestaudio[protocol=https][acodec=opus]/bestaudio[protocol=https][acodec^=opus]/bestaudio[protocol=https][acodec^=mp4a]";
    public const string PreviewMp4PreferredFormat = "bestaudio[protocol=https][acodec^=mp4a]";

    public const int PreviewDurationToleranceSeconds = 10;
    public const int SmartShuffleDurationToleranceSeconds = 6;
    internal const int MaxDownloadsReachedExitCode = 101;
    private const int MaxCapturedOutputBytes = 1024 * 1024;

    public static readonly TimeSpan DefaultPreviewTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultDownloadTimeout = TimeSpan.FromSeconds(35);
    public static readonly TimeSpan DefaultUpdateTimeout = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(1);

    private readonly string? _executablePath;
    private readonly string? _ffmpegDirectory;
    private readonly TextWriter _diagnostics;
    private readonly TimeSpan _previewTimeout;
    private readonly TimeSpan _downloadTimeout;

    public YtDlpStreamHelper(
        string? executablePath,
        string? ffmpegDirectory = null,
        TextWriter? diagnostics = null,
        TimeSpan? previewTimeout = null,
        TimeSpan? downloadTimeout = null)
    {
        _executablePath = string.IsNullOrWhiteSpace(executablePath) ? null : executablePath;
        _ffmpegDirectory = string.IsNullOrWhiteSpace(ffmpegDirectory) ? null : ffmpegDirectory;
        _diagnostics = diagnostics ?? TextWriter.Null;
        _previewTimeout = previewTimeout ?? DefaultPreviewTimeout;
        _downloadTimeout = downloadTimeout ?? DefaultDownloadTimeout;
    }

    public bool IsAvailable => !string.IsNullOrWhiteSpace(_executablePath) && File.Exists(_executablePath);
    public string? ExecutablePath => _executablePath;

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{11}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VideoIdRegex();

    public static string? LocateYtDlpExecutable(
        string? explicitPath = null,
        string? configuredSettingPath = null) =>
        LocateYtDlpExecutable(
            explicitPath,
            configuredSettingPath,
            AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable("PATH"));

    public static string ExecutableName => OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp";

    /// <summary>
    /// Resolves yt-dlp from the explicit <c>--ytdlp</c> path (strictly), then the configured setting, the bundled
    /// <c>Assets/yt-dlp</c> folder, the executable folder, and finally every fully qualified PATH entry.
    /// </summary>
    internal static string? LocateYtDlpExecutable(
        string? explicitPath,
        string? configuredSettingPath,
        string? baseDirectory,
        string? pathEnv,
        string? executableName = null)
    {
        var exe = executableName ?? ExecutableName;

        // When the caller explicitly pins --ytdlp <path>, honor that override strictly and do not fall back to PATH.
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return TryResolveExecutableCandidate(explicitPath, allowRelative: true, exe);

        if (TryResolveExecutableCandidate(configuredSettingPath, allowRelative: false, exe) is { } fromSetting)
            return fromSetting;

        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            var bundled = Path.Combine(baseDirectory, "Assets", "yt-dlp", exe);
            if (CliAudioConverter.IsExecutableFile(bundled))
                return Path.GetFullPath(bundled);

            var besideCli = Path.Combine(baseDirectory, exe);
            if (CliAudioConverter.IsExecutableFile(besideCli))
                return Path.GetFullPath(besideCli);
        }

        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var unquoted = entry.Trim('"').Trim();
                if (string.IsNullOrEmpty(unquoted) || !Path.IsPathFullyQualified(unquoted))
                    continue;

                var candidate = Path.Combine(unquoted, exe);
                if (CliAudioConverter.IsExecutableFile(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static string? TryResolveExecutableCandidate(string? raw, bool allowRelative, string executableName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim().Trim('"');
        if (trimmed.Length == 0 || trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return null;

        try
        {
            trimmed = Settings.CliConfigStore.ExpandHome(trimmed);
        }
        catch
        {
            return null;
        }

        if (!allowRelative && !Path.IsPathFullyQualified(trimmed))
            return null;

        try
        {
            var full = Path.GetFullPath(trimmed);
            if (CliAudioConverter.IsExecutableFile(full))
                return full;

            if (Directory.Exists(full))
            {
                var nested = Path.Combine(full, executableName);
                if (CliAudioConverter.IsExecutableFile(nested))
                    return nested;
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    public static bool TrySanitizeVideoId(string? raw, out string videoId)
    {
        videoId = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        foreach (var ch in raw)
        {
            if (char.IsControl(ch))
                return false;
        }

        var trimmed = raw.Trim();
        if (!VideoIdRegex().IsMatch(trimmed))
            return false;

        videoId = trimmed;
        return true;
    }

    public static string BuildFormatSelector(bool webmPlayable, bool forPreview = false) =>
        forPreview
            ? (webmPlayable ? PreviewWebmPreferredFormat : PreviewMp4PreferredFormat)
            : (webmPlayable ? WebmPreferredFormat : Mp4PreferredFormat);

    public static string? BuildTarget(StreamRequest request, out string? resolvedVideoId)
    {
        resolvedVideoId = null;
        if (TrySanitizeVideoId(request.VideoId, out var validId))
        {
            resolvedVideoId = validId;
            return $"https://www.youtube.com/watch?v={validId}";
        }

        var title = SanitizeSearchComponent(request.Title);
        var primaryArtist = request.Artists?
            .Select(SanitizeSearchComponent)
            .FirstOrDefault(a => !string.IsNullOrEmpty(a));

        if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(primaryArtist))
            return null;

        var searchCount = request.DurationMs is > 0 ? 5 : 1;
        return $"ytsearch{searchCount}:{primaryArtist} - {title}";
    }

    public static string? BuildDurationMatchFilter(int? durationMs, bool forPreview)
    {
        if (durationMs is not > 0)
            return null;

        var durationSec = (int)Math.Round(durationMs.Value / 1000.0, MidpointRounding.AwayFromZero);
        var toleranceSec = forPreview ? PreviewDurationToleranceSeconds : SmartShuffleDurationToleranceSeconds;
        var minSec = Math.Max(1, durationSec - toleranceSec);
        var maxSec = Math.Max(minSec, durationSec + toleranceSec);
        return $"duration>={minSec.ToString(CultureInfo.InvariantCulture)} & duration<={maxSec.ToString(CultureInfo.InvariantCulture)}";
    }

    internal static List<string>? BuildPreviewArgs(StreamRequest request, out string? resolvedVideoId)
    {
        var target = BuildTarget(request, out resolvedVideoId);
        if (target is null)
            return null;

        var args = new List<string>
        {
            "--ignore-config",
            "--no-plugin-dirs",
            "--no-playlist",
            "--encoding", "utf-8",
        };

        if (resolvedVideoId is null && BuildDurationMatchFilter(request.DurationMs, forPreview: true) is { } matchFilter)
        {
            args.Add("--match-filter");
            args.Add(matchFilter);
            args.Add("--max-downloads");
            args.Add("1");
        }

        args.Add("-f");
        args.Add(BuildFormatSelector(request.WebmPlayable, forPreview: true));
        args.Add("--print");
        args.Add("%(acodec)s\t%(ext)s\t%(url)s");
        args.Add("--");
        args.Add(target);
        return args;
    }

    internal static List<string>? BuildDownloadArgs(
        StreamRequest request,
        string outputTemplate,
        string? ffmpegDirectory,
        out string? resolvedVideoId,
        out bool usedMaxDownloads)
    {
        usedMaxDownloads = false;
        var target = BuildTarget(request, out resolvedVideoId);
        if (target is null)
            return null;

        var args = new List<string>
        {
            "--ignore-config",
            "--no-plugin-dirs",
            "--no-playlist",
            "--no-progress",
            "--force-overwrites",
            "--encoding", "utf-8",
        };

        if (resolvedVideoId is null && BuildDurationMatchFilter(request.DurationMs, forPreview: false) is { } matchFilter)
        {
            args.Add("--match-filter");
            args.Add(matchFilter);
            args.Add("--max-downloads");
            args.Add("1");
            usedMaxDownloads = true;
        }

        if (request.MaxBytes > 0)
        {
            args.Add("--max-filesize");
            args.Add(request.MaxBytes.ToString(CultureInfo.InvariantCulture));
        }

        args.Add("-f");
        args.Add(BuildFormatSelector(request.WebmPlayable, forPreview: false));

        if (!string.IsNullOrWhiteSpace(ffmpegDirectory)
            && Directory.Exists(ffmpegDirectory)
            && File.Exists(Path.Combine(ffmpegDirectory, CliAudioConverter.FfmpegExecutableName)))
        {
            args.Add("--ffmpeg-location");
            args.Add(ffmpegDirectory);
        }

        args.Add("-o");
        args.Add(outputTemplate);
        args.Add("--print");
        args.Add("after_move:%(acodec)s\t%(id)s\t%(filepath)s");
        args.Add("--");
        args.Add(target);
        return args;
    }

    internal static IReadOnlyList<string> BuildUpdateArgs() =>
        ["--ignore-config", "--no-plugin-dirs", "-U"];

    internal static IReadOnlyList<string> BuildVersionArgs() =>
        ["--ignore-config", "--no-plugin-dirs", "--version"];

    internal static bool IsAlreadyLatestOutput(string? output) =>
        !string.IsNullOrWhiteSpace(output)
        && (output.Contains("is up to date", StringComparison.OrdinalIgnoreCase)
            || output.Contains("up-to-date", StringComparison.OrdinalIgnoreCase));

    public static bool TryValidateHttpsUrl(string? rawUrl, out string validUrl)
    {
        validUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;

        var trimmed = rawUrl.Trim();
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(uri.Host))
            return false;

        validUrl = trimmed;
        return true;
    }

    public static string InferPreviewContentType(string? acodec, string? ext, string? url)
    {
        var codec = CleanTemplateField(acodec);
        var extension = CleanTemplateField(ext).TrimStart('.');

        if (codec.StartsWith("opus", StringComparison.OrdinalIgnoreCase)
            || codec.StartsWith("vorbis", StringComparison.OrdinalIgnoreCase)
            || extension.Equals("webm", StringComparison.OrdinalIgnoreCase))
        {
            return "audio/webm";
        }

        if (codec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("aac", StringComparison.OrdinalIgnoreCase)
            || extension.Equals("m4a", StringComparison.OrdinalIgnoreCase)
            || extension.Equals("mp4", StringComparison.OrdinalIgnoreCase))
        {
            return "audio/mp4";
        }

        if (extension.Equals("opus", StringComparison.OrdinalIgnoreCase)
            || extension.Equals("ogg", StringComparison.OrdinalIgnoreCase))
        {
            return "audio/ogg";
        }

        if (extension.Equals("mp3", StringComparison.OrdinalIgnoreCase))
            return "audio/mpeg";

        if (!string.IsNullOrWhiteSpace(url))
        {
            if (url.Contains("audio%2Fwebm", StringComparison.OrdinalIgnoreCase)
                || url.Contains("audio/webm", StringComparison.OrdinalIgnoreCase))
            {
                return "audio/webm";
            }

            if (url.Contains("audio%2Fmp4", StringComparison.OrdinalIgnoreCase)
                || url.Contains("audio/mp4", StringComparison.OrdinalIgnoreCase))
            {
                return "audio/mp4";
            }
        }

        return "audio/mp4";
    }

    public static bool IsPathInsideDirectory(string filePath, string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(directoryPath))
            return false;

        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
            var fullFile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(filePath));
            if (string.Equals(fullFile, fullDir, comparison))
                return false;

            var dirPrefix = fullDir.EndsWith(Path.DirectorySeparatorChar)
                ? fullDir
                : fullDir + Path.DirectorySeparatorChar;
            if (!fullFile.StartsWith(dirPrefix, comparison))
                return false;

            // Reject symlinks/junctions (ReparsePoint) on the target path and every existing intermediate directory inside directoryPath.
            var current = fullFile;
            while (!string.IsNullOrEmpty(current)
                && !string.Equals(current, fullDir, comparison))
            {
                try
                {
                    var attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        return false;
                }
                catch (FileNotFoundException)
                {
                    // Non-existent path (e.g., staging directory before creation); continue checking existing parents.
                }
                catch (DirectoryNotFoundException)
                {
                    // Non-existent parent directory; continue checking existing parents.
                }

                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, comparison))
                    break;
                current = Path.TrimEndingDirectorySeparator(parent);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<YtDlpPreviewResult?> ResolvePreviewUrlAsync(StreamRequest request, CancellationToken ct)
    {
        if (!IsAvailable)
        {
            LogDiag("yt-dlp is not available for preview resolution.");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(request.VideoId) && !TrySanitizeVideoId(request.VideoId, out _))
            LogDiag("Ignoring invalid videoId for yt-dlp preview resolution.");

        var args = BuildPreviewArgs(request, out _);
        if (args is null)
        {
            LogDiag("yt-dlp preview skipped: request has neither a valid videoId nor both artist and title.");
            return null;
        }

        var result = await RunProcessAsync(_executablePath!, args, _previewTimeout, ct);
        if (result.TimedOut)
        {
            LogDiag("yt-dlp preview lookup timed out.");
            return null;
        }

        // Parse stdout before failing on exit code: yt-dlp returns 101 on --max-downloads 1 and can exit 1 when
        // another candidate in ytsearch5 errors (e.g. age-restricted) even after printing a valid HTTPS match.
        var parsed = ParsePreviewOutput(result.Stdout);
        if (parsed is not null)
            return parsed;

        if (result.ExitCode != 0 && result.ExitCode != MaxDownloadsReachedExitCode)
        {
            LogDiag($"yt-dlp preview failed (exit {result.ExitCode}): {FirstLine(result.Stderr)}");
            return null;
        }

        LogDiag("yt-dlp preview did not return a valid https:// stream URL.");
        return null;
    }

    public async Task<YtDlpDownloadResult?> DownloadToStagingAsync(
        StreamRequest request,
        string stagingDirectory,
        CancellationToken ct)
    {
        if (!IsAvailable)
        {
            LogDiag("yt-dlp is not available for Smart Shuffle download.");
            return null;
        }

        var fullStagingDir = Path.GetFullPath(stagingDirectory);
        if (!Directory.Exists(fullStagingDir))
        {
            LogDiag("yt-dlp download skipped: staging directory does not exist.");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(request.VideoId) && !TrySanitizeVideoId(request.VideoId, out _))
            LogDiag("Ignoring invalid videoId for yt-dlp download.");

        var outputStem = Path.Combine(fullStagingDir, "stream");
        var outputTemplate = outputStem.Replace("%", "%%") + ".%(ext)s";

        var args = BuildDownloadArgs(request, outputTemplate, _ffmpegDirectory, out var requestedVideoId, out var usedMaxDownloads);
        if (args is null)
        {
            LogDiag("yt-dlp download skipped: request has neither a valid videoId nor both artist and title.");
            return null;
        }

        var succeeded = false;
        string? reportedPath = null;
        try
        {
            var result = await RunProcessAsync(_executablePath!, args, _downloadTimeout, ct);
            if (result.TimedOut)
            {
                LogDiag("yt-dlp download timed out.");
                return null;
            }

            var exitAllowed = result.ExitCode == 0
                || (usedMaxDownloads && result.ExitCode == MaxDownloadsReachedExitCode);
            if (!exitAllowed)
            {
                LogDiag($"yt-dlp download failed (exit {result.ExitCode}): {FirstLine(result.Stderr)}");
                return null;
            }

            var parsed = ParseSmartShuffleOutput(result.Stdout);
            if (parsed is null)
            {
                LogDiag(result.ExitCode == MaxDownloadsReachedExitCode
                    ? "yt-dlp reached --max-downloads without reporting a downloaded file."
                    : "yt-dlp did not report a downloaded file (possibly skipped due to --max-filesize or --match-filter).");
                return null;
            }

            reportedPath = parsed.Value.FilePath;
            if (!IsPathInsideDirectory(reportedPath, fullStagingDir))
            {
                LogDiag("yt-dlp reported a file outside stagingDirectory or via reparse point; rejecting.");
                return null;
            }

            var fullFilePath = Path.GetFullPath(reportedPath);
            var fileInfo = new FileInfo(fullFilePath);
            if (!fileInfo.Exists || fileInfo.Length == 0 || (fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                LogDiag("yt-dlp produced an empty, missing, or reparse-point audio file.");
                return null;
            }

            if (request.MaxBytes > 0 && fileInfo.Length > request.MaxBytes)
            {
                LogDiag($"yt-dlp download exceeded maxBytes ({fileInfo.Length} > {request.MaxBytes}).");
                return null;
            }

            var metadata = AudioMetadataReader.Read(fullFilePath, codecHint: parsed.Value.Acodec, fallbackDurationMs: request.DurationMs);
            var finalVideoId = TrySanitizeVideoId(parsed.Value.VideoId, out var parsedVideoId)
                ? parsedVideoId
                : requestedVideoId;

            succeeded = true;
            return new YtDlpDownloadResult(
                FilePath: fullFilePath,
                Codec: metadata.Codec,
                BitrateKbps: metadata.BitrateKbps,
                BitDepth: metadata.BitDepth,
                SampleRate: metadata.SampleRate,
                VideoId: finalVideoId);
        }
        finally
        {
            if (!succeeded)
            {
                if (!string.IsNullOrWhiteSpace(reportedPath) && IsPathInsideDirectory(reportedPath, fullStagingDir))
                    TryDeleteFile(reportedPath);

                CleanupStemFiles(fullStagingDir, Path.GetFileName(outputStem));
            }
        }
    }

    public static async Task<YtDlpUpdateResult> UpdateYtDlpAsync(
        string executablePath,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            return new YtDlpUpdateResult(false, false, null, null, $"{ExecutableName} not found.", Error: $"{ExecutableName} not found.");

        var fullPath = Path.GetFullPath(executablePath);
        ProcessRunResult updateRun;
        try
        {
            updateRun = await RunProcessAsync(fullPath, BuildUpdateArgs(), timeout ?? DefaultUpdateTimeout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new YtDlpUpdateResult(false, false, fullPath, null, ex.Message, Error: ex.Message);
        }

        var combinedOutput = CombineOutput(updateRun.Stdout, updateRun.Stderr);

        if (updateRun.TimedOut)
            return new YtDlpUpdateResult(false, false, fullPath, null, "yt-dlp update timed out.", Error: "yt-dlp update timed out.");

        if (updateRun.ExitCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(combinedOutput)
                ? $"yt-dlp update failed with exit code {updateRun.ExitCode}."
                : combinedOutput;
            return new YtDlpUpdateResult(false, false, fullPath, null, reason, Error: reason);
        }

        var alreadyLatest = IsAlreadyLatestOutput(combinedOutput);
        var version = await GetVersionAsync(fullPath, ct);
        return new YtDlpUpdateResult(
            Updated: !alreadyLatest,
            AlreadyLatest: alreadyLatest,
            Path: fullPath,
            Version: version,
            Output: combinedOutput,
            Error: null);
    }

    public static async Task<string?> GetVersionAsync(
        string executablePath,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            return null;

        ProcessRunResult run;
        try
        {
            run = await RunProcessAsync(executablePath, BuildVersionArgs(), timeout ?? TimeSpan.FromSeconds(15), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }

        if (run.TimedOut || run.ExitCode != 0)
            return null;

        var version = FirstLine(run.Stdout);
        return string.IsNullOrWhiteSpace(version) ? null : version;
    }

    internal static YtDlpPreviewResult? ParsePreviewOutput(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        // Scan forward so ytsearch5: with --match-filter returns the highest-ranked valid match.
        var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var parts = line.Split('\t', 3);
            if (parts.Length == 3)
            {
                if (!TryValidateHttpsUrl(parts[2], out var validUrl))
                    continue;

                var contentType = InferPreviewContentType(parts[0], parts[1], validUrl);
                return new YtDlpPreviewResult(validUrl, contentType);
            }

            if (parts.Length == 1 && TryValidateHttpsUrl(line, out var rawUrl))
            {
                var contentType = InferPreviewContentType(null, null, rawUrl);
                return new YtDlpPreviewResult(rawUrl, contentType);
            }
        }

        return null;
    }

    internal static (string Acodec, string? VideoId, string FilePath)? ParseSmartShuffleOutput(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].TrimEnd('\r', '\n');
            var parts = line.Split('\t', 3);
            if (parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]))
                return (CleanTemplateField(parts[0]), CleanTemplateField(parts[1]), parts[2].Trim());

            if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
                return (CleanTemplateField(parts[0]), null, parts[1].Trim());
        }

        return null;
    }

    internal readonly record struct ProcessRunResult(int ExitCode, string Stdout, string Stderr, bool TimedOut);

    internal static async Task<ProcessRunResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct,
        TimeSpan? drainTimeout = null)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);

        using var execCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero)
            execCts.CancelAfter(timeout);

        // Keep stdout/stderr reading independent of the execution timeout so an inherited pipe handle
        // on a normally exiting process uses a bounded post-exit drain timeout instead of turning into a timeout.
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var effectiveDrainTimeout = drainTimeout ?? DefaultDrainTimeout;

        using var process = new Process { StartInfo = startInfo };
        var started = false;
        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;

        try
        {
            started = process.Start();
            if (!started)
                throw new InvalidOperationException($"Failed to start process '{fileName}'.");

            try { process.StandardInput.Close(); } catch { }

            stdoutTask = ReadAllTextAsync(process.StandardOutput.BaseStream, readCts.Token);
            stderrTask = ReadAllTextAsync(process.StandardError.BaseStream, readCts.Token);

            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(execCts.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = !ct.IsCancellationRequested;
                KillProcessTreeBestEffort(process);

                await DrainReadersAsync(process, stdoutTask, stderrTask, readCts, effectiveDrainTimeout);

                if (!timedOut)
                    throw;

                return new ProcessRunResult(-1, string.Empty, "Process timed out.", TimedOut: true);
            }

            var exitCode = process.ExitCode;
            await DrainReadersAsync(process, stdoutTask, stderrTask, readCts, effectiveDrainTimeout);

            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
            return new ProcessRunResult(exitCode, stdout, stderr, TimedOut: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (started)
                KillProcessTreeBestEffort(process);

            await DrainReadersAsync(process, stdoutTask, stderrTask, readCts, TimeSpan.FromMilliseconds(250));
            throw;
        }
    }

    private static void KillProcessTreeBestEffort(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch
        {
            // Ignore process termination races.
        }
    }

    private static async Task DrainReadersAsync(
        Process process,
        Task<string>? stdoutTask,
        Task<string>? stderrTask,
        CancellationTokenSource readCts,
        TimeSpan drainTimeout)
    {
        if (stdoutTask is null && stderrTask is null)
            return;

        var tasks = new List<Task>(2);
        if (stdoutTask is not null)
            tasks.Add(stdoutTask);
        if (stderrTask is not null)
            tasks.Add(stderrTask);
        var all = Task.WhenAll(tasks);

        try
        {
            using var drainCts = new CancellationTokenSource(drainTimeout);
            await all.WaitAsync(drainCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { readCts.Cancel(); } catch { }
            try { process.StandardOutput.BaseStream.Dispose(); } catch { }
            try { process.StandardError.BaseStream.Dispose(); } catch { }
            try
            {
                await all.WaitAsync(TimeSpan.FromMilliseconds(250));
            }
            catch
            {
                // Proceed cleanly even if an orphaned child still holds an inherited pipe handle.
            }
        }
    }

    private static async Task<string> ReadAllTextAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[4096];

        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), ct);
                if (read == 0)
                    break;

                var remaining = MaxCapturedOutputBytes - (int)ms.Length;
                if (remaining > 0)
                    ms.Write(buffer, 0, Math.Min(read, remaining));
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation or post-exit drain timeout.
        }
        catch (ObjectDisposedException)
        {
            // Pipe stream closed after post-exit drain timeout.
        }
        catch (IOException)
        {
            // Pipe closed when process exited or was killed.
        }

        if (ms.Length == 0)
            return string.Empty;

        var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    internal static string SanitizeSearchComponent(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var cleaned = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch == '"')
                continue;
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                cleaned.Append(' ');
            else
                cleaned.Append(ch);
        }

        var sb = new StringBuilder(raw.Length);
        foreach (var term in cleaned.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var stripped = term.TrimStart('-');
            if (stripped.Length == 0)
                continue;

            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(stripped);
        }

        return sb.ToString();
    }

    private static string CleanTemplateField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "NA", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return trimmed;
    }

    private static string CombineOutput(string stdout, string stderr)
    {
        var outTrim = stdout.Trim();
        var errTrim = stderr.Trim();
        if (outTrim.Length == 0)
            return errTrim;
        if (errTrim.Length == 0)
            return outTrim;
        return outTrim + Environment.NewLine + errTrim;
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            return line;

        return string.Empty;
    }

    private static void CleanupStemFiles(string directory, string stemPrefix)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, stemPrefix + ".*"))
                TryDeleteFile(file);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private void LogDiag(string message)
    {
        try
        {
            _diagnostics.WriteLine($"[fluentdl-cli] {message}");
            _diagnostics.Flush();
        }
        catch
        {
            // Ignore stderr write errors.
        }
    }
}

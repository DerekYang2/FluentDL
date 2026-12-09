using System.Diagnostics;
using System.Globalization;
using FluentDL.Cli.Protocol;
using FluentDL.Cli.Settings;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.ReplayGain;
using FluentDL.Core.Sources;
using FluentDL.Models;

namespace FluentDL.Cli.Pipeline;

/// <summary>
/// Orchestrates connecting sources, matching Hydrate Wishlist items across sources (native ID first, then
/// <c>FindEquivalentAsync</c>), staging downloads, verifying quality, tagging, moving finished files into
/// the library, fallback on error, and emitting Hydrate JSONL events.
/// </summary>
public sealed class WishlistDownloadPipeline
{
    private const int MaxNativeIdLength = 64;

    private static readonly HashSet<string> LosslessExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac",
        ".wav",
        ".alac",
        ".aiff",
    };

    private static readonly string[] KnownAudioExtensions =
    [
        ".flac",
        ".alac",
        ".wav",
        ".aiff",
        ".aif",
        ".wv",
        ".ape",
        ".m4a",
        ".mp3",
        ".opus",
        ".ogg",
        ".aac",
        ".wma",
    ];

    private readonly IReadOnlyList<ISourceBackend> _backends;
    private readonly ILocalSettingsService _settings;
    private readonly ProtocolWriter _protocol;
    private readonly TextWriter _diagnostics;
    private readonly bool _verifyDownloadedFileExists;
    private readonly string? _tempRoot;

    public WishlistDownloadPipeline(
        IReadOnlyList<ISourceBackend> backends,
        ILocalSettingsService settings,
        ProtocolWriter protocol,
        TextWriter diagnostics,
        bool verifyDownloadedFileExists = true,
        string? tempRoot = null)
    {
        _backends = backends ?? throw new ArgumentNullException(nameof(backends));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _protocol = protocol ?? throw new ArgumentNullException(nameof(protocol));
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _verifyDownloadedFileExists = verifyDownloadedFileExists;
        _tempRoot = tempRoot;
    }

    public async Task<int> ExecuteAsync(
        WishlistInputPayload payload,
        CliOptions options,
        string outputDirectory,
        string? settingsHint,
        CancellationToken ct)
    {
        var connected = new List<ISourceBackend>();
        var connectFailures = new List<string>();

        foreach (var backend in _backends)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var outcome = await backend.ConnectAsync(options.DryRun, ct);
                if (outcome.Connected)
                {
                    connected.Add(backend);
                }
                else
                {
                    var detail = string.IsNullOrWhiteSpace(outcome.DiagnosticMessage) ? "not signed in" : outcome.DiagnosticMessage;
                    connectFailures.Add($"{backend.DisplayName}: {detail}");
                    LogDiag($"Source {backend.DisplayName} skipped: {detail}");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                connectFailures.Add($"{backend.DisplayName}: {ex.Message}");
                LogDiag($"Source {backend.DisplayName} failed to connect: {ex.Message}");
            }
        }

        if (connected.Count == 0)
        {
            var reason = !string.IsNullOrWhiteSpace(settingsHint)
                ? settingsHint
                : connectFailures.Count > 0
                    ? $"No requested sources connected ({string.Join("; ", connectFailures)})."
                    : "No requested sources could connect.";
            _protocol.RunError(reason);
            LogDiag(reason);
            return 1;
        }

        var connectedNames = string.Join(", ", connected.Select(b => b.DisplayName));
        _protocol.Status(options.DryRun
            ? $"Connected (dry run): {connectedNames}"
            : $"Connected: {connectedNames}");

        if (payload.Items is null || payload.Items.Count == 0)
            return 0;

        string? stageDir = null;
        if (!options.DryRun && _verifyDownloadedFileExists)
            stageDir = CliTempStorage.CreateRunStagingDirectory(_tempRoot);

        try
        {
            foreach (var item in payload.Items)
            {
                ct.ThrowIfCancellationRequested();
                await ProcessItemAsync(item, connected, options, outputDirectory, stageDir, ct);
            }
        }
        finally
        {
            if (stageDir is not null)
                CliTempStorage.TryDeleteDirectory(stageDir);
        }

        return 0;
    }

    private async Task ProcessItemAsync(
        WishlistItem item,
        IReadOnlyList<ISourceBackend> connected,
        CliOptions options,
        string outputDirectory,
        string? stageDir,
        CancellationToken ct)
    {
        if (item.Owned && !options.IncludeOwned)
        {
            _protocol.Done(item.Id, "Already in library", path: null, remove: false, tone: "muted");
            return;
        }

        var seed = BuildSeed(item);
        var hasValidNativeId =
            TrySanitizeNativeId(item.QobuzId, out _)
            || TrySanitizeNativeId(item.TidalId, out _)
            || TrySanitizeNativeId(item.DeezerId, out _);

        if (string.IsNullOrWhiteSpace(seed.Title)
            && !hasValidNativeId
            && string.IsNullOrWhiteSpace(seed.Isrc))
        {
            _protocol.Error(item.Id, "Wishlist item has no title, ISRC, or native track ID.");
            return;
        }

        var failureReasons = new List<string>();
        var anyDownloadAttemptFailed = false;
        var attemptCounter = 0;

        foreach (var backend in connected)
        {
            ct.ThrowIfCancellationRequested();
            _protocol.Progress(item.Id, $"Matching on {backend.DisplayName}...", 5);

            var failedTrackIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rawNativeId = GetNativeId(item, backend.Id);
            if (!string.IsNullOrWhiteSpace(rawNativeId))
            {
                if (!TrySanitizeNativeId(rawNativeId, out var nativeId))
                {
                    LogDiag($"[item {item.Id}] {backend.DisplayName} ignored invalid native ID.");
                }
                else
                {
                    SongSearchObject? direct = null;
                    try
                    {
                        direct = await backend.ResolveNativeIdAsync(nativeId, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogDiag($"[item {item.Id}] {backend.DisplayName} native ID lookup failed ({ex.Message}); falling back to equivalent search.");
                    }

                    if (direct is not null)
                    {
                        if (options.DryRun)
                        {
                            var summary = FormatTrackSummary(direct);
                            _protocol.Done(item.Id, $"Matched ({backend.DisplayName} · exact): {summary}", path: null, remove: false, tone: "success");
                            return;
                        }

                        var nativeOutcome = await TryDownloadCandidateAsync(
                            item, backend, direct, MatchKind.Exact, options, outputDirectory, stageDir, ++attemptCounter, ct);
                        if (nativeOutcome.Succeeded)
                            return;

                        anyDownloadAttemptFailed = true;
                        failedTrackIds.Add(nativeId);
                        if (!string.IsNullOrWhiteSpace(direct.Id))
                            failedTrackIds.Add(direct.Id.Trim());

                        if (!string.IsNullOrWhiteSpace(nativeOutcome.FailureReason))
                            failureReasons.Add($"{backend.DisplayName}: {nativeOutcome.FailureReason}");

                        LogDiag($"[item {item.Id}] {backend.DisplayName} native ID '{nativeId}' download failed; trying equivalent search on {backend.DisplayName}.");
                    }
                    else
                    {
                        LogDiag($"[item {item.Id}] {backend.DisplayName} native ID '{nativeId}' was unavailable; falling back to equivalent search.");
                    }
                }
            }

            // Same-source equivalent lookup (used when there is no native ID, or when the native ID was unavailable or failed to download).
            SongSearchObject? equivalent;
            MatchKind matchKind;
            try
            {
                var match = await backend.FindEquivalentAsync(seed, seed.Isrc, options.StrictIsrc, ct);
                equivalent = match.Track;
                matchKind = match.Kind;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogDiag($"[item {item.Id}] {backend.DisplayName} match error: {ex.Message}");
                failureReasons.Add($"{backend.DisplayName}: {ex.Message}");
                continue;
            }

            if (equivalent is null)
            {
                LogDiag($"[item {item.Id}] {backend.DisplayName}: no match");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(equivalent.Id) && failedTrackIds.Contains(equivalent.Id.Trim()))
            {
                LogDiag($"[item {item.Id}] {backend.DisplayName} equivalent search returned already-failed track ID '{equivalent.Id}'; skipping retry.");
                continue;
            }

            if (options.DryRun)
            {
                var summary = FormatTrackSummary(equivalent);
                var kindLabel = matchKind == MatchKind.Close ? "close" : "exact";
                var tone = matchKind == MatchKind.Close ? "warning" : "success";
                _protocol.Done(item.Id, $"Matched ({backend.DisplayName} · {kindLabel}): {summary}", path: null, remove: false, tone: tone);
                return;
            }

            var eqOutcome = await TryDownloadCandidateAsync(
                item, backend, equivalent, matchKind, options, outputDirectory, stageDir, ++attemptCounter, ct);
            if (eqOutcome.Succeeded)
                return;

            anyDownloadAttemptFailed = true;
            if (!string.IsNullOrWhiteSpace(eqOutcome.FailureReason))
                failureReasons.Add($"{backend.DisplayName}: {eqOutcome.FailureReason}");
        }

        var errorMessage = anyDownloadAttemptFailed || failureReasons.Count > 0
            ? $"Could not download ({string.Join("; ", failureReasons)})"
            : "Could not find a playable match";

        _protocol.Error(item.Id, errorMessage);
    }

    private readonly record struct DownloadAttemptOutcome(bool Succeeded, string? FailureReason = null);

    private async Task<DownloadAttemptOutcome> TryDownloadCandidateAsync(
        WishlistItem item,
        ISourceBackend backend,
        SongSearchObject candidate,
        MatchKind matchKind,
        CliOptions options,
        string outputDirectory,
        string? stageDir,
        int attemptNumber,
        CancellationToken ct)
    {
        string? attemptDir = null;
        string? stagedPath = null;
        var movedToFinal = false;

        try
        {
            var prepared = await backend.PrepareForDownloadAsync(candidate, ct);
            var finalLocationNoExt = await TrackPathBuilder.BuildPathWithoutExtensionAsync(
                prepared,
                outputDirectory,
                _settings,
                createDirectories: false);

            if (_verifyDownloadedFileExists)
            {
                var existingPath = FindExistingAudioFile(finalLocationNoExt);
                if (existingPath is not null)
                {
                    LogDiag($"[item {item.Id}] Skipping download; already on disk at '{existingPath}'.");
                    _protocol.Done(item.Id, "Already on disk", existingPath, remove: options.RemoveDone ? true : false, tone: "muted");
                    return new DownloadAttemptOutcome(true);
                }
            }

            if (IsYouTubeDisallowedForLossless(backend.Id, options, out var ytReason))
            {
                LogDiag($"[item {item.Id}] {backend.DisplayName} skipped: {ytReason}");
                return new DownloadAttemptOutcome(false, ytReason);
            }

            string downloadLocationNoExt;
            if (_verifyDownloadedFileExists)
            {
                if (string.IsNullOrEmpty(stageDir))
                    throw new InvalidOperationException("Staging directory was not initialized.");

                attemptDir = Path.Combine(stageDir, $"item-{item.Id}-{attemptNumber}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(attemptDir);
                downloadLocationNoExt = Path.Combine(attemptDir, Path.GetFileName(finalLocationNoExt));
            }
            else
            {
                downloadLocationNoExt = finalLocationNoExt;
            }

            _protocol.Progress(item.Id, $"Downloading ({backend.DisplayName})...", 15);
            var progress = new ThrottledDownloadProgress(item.Id, backend.DisplayName, _protocol);

            stagedPath = await backend.DownloadAsync(prepared, downloadLocationNoExt, options.Quality, progress, ct);
            if (string.IsNullOrWhiteSpace(stagedPath))
                throw new IOException("Download did not produce an audio file.");

            if (_verifyDownloadedFileExists)
            {
                var info = new FileInfo(stagedPath);
                if (!info.Exists || info.Length == 0)
                    throw new IOException("Download did not produce a non-empty audio file.");
            }

            if (!IsAcceptableQuality(backend.Id, stagedPath, options, out var qualityRejection))
            {
                if (_verifyDownloadedFileExists)
                    TryDeleteFile(stagedPath);

                LogDiag($"[item {item.Id}] {backend.DisplayName} rejected: {qualityRejection}");
                return new DownloadAttemptOutcome(false, qualityRejection);
            }

            ct.ThrowIfCancellationRequested();
            _protocol.Progress(item.Id, $"Tagging ({backend.DisplayName})...", 95);
            await backend.WriteTagsAsync(stagedPath, prepared, ct);

            if (_verifyDownloadedFileExists)
            {
                await TryApplyReplayGainAsync(stagedPath, ct);
            }

            ct.ThrowIfCancellationRequested();

            string finalPath;
            if (_verifyDownloadedFileExists)
            {
                var extension = Path.GetExtension(stagedPath);
                finalPath = finalLocationNoExt + extension;
                var destinationDir = Path.GetDirectoryName(finalPath);
                if (!string.IsNullOrEmpty(destinationDir))
                    Directory.CreateDirectory(destinationDir);

                var lateExisting = FindExistingAudioFile(finalLocationNoExt);
                if (lateExisting is not null)
                {
                    LogDiag($"[item {item.Id}] Destination already on disk at '{lateExisting}'; discarding staged file.");
                    _protocol.Done(item.Id, "Already on disk", lateExisting, remove: options.RemoveDone ? true : false, tone: "muted");
                    return new DownloadAttemptOutcome(true);
                }

                File.Move(stagedPath, finalPath, overwrite: false);
                movedToFinal = true;
            }
            else
            {
                finalPath = stagedPath;
            }

            bool? removeFlag = options.RemoveDone ? true : null;
            var isClose = matchKind == MatchKind.Close;
            var statusLabel = isClose
                ? $"Downloaded ({backend.DisplayName} · close)"
                : $"Downloaded ({backend.DisplayName})";
            _protocol.Done(item.Id, statusLabel, finalPath, remove: removeFlag, tone: isClose ? "warning" : "success");
            return new DownloadAttemptOutcome(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"[item {item.Id}] {backend.DisplayName} download failed: {ex.Message}");
            return new DownloadAttemptOutcome(false, ex.Message);
        }
        finally
        {
            if (!movedToFinal && _verifyDownloadedFileExists && !string.IsNullOrWhiteSpace(stagedPath))
                TryDeleteFile(stagedPath);

            if (attemptDir is not null)
                CliTempStorage.TryDeleteDirectory(attemptDir);
        }
    }

    private async Task TryApplyReplayGainAsync(string filePath, CancellationToken ct)
    {
        try
        {
            if (await _settings.ReadSettingAsync<bool?>(CliSettingKeys.ReplayGainAutoApply) != true)
                return;

            var offset = await _settings.ReadSettingAsync<double?>(CliSettingKeys.ReplayGainOffset) ?? 0.0;
            var preventClipping = await _settings.ReadSettingAsync<bool?>(CliSettingKeys.ReplayGainPreventClipping) ?? false;
            var result = await ReplayGainScanner.ApplyTrackGainAsync(filePath, offset, preventClipping, ct);
            LogDiag($"Wrote ReplayGain track gain {result.TrackGain:0.00} dB to '{Path.GetFileName(filePath)}'.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"Could not write ReplayGain tags to '{Path.GetFileName(filePath)}': {ex.Message}");
        }
    }

    internal static bool IsYouTubeDisallowedForLossless(string sourceId, CliOptions options, out string? reason)
    {
        reason = null;
        if (options.Quality != CliQuality.Lossless || options.AllowLossy)
            return false;

        if (!string.Equals(sourceId, SourceIds.YouTube, StringComparison.OrdinalIgnoreCase))
            return false;

        var youtubeExplicitlyChosen = options.Sources.Count == 1
            && string.Equals(options.Sources[0], SourceIds.YouTube, StringComparison.OrdinalIgnoreCase);
        if (youtubeExplicitlyChosen)
            return false;

        reason = "YouTube only provides lossy audio (pass --allow-lossy or --sources youtube to accept it)";
        return true;
    }

    internal static bool IsAcceptableQuality(string sourceId, string filePath, CliOptions options, out string? rejectionReason)
    {
        rejectionReason = null;
        if (options.Quality != CliQuality.Lossless || options.AllowLossy)
            return true;

        if (IsYouTubeDisallowedForLossless(sourceId, options, out rejectionReason))
            return false;

        var ext = Path.GetExtension(filePath);
        if (LosslessExtensions.Contains(ext))
            return true;

        var label = string.IsNullOrWhiteSpace(ext) ? "unknown format" : ext.TrimStart('.').ToUpperInvariant();
        rejectionReason = $"lossy audio ({label}) rejected because --quality lossless was requested (pass --allow-lossy to allow)";
        return false;
    }

    internal static string? FindExistingAudioFile(string pathWithoutExtension)
    {
        foreach (var ext in KnownAudioExtensions)
        {
            var candidate = pathWithoutExtension + ext;
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    public static bool TrySanitizeNativeId(string? raw, out string sanitized)
    {
        sanitized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxNativeIdLength)
            return false;

        foreach (var ch in trimmed)
        {
            if (!((ch >= 'a' && ch <= 'z')
                  || (ch >= 'A' && ch <= 'Z')
                  || (ch >= '0' && ch <= '9')
                  || ch is '-' or '_'))
            {
                return false;
            }
        }

        sanitized = trimmed;
        return true;
    }

    public static SongSearchObject BuildSeed(WishlistItem item)
    {
        var artists = item.Artists is null
            ? string.Empty
            : string.Join(", ", item.Artists.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()));

        var durationSeconds = item.DurationMs is > 0
            ? ((int)Math.Round(item.DurationMs.Value / 1000.0)).ToString(CultureInfo.InvariantCulture)
            : "0";

        return new SongSearchObject
        {
            Title = item.Title?.Trim() ?? string.Empty,
            Artists = artists,
            AlbumName = item.Album?.Trim() ?? string.Empty,
            Isrc = string.IsNullOrWhiteSpace(item.Isrc) ? null : item.Isrc.Trim(),
            Duration = durationSeconds,
            Explicit = item.Explicit,
            Source = string.Empty,
            Id = string.Empty,
        };
    }

    private static string? GetNativeId(WishlistItem item, string sourceId) => sourceId switch
    {
        SourceIds.Qobuz => item.QobuzId,
        SourceIds.Tidal => item.TidalId,
        SourceIds.Deezer => item.DeezerId,
        _ => null,
    };

    private static string FormatTrackSummary(SongSearchObject track)
    {
        var artist = track.Artists?.Trim() ?? string.Empty;
        var title = track.Title?.Trim() ?? string.Empty;
        if (artist.Length > 0 && title.Length > 0)
            return $"{artist} - {title}";
        return title.Length > 0 ? title : artist.Length > 0 ? artist : track.Id;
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

    /// <summary>
    /// Synchronous, throttled <see cref="IProgress{ProgressData}"/> adapter that maps 0..100% transfer progress into
    /// the 15..90% protocol band without posting out-of-order ThreadPool callbacks after completion.
    /// </summary>
    private sealed class ThrottledDownloadProgress(long itemId, string sourceName, ProtocolWriter protocol) : IProgress<ProgressData>
    {
        private readonly object _gate = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _lastPercent = 15;
        private long _lastEmitMs = -1000;

        public void Report(ProgressData value)
        {
            if (value.percent is not { } fraction || !double.IsFinite(fraction))
                return;

            var clamped = Math.Clamp(fraction, 0d, 1d);
            var mapped = 15 + (int)Math.Round(clamped * 75d);

            lock (_gate)
            {
                var elapsed = _clock.ElapsedMilliseconds;
                if (mapped <= _lastPercent)
                    return;
                if (mapped < 90 && (mapped - _lastPercent) < 2 && (elapsed - _lastEmitMs) < 150)
                    return;

                _lastPercent = mapped;
                _lastEmitMs = elapsed;
            }

            protocol.Progress(itemId, $"Downloading ({sourceName})...", mapped);
        }
    }
}

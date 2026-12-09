using System.Globalization;
using FluentDL.Cli.Audio;
using FluentDL.Cli.Protocol;
using FluentDL.Core.Sources;
using FluentDL.Models;

namespace FluentDL.Cli.Pipeline;

public sealed record StreamExecutionResult(
    StreamResponse Response,
    int ExitCode,
    bool NoSourcesConnected = false);

/// <summary>
/// Implements Hydrate Player's <c>streamProviders</c> v1 pipeline for both <c>preview</c> and <c>smartShuffle</c> modes.
/// All diagnostics are written strictly to stderr; callers emit a single compact JSON line to stdout.
/// </summary>
public sealed class StreamPipeline
{
    public const long SmartShuffleDurationToleranceMs = 6000;
    public static readonly TimeSpan DefaultPerSourceTimeout = TimeSpan.FromSeconds(25);

    private static readonly HashSet<string> LosslessExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac",
        ".wav",
        ".alac",
        ".aiff",
    };

    private readonly IReadOnlyList<ISourceBackend> _backends;
    private readonly IYtDlpStreamClient? _ytdlp;
    private readonly TextWriter _diagnostics;
    private readonly TimeSpan _perSourceTimeout;

    public StreamPipeline(
        IReadOnlyList<ISourceBackend> backends,
        IYtDlpStreamClient? ytdlp,
        TextWriter diagnostics,
        TimeSpan? perSourceTimeout = null)
    {
        _backends = backends ?? throw new ArgumentNullException(nameof(backends));
        _ytdlp = ytdlp;
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _perSourceTimeout = perSourceTimeout ?? DefaultPerSourceTimeout;
    }

    public async Task<StreamResponse> ExecuteAsync(
        StreamRequest request,
        CliOptions options,
        CancellationToken ct) =>
        (await ExecuteWithOutcomeAsync(request, options, ct)).Response;

    public async Task<StreamExecutionResult> ExecuteWithOutcomeAsync(
        StreamRequest request,
        CliOptions options,
        CancellationToken ct,
        string? settingsHint = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);

        var mode = request.Mode?.Trim() ?? string.Empty;
        if (string.Equals(mode, "preview", StringComparison.OrdinalIgnoreCase))
        {
            var previewResponse = await ExecutePreviewAsync(request, options, ct);
            return new StreamExecutionResult(previewResponse, ExitCode: 0);
        }

        if (string.Equals(mode, "smartShuffle", StringComparison.OrdinalIgnoreCase))
            return await ExecuteSmartShuffleAsync(request, options, ct, settingsHint);

        LogDiag($"Unsupported stream mode '{mode}'.");
        return new StreamExecutionResult(StreamResponse.Miss(), ExitCode: 0);
    }

    private async Task<StreamResponse> ExecutePreviewAsync(
        StreamRequest request,
        CliOptions options,
        CancellationToken ct)
    {
        var wantsYoutube = options.PreferYtdlp
            || options.Sources.Any(s => string.Equals(s, SourceIds.YouTube, StringComparison.OrdinalIgnoreCase));
        if (!wantsYoutube)
        {
            LogDiag("Preview mode skipped: youtube is not in --sources and --prefer-ytdlp was not specified.");
            return StreamResponse.Miss();
        }

        if (_ytdlp is null || !_ytdlp.IsAvailable)
        {
            LogDiag("Preview mode skipped: yt-dlp.exe is not available.");
            return StreamResponse.Miss();
        }

        YtDlpPreviewResult? preview;
        try
        {
            preview = await _ytdlp.ResolvePreviewUrlAsync(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"yt-dlp preview lookup failed: {ex.Message}");
            return StreamResponse.Miss();
        }

        if (preview is null)
            return StreamResponse.Miss();

        if (!YtDlpStreamHelper.TryValidateHttpsUrl(preview.Url, out var validUrl))
        {
            LogDiag("yt-dlp preview returned a non-HTTPS URL; rejecting.");
            return StreamResponse.Miss();
        }

        var contentType = string.IsNullOrWhiteSpace(preview.ContentType)
            ? YtDlpStreamHelper.InferPreviewContentType(null, null, validUrl)
            : preview.ContentType.Trim();

        return StreamResponse.PreviewHit(validUrl, contentType, source: "YouTube", isFullTrack: true);
    }

    private async Task<StreamExecutionResult> ExecuteSmartShuffleAsync(
        StreamRequest request,
        CliOptions options,
        CancellationToken ct,
        string? settingsHint)
    {
        if (request.MaxBytes < 0)
        {
            LogDiag($"Invalid maxBytes value: {request.MaxBytes}.");
            return new StreamExecutionResult(StreamResponse.Miss(), ExitCode: 0);
        }

        if (!TryValidateOrCreateStagingDirectory(request.StagingDirectory, out var stagingDir, out var stageError))
        {
            LogDiag(stageError!);
            return new StreamExecutionResult(StreamResponse.Miss(), ExitCode: 0);
        }

        var seed = BuildSeed(request);
        var hasValidId =
            WishlistDownloadPipeline.TrySanitizeNativeId(request.TidalId, out _)
            || WishlistDownloadPipeline.TrySanitizeNativeId(request.DeezerId, out _)
            || WishlistDownloadPipeline.TrySanitizeNativeId(request.QobuzId, out _)
            || YtDlpStreamHelper.TrySanitizeVideoId(request.VideoId, out _);

        if (string.IsNullOrWhiteSpace(seed.Title)
            && string.IsNullOrWhiteSpace(seed.Isrc)
            && !hasValidId)
        {
            LogDiag("Stream request has no title, ISRC, native track ID, or videoId.");
            return new StreamExecutionResult(StreamResponse.Miss(), ExitCode: 0);
        }

        var backendById = new Dictionary<string, ISourceBackend>(StringComparer.OrdinalIgnoreCase);
        foreach (var backend in _backends)
            backendById.TryAdd(backend.Id, backend);

        var connectedCount = 0;
        Action onConnected = () => Interlocked.Increment(ref connectedCount);
        var applyPerSourceTimeout = options.Sources.Count > 1 && _perSourceTimeout > TimeSpan.Zero;

        foreach (var sourceId in options.Sources)
        {
            ct.ThrowIfCancellationRequested();
            backendById.TryGetValue(sourceId, out var backend);

            CancellationTokenSource? sourceCts = null;
            var sourceCt = ct;
            if (applyPerSourceTimeout)
            {
                sourceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sourceCts.CancelAfter(_perSourceTimeout);
                sourceCt = sourceCts.Token;
            }

            try
            {
                Task<StreamResponse?> sourceTask;
                if (string.Equals(sourceId, SourceIds.YouTube, StringComparison.OrdinalIgnoreCase))
                {
                    sourceTask = TryYouTubeSmartShuffleAsync(backend, request, seed, options, stagingDir, onConnected, sourceCt);
                }
                else if (backend is not null)
                {
                    sourceTask = TryMusicSourceSmartShuffleAsync(backend, request, seed, options, stagingDir, onConnected, sourceCt);
                }
                else
                {
                    LogDiag($"Source '{sourceId}' has no backend registered; skipping.");
                    sourceTask = Task.FromResult<StreamResponse?>(null);
                }

                StreamResponse? hit;
                try
                {
                    hit = sourceCts is not null
                        ? await sourceTask.WaitAsync(sourceCt)
                        : await sourceTask;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && sourceCts is { IsCancellationRequested: true })
                {
                    ObserveBackgroundTaskFaults(sourceTask);
                    LogDiag($"Source '{sourceId}' timed out after {_perSourceTimeout.TotalSeconds:0.#}s; moving to next source.");
                    hit = null;
                }

                if (hit is not null)
                    return new StreamExecutionResult(hit, ExitCode: 0);
            }
            finally
            {
                sourceCts?.Dispose();
            }
        }

        if (options.Sources.Count > 0 && Volatile.Read(ref connectedCount) == 0)
        {
            var reason = !string.IsNullOrWhiteSpace(settingsHint)
                ? $"No requested stream sources connected ({string.Join(", ", options.Sources)}). {settingsHint}"
                : $"No requested stream sources connected ({string.Join(", ", options.Sources)}). Sign in within FluentDL or disable this stream provider.";
            LogDiag(reason);
            return new StreamExecutionResult(StreamResponse.Miss(), ExitCode: 1, NoSourcesConnected: true);
        }

        return new StreamExecutionResult(StreamResponse.Miss(), ExitCode: 0);
    }

    private async Task<StreamResponse?> TryMusicSourceSmartShuffleAsync(
        ISourceBackend backend,
        StreamRequest request,
        SongSearchObject seed,
        CliOptions options,
        string stagingDir,
        Action onConnected,
        CancellationToken ct)
    {
        if (!await TryConnectBackendAsync(backend, ct))
            return null;

        onConnected();

        var failedTrackIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawNativeId = GetNativeId(request, backend.Id);
        if (!string.IsNullOrWhiteSpace(rawNativeId))
        {
            if (!WishlistDownloadPipeline.TrySanitizeNativeId(rawNativeId, out var nativeId))
            {
                LogDiag($"{backend.DisplayName} ignored invalid native ID.");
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
                    LogDiag($"{backend.DisplayName} native ID lookup failed ({ex.Message}); falling back to equivalent search.");
                }

                if (direct is not null)
                {
                    if (!IsCandidateDurationAcceptable(request.DurationMs, direct.Duration, out var durationMismatch))
                    {
                        failedTrackIds.Add(nativeId);
                        if (!string.IsNullOrWhiteSpace(direct.Id))
                            failedTrackIds.Add(direct.Id.Trim());

                        LogDiag($"{backend.DisplayName} native ID '{nativeId}' skipped before download ({durationMismatch}); trying equivalent search on {backend.DisplayName}.");
                    }
                    else
                    {
                        var nativeHit = await TryDownloadCandidateToStagingAsync(
                            backend, direct, request, options, stagingDir, isYouTube: false, videoId: null, ct);
                        if (nativeHit is not null)
                            return nativeHit;

                        failedTrackIds.Add(nativeId);
                        if (!string.IsNullOrWhiteSpace(direct.Id))
                            failedTrackIds.Add(direct.Id.Trim());

                        LogDiag($"{backend.DisplayName} native ID '{nativeId}' download failed; trying equivalent search on {backend.DisplayName}.");
                    }
                }
                else
                {
                    LogDiag($"{backend.DisplayName} native ID '{nativeId}' was unavailable; falling back to equivalent search.");
                }
            }
        }

        if (string.IsNullOrWhiteSpace(seed.Title) && string.IsNullOrWhiteSpace(seed.Isrc))
        {
            LogDiag($"{backend.DisplayName}: skipping equivalent search because request has neither title nor ISRC.");
            return null;
        }

        SongSearchObject? equivalent;
        try
        {
            var match = await backend.FindEquivalentAsync(seed, seed.Isrc, options.StrictIsrc, ct);
            equivalent = match.Track;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"{backend.DisplayName} match error: {ex.Message}");
            return null;
        }

        if (equivalent is null)
        {
            LogDiag($"{backend.DisplayName}: no match");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(equivalent.Id) && failedTrackIds.Contains(equivalent.Id.Trim()))
        {
            LogDiag($"{backend.DisplayName} equivalent search returned already-failed track ID '{equivalent.Id}'; skipping retry.");
            return null;
        }

        if (!IsCandidateDurationAcceptable(request.DurationMs, equivalent.Duration, out var eqDurationMismatch))
        {
            LogDiag($"{backend.DisplayName} match '{equivalent.Id}' skipped before download ({eqDurationMismatch}).");
            return null;
        }

        return await TryDownloadCandidateToStagingAsync(
            backend, equivalent, request, options, stagingDir, isYouTube: false, videoId: null, ct);
    }

    private async Task<StreamResponse?> TryYouTubeSmartShuffleAsync(
        ISourceBackend? backend,
        StreamRequest request,
        SongSearchObject seed,
        CliOptions options,
        string stagingDir,
        Action onConnected,
        CancellationToken ct)
    {
        if (IsYouTubeDisallowedForLossless(options, out var disallowReason))
        {
            LogDiag($"YouTube skipped: {disallowReason}");
            return null;
        }

        if (_ytdlp is { IsAvailable: true })
        {
            onConnected();
            YtDlpDownloadResult? ytResult = null;
            try
            {
                ytResult = await _ytdlp.DownloadToStagingAsync(request, stagingDir, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogDiag($"yt-dlp download error: {ex.Message}");
            }

            if (ytResult is not null)
            {
                var validated = ValidateYtDlpDownload(ytResult, request, stagingDir);
                if (validated is not null)
                    return validated;
            }

            if (backend is not null)
                LogDiag("yt-dlp did not produce a usable audio file; falling back to built-in YouTube source.");
        }
        else if (options.PreferYtdlp)
        {
            LogDiag("yt-dlp.exe was not found; falling back to built-in YouTube source.");
        }

        if (backend is null)
            return null;

        if (!await TryConnectBackendAsync(backend, ct))
            return null;

        onConnected();

        var failedTrackIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (YtDlpStreamHelper.TrySanitizeVideoId(request.VideoId, out var validVideoId))
        {
            SongSearchObject? direct = null;
            try
            {
                direct = await backend.ResolveNativeIdAsync(validVideoId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogDiag($"YouTube videoId lookup failed ({ex.Message}); falling back to search.");
            }

            if (direct is not null)
            {
                if (!IsCandidateDurationAcceptable(request.DurationMs, direct.Duration, out var ytDirectDurationMismatch))
                {
                    failedTrackIds.Add(validVideoId);
                    if (!string.IsNullOrWhiteSpace(direct.Id))
                        failedTrackIds.Add(direct.Id.Trim());

                    LogDiag($"YouTube videoId '{validVideoId}' skipped before download ({ytDirectDurationMismatch}); falling back to search.");
                }
                else
                {
                    var nativeHit = await TryDownloadCandidateToStagingAsync(
                        backend, direct, request, options, stagingDir, isYouTube: true, videoId: validVideoId, ct);
                    if (nativeHit is not null)
                        return nativeHit;

                    failedTrackIds.Add(validVideoId);
                    if (!string.IsNullOrWhiteSpace(direct.Id))
                        failedTrackIds.Add(direct.Id.Trim());
                }
            }
        }

        if (string.IsNullOrWhiteSpace(seed.Title) && string.IsNullOrWhiteSpace(seed.Isrc))
        {
            LogDiag("YouTube: skipping search because request has neither title nor ISRC.");
            return null;
        }

        SongSearchObject? equivalent;
        try
        {
            var match = await backend.FindEquivalentAsync(seed, seed.Isrc, options.StrictIsrc, ct);
            equivalent = match.Track;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"YouTube match error: {ex.Message}");
            return null;
        }

        if (equivalent is null)
        {
            LogDiag("YouTube: no match");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(equivalent.Id) && failedTrackIds.Contains(equivalent.Id.Trim()))
            return null;

        if (!IsCandidateDurationAcceptable(request.DurationMs, equivalent.Duration, out var ytEqDurationMismatch))
        {
            LogDiag($"YouTube match '{equivalent.Id}' skipped before download ({ytEqDurationMismatch}).");
            return null;
        }

        var resolvedVideoId = YtDlpStreamHelper.TrySanitizeVideoId(equivalent.Id, out var parsedId)
            ? parsedId
            : null;

        return await TryDownloadCandidateToStagingAsync(
            backend, equivalent, request, options, stagingDir, isYouTube: true, videoId: resolvedVideoId, ct);
    }

    private StreamResponse? ValidateYtDlpDownload(
        YtDlpDownloadResult ytResult,
        StreamRequest request,
        string stagingDir)
    {
        if (string.IsNullOrWhiteSpace(ytResult.FilePath)
            || !YtDlpStreamHelper.IsPathInsideDirectory(ytResult.FilePath, stagingDir))
        {
            LogDiag("yt-dlp download path is outside stagingDirectory or via reparse point; rejecting.");
            return null;
        }

        var fullPath = Path.GetFullPath(ytResult.FilePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length == 0 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            LogDiag("yt-dlp download file is missing, empty, or a reparse point.");
            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0)
                TryDeleteFile(fullPath);
            return null;
        }

        if (request.MaxBytes > 0 && info.Length > request.MaxBytes)
        {
            LogDiag($"yt-dlp download exceeded maxBytes ({info.Length} > {request.MaxBytes}); rejecting.");
            TryDeleteFile(fullPath);
            return null;
        }

        var finalVideoId = YtDlpStreamHelper.TrySanitizeVideoId(ytResult.VideoId, out var vid)
            ? vid
            : YtDlpStreamHelper.TrySanitizeVideoId(request.VideoId, out var reqVid)
                ? reqVid
                : null;

        return StreamResponse.SmartShuffleHit(
            path: fullPath,
            source: SourceIds.YouTube,
            codec: ytResult.Codec,
            bitrateKbps: ytResult.BitrateKbps,
            bitDepth: ytResult.BitDepth,
            sampleRate: ytResult.SampleRate,
            videoId: finalVideoId);
    }

    private async Task<StreamResponse?> TryDownloadCandidateToStagingAsync(
        ISourceBackend backend,
        SongSearchObject candidate,
        StreamRequest request,
        CliOptions options,
        string stagingDir,
        bool isYouTube,
        string? videoId,
        CancellationToken ct)
    {
        var attemptStem = Path.Combine(stagingDir, $"track-{backend.Id}-{Guid.NewGuid():N}");
        string? downloadedPath = null;
        var keepFile = false;

        try
        {
            if (isYouTube && backend is IYoutubeStreamBackend ytStreamBackend)
            {
                downloadedPath = await ytStreamBackend.DownloadStreamAsync(candidate, attemptStem, request.WebmPlayable, ct);
            }
            else
            {
                downloadedPath = await backend.DownloadAsync(candidate, attemptStem, options.Quality, progress: null, ct, preferCdLossless: true);
            }

            if (string.IsNullOrWhiteSpace(downloadedPath))
            {
                LogDiag($"{backend.DisplayName} download did not produce a file path.");
                return null;
            }

            if (!YtDlpStreamHelper.IsPathInsideDirectory(downloadedPath, stagingDir))
            {
                LogDiag($"{backend.DisplayName} wrote outside stagingDirectory or via reparse point; rejecting.");
                return null;
            }

            var fullPath = Path.GetFullPath(downloadedPath);
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length == 0 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                LogDiag($"{backend.DisplayName} download produced a missing, empty, or reparse-point file.");
                return null;
            }

            if (request.MaxBytes > 0 && info.Length > request.MaxBytes)
            {
                LogDiag($"{backend.DisplayName} download exceeded maxBytes ({info.Length} > {request.MaxBytes}); rejecting.");
                return null;
            }

            if (!isYouTube && !IsAcceptableMusicQuality(fullPath, options, out var qualityRejection))
            {
                LogDiag($"{backend.DisplayName} rejected: {qualityRejection}");
                return null;
            }

            var metadata = AudioMetadataReader.Read(fullPath, codecHint: null, fallbackDurationMs: request.DurationMs);
            keepFile = true;

            return StreamResponse.SmartShuffleHit(
                path: fullPath,
                source: backend.Id,
                codec: metadata.Codec,
                bitrateKbps: metadata.BitrateKbps,
                bitDepth: metadata.BitDepth,
                sampleRate: metadata.SampleRate,
                videoId: videoId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"{backend.DisplayName} download failed: {ex.Message}");
            return null;
        }
        finally
        {
            if (!keepFile)
            {
                if (!string.IsNullOrWhiteSpace(downloadedPath)
                    && YtDlpStreamHelper.IsPathInsideDirectory(downloadedPath, stagingDir))
                {
                    TryDeleteFile(downloadedPath);
                }

                CleanupStemFiles(stagingDir, Path.GetFileName(attemptStem));
            }
        }
    }

    internal static bool IsCandidateDurationAcceptable(
        int? requestDurationMs,
        string? candidateDurationRaw,
        out string? mismatchReason)
    {
        mismatchReason = null;
        if (requestDurationMs is not > 0)
            return true;

        if (!TryParseDurationMs(candidateDurationRaw, out var candidateDurationMs) || candidateDurationMs <= 0)
            return true;

        var diffMs = Math.Abs(requestDurationMs.Value - candidateDurationMs);
        if (diffMs <= SmartShuffleDurationToleranceMs)
            return true;

        mismatchReason = $"duration mismatch: expected {requestDurationMs.Value / 1000.0:0.#}s, candidate is {candidateDurationMs / 1000.0:0.#}s";
        return false;
    }

    internal static bool TryParseDurationMs(string? raw, out long durationMs)
    {
        durationMs = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && double.IsFinite(seconds)
            && seconds > 0)
        {
            durationMs = (long)Math.Round(seconds * 1000.0, MidpointRounding.AwayFromZero);
            return durationMs > 0;
        }

        if (trimmed.Contains(':')
            && TimeSpan.TryParseExact(
                trimmed,
                [@"m\:ss", @"mm\:ss", @"h\:mm\:ss", @"hh\:mm\:ss"],
                CultureInfo.InvariantCulture,
                out var ts)
            && ts.TotalMilliseconds > 0)
        {
            durationMs = (long)Math.Round(ts.TotalMilliseconds, MidpointRounding.AwayFromZero);
            return durationMs > 0;
        }

        return false;
    }

    private static void ObserveBackgroundTaskFaults(Task task)
    {
        if (!task.IsCompleted)
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    private async Task<bool> TryConnectBackendAsync(ISourceBackend backend, CancellationToken ct)
    {
        try
        {
            var outcome = await backend.ConnectAsync(dryRun: false, ct);
            if (outcome.Connected)
                return true;

            var detail = string.IsNullOrWhiteSpace(outcome.DiagnosticMessage) ? "not signed in" : outcome.DiagnosticMessage;
            LogDiag($"Source {backend.DisplayName} skipped: {detail}");
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDiag($"Source {backend.DisplayName} failed to connect: {ex.Message}");
            return false;
        }
    }

    internal static bool TryValidateOrCreateStagingDirectory(
        string? rawStagingDirectory,
        out string fullStagingDirectory,
        out string? error)
    {
        fullStagingDirectory = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(rawStagingDirectory))
        {
            error = "Missing stagingDirectory in smartShuffle stream request.";
            return false;
        }

        var trimmed = rawStagingDirectory.Trim();
        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathFullyQualified(trimmed))
        {
            error = "Invalid stagingDirectory: path must be fully qualified.";
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            error = $"Invalid stagingDirectory: {ex.Message}";
            return false;
        }

        if (File.Exists(normalized))
        {
            error = "Invalid stagingDirectory: path points to an existing file.";
            return false;
        }

        if (Directory.Exists(normalized))
        {
            fullStagingDirectory = normalized;
            return true;
        }

        if (YtDlpStreamHelper.IsPathInsideDirectory(normalized, Path.GetTempPath()))
        {
            try
            {
                Directory.CreateDirectory(normalized);
                fullStagingDirectory = normalized;
                return true;
            }
            catch (Exception ex)
            {
                error = $"Could not create stagingDirectory inside temp: {ex.Message}";
                return false;
            }
        }

        error = "Invalid stagingDirectory: directory does not exist and is outside system temp.";
        return false;
    }

    internal static bool IsYouTubeDisallowedForLossless(CliOptions options, out string? reason)
    {
        reason = null;
        if (options.Quality != CliQuality.Lossless || options.AllowLossy || options.PreferYtdlp)
            return false;

        var youtubeSoleSource = options.Sources.Count == 1
            && string.Equals(options.Sources[0], SourceIds.YouTube, StringComparison.OrdinalIgnoreCase);
        if (youtubeSoleSource)
            return false;

        reason = "YouTube only provides lossy audio (pass --allow-lossy, --prefer-ytdlp, or --sources youtube to accept it)";
        return true;
    }

    internal static bool IsAcceptableMusicQuality(string filePath, CliOptions options, out string? rejectionReason)
    {
        rejectionReason = null;
        if (options.Quality != CliQuality.Lossless || options.AllowLossy)
            return true;

        var ext = Path.GetExtension(filePath);
        if (LosslessExtensions.Contains(ext))
            return true;

        var label = string.IsNullOrWhiteSpace(ext) ? "unknown format" : ext.TrimStart('.').ToUpperInvariant();
        rejectionReason = $"lossy audio ({label}) rejected because --quality lossless was requested (pass --allow-lossy to allow)";
        return false;
    }

    public static SongSearchObject BuildSeed(StreamRequest request)
    {
        var artists = request.Artists is null
            ? string.Empty
            : string.Join(", ", request.Artists.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()));

        var durationSeconds = request.DurationMs is > 0
            ? ((int)Math.Round(request.DurationMs.Value / 1000.0)).ToString(CultureInfo.InvariantCulture)
            : "0";

        return new SongSearchObject
        {
            Title = request.Title?.Trim() ?? string.Empty,
            Artists = artists,
            AlbumName = request.Album?.Trim() ?? string.Empty,
            Isrc = string.IsNullOrWhiteSpace(request.Isrc) ? null : request.Isrc.Trim(),
            Duration = durationSeconds,
            Source = string.Empty,
            Id = string.Empty,
        };
    }

    private static string? GetNativeId(StreamRequest request, string sourceId) => sourceId switch
    {
        SourceIds.Tidal => request.TidalId,
        SourceIds.Deezer => request.DeezerId,
        SourceIds.Qobuz => request.QobuzId,
        _ => null,
    };

    private static void CleanupStemFiles(string directory, string stemPrefix)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, stemPrefix + ".*"))
                TryDeleteFile(file);
        }
        catch
        {
            // Ignore cleanup errors.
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

using FluentDL.Contracts.Sources;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.Sources;
using FluentDL.Models;
using FluentDL.Services.CustomSpotify;
using FluentDL.Services.Matching;
using FluentDL.Services.Sources;
using FluentDL.Services.Tidal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FluentDL.Cli.Pipeline;

public sealed record SourceConnectOutcome(bool Connected, string? DiagnosticMessage = null);

/// <summary>Unified adapter over a single FluentDL source for headless matching, downloading, and tagging.</summary>
public interface ISourceBackend
{
    string Id { get; }
    string DisplayName { get; }

    Task<SourceConnectOutcome> ConnectAsync(bool dryRun, CancellationToken ct);
    Task<SongSearchObject?> ResolveNativeIdAsync(string nativeId, CancellationToken ct);
    Task<MatchResult> FindEquivalentAsync(SongSearchObject seed, string? isrc, bool strictIsrc, CancellationToken ct);
    Task<SongSearchObject> PrepareForDownloadAsync(SongSearchObject track, CancellationToken ct);
    Task<string> DownloadAsync(SongSearchObject track, string pathWithoutExtension, CliQuality quality, IProgress<ProgressData>? progress, CancellationToken ct, bool preferCdLossless = false);
    Task WriteTagsAsync(string filePath, SongSearchObject track, CancellationToken ct);
}

/// <summary>Optional stream-optimized YouTube download hook (Opus/WebM or AAC/M4A without FLAC transcoding).</summary>
public interface IYoutubeStreamBackend
{
    Task<string> DownloadStreamAsync(SongSearchObject track, string pathWithoutExtension, bool webmPlayable, CancellationToken ct);
}

/// <summary>
/// Wires FluentDL's real <see cref="SourceRegistry"/>, source classes, and <see cref="TidalDownloadClient"/> via DI
/// so the CLI reuses FluentDL's exact matching, downloading, and tagging code with zero duplication.
/// </summary>
public static class FluentDLBackendFactory
{
    public static ServiceProvider BuildServiceProvider(ILocalSettingsService settings, IAudioConverter audioConverter)
    {
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(audioConverter);
        services.AddMemoryCache();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddHttpClient();
        services.AddSingleton<IClientTokenService, ClientTokenService>();
        services.AddHttpClient<ISpotifyISRCService, SpotifyISRCService>();
        services.AddSingleton<ISpotifyWebService, SpotifyWebService>();
        services.AddHttpClient(OpenAiCompatibleLlmTrackMatcher.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton<ILlmTrackMatcher>(sp => new OpenAiCompatibleLlmTrackMatcher(
            sp.GetRequiredService<ILocalSettingsService>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            diagnosticWarning: msg => Console.Error.WriteLine($"[fluentdl-cli] Warning: {msg}")));
        services.AddSource<SpotifySource>();
        services.AddSource<QobuzSource>();
        services.AddSource<DeezerSource>();
        services.AddSource<YoutubeSource>();
        services.AddSingleton<TidalDownloadClient>();
        services.AddSingleton<TidalApi>();
        services.AddSingleton<TidalPlaylistClient>();
        services.AddSource<TidalSource>();
        services.AddSingleton<SourceRegistry>();
        return services.BuildServiceProvider();
    }

    public static IReadOnlyList<ISourceBackend> CreateBackends(
        IServiceProvider provider,
        IReadOnlyList<string> requestedSourceIds)
    {
        var registry = provider.GetRequiredService<SourceRegistry>();
        var settings = provider.GetRequiredService<ILocalSettingsService>();
        var audioConverter = provider.GetRequiredService<IAudioConverter>();
        var tidalDownloads = provider.GetRequiredService<TidalDownloadClient>();

        var result = new List<ISourceBackend>(requestedSourceIds.Count);
        foreach (var id in requestedSourceIds)
        {
            switch (id)
            {
                case SourceIds.Qobuz:
                    result.Add(new QobuzBackend(provider.GetRequiredService<QobuzSource>(), settings));
                    break;
                case SourceIds.Tidal:
                    result.Add(new TidalBackend(provider.GetRequiredService<TidalSource>(), tidalDownloads, settings, audioConverter));
                    break;
                case SourceIds.Deezer:
                    result.Add(new DeezerBackend(provider.GetRequiredService<DeezerSource>()));
                    break;
                case SourceIds.YouTube:
                    result.Add(new YoutubeBackend(provider.GetRequiredService<YoutubeSource>(), settings, audioConverter));
                    break;
                default:
                    if (registry.TryGet<ISource>(id, out _))
                        throw new NotSupportedException($"Source '{id}' is not supported for CLI downloads.");
                    throw new ArgumentException($"Unknown source '{id}'.", nameof(requestedSourceIds));
            }
        }
        return result;
    }

    internal static DownloadQuality SelectQobuzDownloadQuality(CliQuality quality, int? savedQualityIndex, bool preferCdLossless)
    {
        if (quality == CliQuality.Mp3)
            return DownloadQuality.Mp3;

        // Cap stream downloads to 16-bit CD-quality FLAC (Qobuz format 6)
        // to keep transfers fast and within the caller's maxBytes buffer budget.
        if (preferCdLossless)
            return DownloadQuality.Lossless;

        // Preserve FluentDL's Hi-Res Qobuz quality (2 = 24/96, 3 = 24/192) when configured; otherwise use 16-bit FLAC.
        return savedQualityIndex is 2 or 3 ? DownloadQuality.Setting : DownloadQuality.Lossless;
    }

    internal static string SelectTidalDownloadQuality(CliQuality quality, string? currentQuality, bool preferCdLossless)
    {
        if (quality == CliQuality.Mp3)
            return "HIGH";

        if (preferCdLossless)
            return "LOSSLESS";

        return currentQuality is ("LOSSLESS" or "HI_RES_LOSSLESS") ? currentQuality : "LOSSLESS";
    }

    private sealed class QobuzBackend(QobuzSource source, ILocalSettingsService settings) : ISourceBackend
    {
        public string Id => SourceIds.Qobuz;
        public string DisplayName => source.Descriptor.DisplayName;

        public async Task<SourceConnectOutcome> ConnectAsync(bool dryRun, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var result = await source.ConnectAsync();
            return new SourceConnectOutcome(result.Connected && source.IsConnected, result.Message);
        }

        public Task<SongSearchObject?> ResolveNativeIdAsync(string nativeId, CancellationToken ct) =>
            source.GetAvailableTrackAsync(nativeId, ct);

        public Task<MatchResult> FindEquivalentAsync(SongSearchObject seed, string? isrc, bool strictIsrc, CancellationToken ct) =>
            source.FindEquivalentAsync(seed, isrc, ct, isrcOnly: strictIsrc);

        public Task<SongSearchObject> PrepareForDownloadAsync(SongSearchObject track, CancellationToken ct) =>
            Task.FromResult(track);

        public async Task<string> DownloadAsync(SongSearchObject track, string pathWithoutExtension, CliQuality quality, IProgress<ProgressData>? progress, CancellationToken ct, bool preferCdLossless = false)
        {
            ct.ThrowIfCancellationRequested();
            var savedIdx = quality == CliQuality.Lossless && !preferCdLossless
                ? await settings.ReadSettingAsync<int?>(SettingKeys.QobuzQuality)
                : null;
            var dlQuality = SelectQobuzDownloadQuality(quality, savedIdx, preferCdLossless);

            return await source.DownloadAsync(track, pathWithoutExtension, new DownloadRequest(dlQuality), progress);
        }

        public Task WriteTagsAsync(string filePath, SongSearchObject track, CancellationToken ct) =>
            source.WriteTagsAsync(filePath, track);
    }

    private sealed class TidalBackend(
        TidalSource source,
        TidalDownloadClient downloads,
        ILocalSettingsService settings,
        IAudioConverter audioConverter) : ISourceBackend
    {
        public string Id => SourceIds.Tidal;
        public string DisplayName => source.Descriptor.DisplayName;

        public async Task<SourceConnectOutcome> ConnectAsync(bool dryRun, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var catalog = await source.ConnectAsync();
            if (!catalog.Connected || !source.IsConnected)
                return new SourceConnectOutcome(false, catalog.Message ?? "TIDAL catalog sign-in failed.");

            if (dryRun)
                return new SourceConnectOutcome(true, catalog.Message);

            var downloadSession = await downloads.GetApiSessionAsync(ct);
            if (downloadSession is null)
                return new SourceConnectOutcome(false, "TIDAL has no download account sign-in saved in FluentDL settings.");

            if (!audioConverter.IsInitialized)
                return new SourceConnectOutcome(false, "TIDAL downloads require FFmpeg to remux audio streams.");

            return new SourceConnectOutcome(true, catalog.Message);
        }

        public Task<SongSearchObject?> ResolveNativeIdAsync(string nativeId, CancellationToken ct) =>
            source.GetTrackAsync(nativeId, ct);

        public Task<MatchResult> FindEquivalentAsync(SongSearchObject seed, string? isrc, bool strictIsrc, CancellationToken ct) =>
            source.FindEquivalentAsync(seed, isrc, ct, isrcOnly: strictIsrc);

        public async Task<SongSearchObject> PrepareForDownloadAsync(SongSearchObject track, CancellationToken ct)
        {
            // TIDAL search/ISRC results omit track numbers; fetch full track metadata just like DownloadService does.
            return await source.GetTrackAsync(track.Id, ct) ?? track;
        }

        public async Task<string> DownloadAsync(SongSearchObject track, string pathWithoutExtension, CliQuality quality, IProgress<ProgressData>? progress, CancellationToken ct, bool preferCdLossless = false)
        {
            ct.ThrowIfCancellationRequested();
            if (quality == CliQuality.Mp3)
            {
                await settings.SaveSettingAsync(SettingKeys.TidalDownloadQuality, "HIGH");
                var downloaded = await downloads.DownloadAsync(track.Id, pathWithoutExtension, progress, ct);
                if (!downloaded.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) && audioConverter.IsInitialized)
                {
                    var mp3Path = await audioConverter.CreateMp3Async(downloaded);
                    if (!string.IsNullOrWhiteSpace(mp3Path) && File.Exists(mp3Path))
                    {
                        try { File.Delete(downloaded); } catch { }
                        return mp3Path;
                    }
                }
                return downloaded;
            }

            var currentQuality = await settings.ReadSettingAsync<string>(SettingKeys.TidalDownloadQuality);
            var desiredQuality = SelectTidalDownloadQuality(quality, currentQuality, preferCdLossless);
            if (!string.Equals(currentQuality, desiredQuality, StringComparison.Ordinal))
                await settings.SaveSettingAsync(SettingKeys.TidalDownloadQuality, desiredQuality);

            return await downloads.DownloadAsync(track.Id, pathWithoutExtension, progress, ct);
        }

        public Task WriteTagsAsync(string filePath, SongSearchObject track, CancellationToken ct) =>
            source.WriteTagsAsync(filePath, track);
    }

    private sealed class DeezerBackend(DeezerSource source) : ISourceBackend
    {
        public string Id => SourceIds.Deezer;
        public string DisplayName => source.Descriptor.DisplayName;

        public async Task<SourceConnectOutcome> ConnectAsync(bool dryRun, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var result = await source.ConnectAsync();
            if (result.Connected && source.IsConnected)
                return new SourceConnectOutcome(true, result.Message);

            // Deezer's public catalog REST API works without an ARL for --dry-run matching.
            if (dryRun)
                return new SourceConnectOutcome(true, "Deezer catalog available without ARL (dry-run only).");

            return new SourceConnectOutcome(false, result.Message ?? "Deezer ARL is not configured.");
        }

        public Task<SongSearchObject?> ResolveNativeIdAsync(string nativeId, CancellationToken ct) =>
            source.GetReadableTrackAsync(nativeId, ct);

        public Task<MatchResult> FindEquivalentAsync(SongSearchObject seed, string? isrc, bool strictIsrc, CancellationToken ct) =>
            source.FindEquivalentAsync(seed, isrc, ct, isrcOnly: strictIsrc);

        public Task<SongSearchObject> PrepareForDownloadAsync(SongSearchObject track, CancellationToken ct) =>
            Task.FromResult(track);

        public Task<string> DownloadAsync(SongSearchObject track, string pathWithoutExtension, CliQuality quality, IProgress<ProgressData>? progress, CancellationToken ct, bool preferCdLossless = false)
        {
            ct.ThrowIfCancellationRequested();
            // Keep Allow128Fallback false so Lossless never transcodes 128 kbps MP3 into fake FLAC and Mp3 requests 320 kbps first.
            var request = quality == CliQuality.Mp3
                ? new DownloadRequest(DownloadQuality.Mp3, Allow128Fallback: false)
                : new DownloadRequest(DownloadQuality.Lossless, Allow128Fallback: false);

            return source.DownloadAsync(track, pathWithoutExtension, request, progress);
        }

        public Task WriteTagsAsync(string filePath, SongSearchObject track, CancellationToken ct) =>
            source.WriteTagsAsync(filePath, track);
    }

    private sealed class YoutubeBackend(
        YoutubeSource source,
        ILocalSettingsService settings,
        IAudioConverter audioConverter) : ISourceBackend, IYoutubeStreamBackend
    {
        public string Id => SourceIds.YouTube;
        public string DisplayName => source.Descriptor.DisplayName;

        public async Task<SourceConnectOutcome> ConnectAsync(bool dryRun, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (dryRun || audioConverter.IsInitialized)
                return new SourceConnectOutcome(true);

            var useYtdlp = await settings.ReadSettingAsync<bool>(SettingKeys.UseYtdlp);
            return useYtdlp
                ? new SourceConnectOutcome(true)
                : new SourceConnectOutcome(false, "YouTube downloads require FFmpeg (not found in settings, bundled folder, or PATH).");
        }

        public Task<SongSearchObject?> ResolveNativeIdAsync(string nativeId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return source.GetTrackAsync(nativeId);
        }

        public Task<MatchResult> FindEquivalentAsync(SongSearchObject seed, string? isrc, bool strictIsrc, CancellationToken ct)
        {
            if (strictIsrc)
                return Task.FromResult(new MatchResult(null, MatchKind.NotFound));

            return source.FindEquivalentAsync(seed, isrc, ct, isrcOnly: false);
        }

        public async Task<SongSearchObject> PrepareForDownloadAsync(SongSearchObject track, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(track.ReleaseDate))
                return await source.GetTrackAsync(track.Id) ?? track;
            return track;
        }

        public async Task<string> DownloadAsync(SongSearchObject track, string pathWithoutExtension, CliQuality quality, IProgress<ProgressData>? progress, CancellationToken ct, bool preferCdLossless = false)
        {
            ct.ThrowIfCancellationRequested();
            if (quality == CliQuality.Mp3)
            {
                var opusPath = await source.DownloadAsync(track, pathWithoutExtension, new DownloadRequest(DownloadQuality.AsServed), progress);
                if (!audioConverter.IsInitialized)
                    throw new InvalidOperationException("FFmpeg is required to convert YouTube audio to MP3.");

                var mp3Path = await audioConverter.CreateMp3Async(opusPath)
                    ?? throw new InvalidOperationException("FFmpeg failed to convert YouTube audio to MP3.");
                try { File.Delete(opusPath); } catch { }
                return mp3Path;
            }

            await settings.SaveSettingAsync(SettingKeys.YoutubeQuality, 1); // 1 = FLAC
            return await source.DownloadAsync(track, pathWithoutExtension, new DownloadRequest(DownloadQuality.Setting), progress);
        }

        public async Task<string> DownloadStreamAsync(SongSearchObject track, string pathWithoutExtension, bool webmPlayable, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!audioConverter.IsInitialized)
                throw new InvalidOperationException("YouTube fallback downloads require FFmpeg (not found in settings, bundled folder, or PATH).");

            await settings.SaveSettingAsync(SettingKeys.UseYtdlp, false);
            await settings.SaveSettingAsync(SettingKeys.YoutubeQuality, webmPlayable ? 0 : 2);
            return await source.DownloadAsync(track, pathWithoutExtension, new DownloadRequest(DownloadQuality.Setting), progress: null);
        }

        public Task WriteTagsAsync(string filePath, SongSearchObject track, CancellationToken ct) =>
            source.WriteTagsAsync(filePath, track);
    }
}

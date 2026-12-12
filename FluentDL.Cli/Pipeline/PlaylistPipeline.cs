using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentDL.Cli.Protocol;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.Sources;
using FluentDL.Models;
using FluentDL.Services;
using FluentDL.Services.Playlists;
using FluentDL.Services.Sources;
using Microsoft.Extensions.DependencyInjection;

namespace FluentDL.Cli.Pipeline;

public sealed record ResolvedPlaylistTarget(
    string Source,
    string? Id,
    string CanonicalUrl,
    string? NameHint);

public sealed record PlaylistTargetResolution(
    ResolvedPlaylistTarget? Target,
    string? Error)
{
    public bool IsSuccess => Target is not null && Error is null;
}

/// <summary>Validates and normalizes playlist URLs, URIs, and <c>(source, id)</c> pairs.</summary>
public static partial class PlaylistTargetResolver
{
    private const int MaxUrlLength = 2048;

    [GeneratedRegex(@"^spotify:playlist:(?<id>[A-Za-z0-9]{22})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpotifyUriRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{2,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex YoutubePlaylistIdRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex LocaleSegmentRegex();

    public static PlaylistTargetResolution Resolve(string? url, string? source, string? id, string? nameHint = null)
    {
        var cleanName = string.IsNullOrWhiteSpace(nameHint) ? null : nameHint.Trim();
        var hasUrl = !string.IsNullOrWhiteSpace(url);
        var hasSource = !string.IsNullOrWhiteSpace(source);
        var hasId = !string.IsNullOrWhiteSpace(id);

        if (!hasUrl && !hasSource && !hasId)
            return new PlaylistTargetResolution(null, "Provide either a playlist URL (--url / 'url') or both source and id (--source + --id / 'source' + 'id').");

        if (hasUrl)
            return ResolveUrl(url!.Trim(), cleanName);

        if (!hasSource || !hasId)
            return new PlaylistTargetResolution(null, "Both --source and --id are required when --url is not provided.");

        return ResolveSourceAndId(source!.Trim(), id!.Trim(), cleanName);
    }

    public static PlaylistTargetResolution ResolveSourceAndId(string source, string id, string? nameHint = null)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl))
            return new PlaylistTargetResolution(null, "Playlist ID is empty or contains invalid characters.");

        var normalizedSource = source.Trim().ToLowerInvariant();
        switch (normalizedSource)
        {
            case SourceIds.Spotify:
                if (!IsValidSpotifyId(id))
                    return new PlaylistTargetResolution(null, $"Invalid Spotify playlist ID '{id}'. Expected a 22-character alphanumeric ID.");
                return Success(SourceIds.Spotify, id, $"https://open.spotify.com/playlist/{id}", nameHint);

            case SourceIds.Tidal:
                if (!Guid.TryParse(id, out var tidalGuid))
                    return new PlaylistTargetResolution(null, $"Invalid TIDAL playlist ID '{id}'. Expected a UUID.");
                var normalizedGuid = tidalGuid.ToString("D");
                return Success(SourceIds.Tidal, normalizedGuid, $"https://tidal.com/browse/playlist/{normalizedGuid}", nameHint);

            case SourceIds.Qobuz:
                if (!IsValidPositiveDigits(id))
                    return new PlaylistTargetResolution(null, $"Invalid Qobuz playlist ID '{id}'. Expected a numeric ID.");
                return Success(SourceIds.Qobuz, id, $"https://play.qobuz.com/playlist/{id}", nameHint);

            case SourceIds.Deezer:
                if (!IsValidPositiveDigits(id))
                    return new PlaylistTargetResolution(null, $"Invalid Deezer playlist ID '{id}'. Expected a numeric ID.");
                return Success(SourceIds.Deezer, id, $"https://www.deezer.com/playlist/{id}", nameHint);

            case SourceIds.YouTube:
                if (!YoutubePlaylistIdRegex().IsMatch(id))
                    return new PlaylistTargetResolution(null, $"Invalid YouTube playlist ID '{id}'.");
                return Success(SourceIds.YouTube, id, $"https://www.youtube.com/playlist?list={id}", nameHint);

            default:
                return new PlaylistTargetResolution(null, $"Unsupported playlist source '{source}'. Supported: spotify, tidal, qobuz, deezer, youtube.");
        }
    }

    public static PlaylistTargetResolution ResolveUrl(string rawUrl, string? nameHint = null)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return new PlaylistTargetResolution(null, "Playlist URL is empty.");

        if (rawUrl.Length > MaxUrlLength || rawUrl.Any(char.IsControl))
            return new PlaylistTargetResolution(null, "Playlist URL is too long or contains invalid control characters.");

        var spotifyUriMatch = SpotifyUriRegex().Match(rawUrl);
        if (spotifyUriMatch.Success)
        {
            var spotifyId = spotifyUriMatch.Groups["id"].Value;
            return Success(SourceIds.Spotify, spotifyId, $"https://open.spotify.com/playlist/{spotifyId}", nameHint);
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            return new PlaylistTargetResolution(null, $"Invalid URL '{rawUrl}'.");

        if (uri.Scheme is not ("https" or "http"))
            return new PlaylistTargetResolution(null, "Playlist URL must use http or https.");

        if (!string.IsNullOrEmpty(uri.UserInfo))
            return new PlaylistTargetResolution(null, "Playlist URL must not contain credentials.");

        var host = uri.Host.ToLowerInvariant();
        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Spotify: open.spotify.com/playlist/{id}, open.spotify.com/intl-en/playlist/{id}, open.spotify.com/user/{u}/playlist/{id}
        if (host == "open.spotify.com")
        {
            string? id = null;
            if (segments.Length == 2 && IsSegment(segments[0], "playlist"))
                id = segments[1];
            else if (segments.Length == 3 && segments[0].StartsWith("intl-", StringComparison.OrdinalIgnoreCase) && IsSegment(segments[1], "playlist"))
                id = segments[2];
            else if (segments.Length == 4 && IsSegment(segments[0], "user") && IsSegment(segments[2], "playlist"))
                id = segments[3];

            if (id is not null && IsValidSpotifyId(id))
                return Success(SourceIds.Spotify, id, $"https://open.spotify.com/playlist/{id}", nameHint);

            return new PlaylistTargetResolution(null, "Only Spotify playlist URLs (open.spotify.com/playlist/...) are supported.");
        }

        // TIDAL: tidal.com/playlist/{uuid}[/u], tidal.com/browse/playlist/{uuid}[/u], www.tidal.com/..., listen.tidal.com/...
        if (host is "tidal.com" or "www.tidal.com" or "listen.tidal.com")
        {
            var tidalSegments = segments.Length >= 3 && IsSegment(segments[^1], "u")
                ? segments[..^1]
                : segments;
            string? id = null;
            if (tidalSegments.Length == 2 && IsSegment(tidalSegments[0], "playlist"))
                id = tidalSegments[1];
            else if (tidalSegments.Length == 3 && IsSegment(tidalSegments[0], "browse") && IsSegment(tidalSegments[1], "playlist"))
                id = tidalSegments[2];

            if (id is not null && Guid.TryParse(id, out var guid))
            {
                var normalizedGuid = guid.ToString("D");
                return Success(SourceIds.Tidal, normalizedGuid, $"https://tidal.com/browse/playlist/{normalizedGuid}", nameHint);
            }

            return new PlaylistTargetResolution(null, "Only TIDAL playlist URLs (tidal.com/browse/playlist/...) are supported.");
        }

        // Qobuz: play.qobuz.com/playlist/{id}, open.qobuz.com/playlist/{id}, www.qobuz.com[/locale]/playlist/{id}
        if (host is "play.qobuz.com" or "open.qobuz.com" or "www.qobuz.com")
        {
            string? id = null;
            if (segments.Length == 2 && IsSegment(segments[0], "playlist"))
                id = segments[1];
            else if (segments.Length == 3 && LocaleSegmentRegex().IsMatch(segments[0]) && IsSegment(segments[1], "playlist"))
                id = segments[2];

            if (id is not null && IsValidPositiveDigits(id))
                return Success(SourceIds.Qobuz, id, $"https://play.qobuz.com/playlist/{id}", nameHint);

            return new PlaylistTargetResolution(null, "Only Qobuz playlist URLs (play.qobuz.com/playlist/...) are supported.");
        }

        // Deezer: www.deezer.com[/locale]/playlist/{id}, deezer.com[/locale]/playlist/{id}, or short links
        if (host is "www.deezer.com" or "deezer.com")
        {
            string? id = null;
            if (segments.Length == 2 && IsSegment(segments[0], "playlist"))
                id = segments[1];
            else if (segments.Length == 3 && LocaleSegmentRegex().IsMatch(segments[0]) && IsSegment(segments[1], "playlist"))
                id = segments[2];

            if (id is not null && IsValidPositiveDigits(id))
                return Success(SourceIds.Deezer, id, $"https://www.deezer.com/playlist/{id}", nameHint);

            return new PlaylistTargetResolution(null, "Only Deezer playlist URLs (www.deezer.com/playlist/...) are supported.");
        }

        if (host is "deezer.page.link" or "dzr.page.link" or "link.deezer.com")
        {
            if (segments.Length == 0)
                return new PlaylistTargetResolution(null, "Incomplete Deezer share link.");

            var upgraded = new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri;
            return Success(SourceIds.Deezer, null, upgraded, nameHint);
        }

        // YouTube / YouTube Music: youtube.com/playlist?list={id}, www.youtube.com/playlist?list={id}, music.youtube.com/playlist?list={id}
        if (host is "www.youtube.com" or "youtube.com" or "music.youtube.com")
        {
            if (segments.Length == 1 && IsSegment(segments[0], "playlist")
                && TryGetQueryParameter(uri.Query, "list", out var listId)
                && YoutubePlaylistIdRegex().IsMatch(listId))
            {
                var canonicalHost = host == "music.youtube.com" ? "music.youtube.com" : "www.youtube.com";
                return Success(SourceIds.YouTube, listId, $"https://{canonicalHost}/playlist?list={listId}", nameHint);
            }

            return new PlaylistTargetResolution(null, "Only YouTube playlist URLs (youtube.com/playlist?list=... or music.youtube.com/playlist?list=...) are supported.");
        }

        return new PlaylistTargetResolution(null, "Unsupported URL. Supported playlist sources: Spotify, TIDAL, Qobuz, Deezer, and YouTube.");
    }

    private static PlaylistTargetResolution Success(string source, string? id, string canonicalUrl, string? nameHint) =>
        new(new ResolvedPlaylistTarget(source, id, canonicalUrl, nameHint), null);

    private static bool IsSegment(string segment, string expected) =>
        string.Equals(segment, expected, StringComparison.OrdinalIgnoreCase);

    private static bool IsValidSpotifyId(string id) =>
        id.Length == 22 && id.All(char.IsAsciiLetterOrDigit);

    private static bool IsValidPositiveDigits(string id) =>
        id.Length > 0 && id.All(char.IsAsciiDigit) && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var num) && num > 0;

    private static bool TryGetQueryParameter(string query, string key, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrEmpty(query))
            return false;

        var trimmed = query[0] == '?' ? query[1..] : query;
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var rawKey = eq >= 0 ? pair[..eq] : pair;
            if (!string.Equals(Uri.UnescapeDataString(rawKey), key, StringComparison.OrdinalIgnoreCase))
                continue;

            var rawVal = eq >= 0 ? pair[(eq + 1)..] : string.Empty;
            var decoded = Uri.UnescapeDataString(rawVal).Trim();
            if (decoded.Length > 0)
            {
                value = decoded;
                return true;
            }
        }

        return false;
    }
}

/// <summary>Thin adapter over a FluentDL source for playlist listing and reading.</summary>
public interface IPlaylistSourceBackend
{
    string Id { get; }
    string DisplayName { get; }
    bool SupportsOwnedListing { get; }

    Task<(bool HasCredentials, string? MissingReason)> CheckOwnedCredentialsAsync(CancellationToken ct);
    Task<SourceConnectOutcome> ConnectAsync(CancellationToken ct);
    Task<bool> CanListOwnedAsync(CancellationToken ct);
    Task<IReadOnlyList<OwnedPlaylist>> GetOwnedPlaylistsAsync(CancellationToken ct);
    Task AddTracksFromUrlAsync(ICollection<SongSearchObject> results, string url, UrlStatusUpdateCallback? status, CancellationToken ct);
}

/// <summary>Creates <see cref="IPlaylistSourceBackend"/> adapters backed directly by FluentDL's <see cref="SourceRegistry"/>.</summary>
public static class FluentDLPlaylistBackendFactory
{
    public static IReadOnlyDictionary<string, IPlaylistSourceBackend> CreateBackends(IServiceProvider provider)
    {
        var registry = provider.GetRequiredService<SourceRegistry>();
        var settings = provider.GetRequiredService<ILocalSettingsService>();

        var result = new Dictionary<string, IPlaylistSourceBackend>(StringComparer.OrdinalIgnoreCase);
        foreach (var linkSource in registry.All<ILinkSource>())
        {
            var id = linkSource.Descriptor.Id;
            if (id is not (SourceIds.Spotify or SourceIds.Tidal or SourceIds.Qobuz or SourceIds.Deezer or SourceIds.YouTube))
                continue;

            registry.TryGet<ISourceSession>(id, out var session);
            registry.TryGet<IPlaylistWriter>(id, out var writer);
            result[id] = new RegistryPlaylistBackend(linkSource, session, writer, settings);
        }

        return result;
    }

    private sealed class RegistryPlaylistBackend(
        ILinkSource linkSource,
        ISourceSession? session,
        IPlaylistWriter? writer,
        ILocalSettingsService settings) : IPlaylistSourceBackend
    {
        public string Id => linkSource.Descriptor.Id;
        public string DisplayName => linkSource.Descriptor.DisplayName;
        public bool SupportsOwnedListing => writer is not null;

        public async Task<(bool HasCredentials, string? MissingReason)> CheckOwnedCredentialsAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            switch (Id)
            {
                case SourceIds.Spotify:
                {
                    var clientId = await settings.ReadSettingAsync<string>(SettingKeys.SpotifyClientId);
                    var clientSecret = await settings.ReadSettingAsync<string>(SettingKeys.SpotifyClientSecret);
                    var userSession = await settings.ReadSettingAsync<string>(SettingKeys.SpotifyUserSession);
                    if (string.IsNullOrWhiteSpace(clientId)
                        || string.IsNullOrWhiteSpace(clientSecret)
                        || !SecretStorage.CanReadOnCurrentPlatform(userSession))
                        return (false, "Spotify user sign-in is not configured in FluentDL settings.");
                    return (true, null);
                }

                case SourceIds.Tidal:
                {
                    var downloadSession = await settings.ReadSettingAsync<string>(SettingKeys.TidalDownloadSession);
                    if (!SecretStorage.CanReadOnCurrentPlatform(downloadSession))
                        return (false, "TIDAL account sign-in is not configured in FluentDL settings.");
                    return (true, null);
                }

                case SourceIds.Qobuz:
                {
                    var qobuzId = await settings.ReadSettingAsync<string>(SettingKeys.QobuzId);
                    var qobuzToken = await settings.ReadSettingAsync<string>(SettingKeys.QobuzToken);
                    if (string.IsNullOrWhiteSpace(qobuzId) || string.IsNullOrWhiteSpace(qobuzToken))
                        return (false, "Qobuz sign-in is not configured in FluentDL settings.");
                    return (true, null);
                }

                case SourceIds.Deezer:
                {
                    var arl = await settings.ReadSettingAsync<string>(SettingKeys.DeezerArl);
                    if (string.IsNullOrWhiteSpace(arl))
                        return (false, "Deezer ARL is not configured in FluentDL settings.");
                    return (true, null);
                }

                default:
                    return (false, $"{DisplayName} does not support listing owned playlists.");
            }
        }

        public async Task<SourceConnectOutcome> ConnectAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (session is null)
                return new SourceConnectOutcome(true);

            var outcome = await session.ConnectAsync();
            return new SourceConnectOutcome(outcome.Connected && session.IsConnected, outcome.Message);
        }

        public Task<bool> CanListOwnedAsync(CancellationToken ct)
        {
            if (writer is null)
                return Task.FromResult(false);
            return writer.CanCreatePlaylistAsync(ct);
        }

        public Task<IReadOnlyList<OwnedPlaylist>> GetOwnedPlaylistsAsync(CancellationToken ct)
        {
            if (writer is null)
                return Task.FromResult<IReadOnlyList<OwnedPlaylist>>([]);
            return writer.GetOwnedPlaylistsAsync(ct);
        }

        public Task AddTracksFromUrlAsync(ICollection<SongSearchObject> results, string url, UrlStatusUpdateCallback? status, CancellationToken ct) =>
            linkSource.AddFromLinkAsync(results, url, new LinkRequest(IsFirstPage: true, new PageRequest(0, 50), AlbumMode: false), status, ct);
    }
}

public sealed record PlaylistReadExecutionResult(
    PlaylistTracksResponse Response,
    int ExitCode);

/// <summary>Executes <c>playlists list</c> and <c>playlists tracks</c> directly over FluentDL sources.</summary>
public sealed class PlaylistPipeline
{
    internal const int JsonlTrackChunkSize = 25;

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    private readonly IReadOnlyDictionary<string, IPlaylistSourceBackend> _backends;
    private readonly TextWriter _stderr;
    private readonly Func<string, CancellationToken, Task<string?>> _resolveSpotifyTitleAsync;

    public PlaylistPipeline(
        IReadOnlyDictionary<string, IPlaylistSourceBackend> backends,
        TextWriter stderr,
        Func<string, CancellationToken, Task<string?>>? resolveSpotifyTitleAsync = null)
    {
        _backends = backends ?? throw new ArgumentNullException(nameof(backends));
        _stderr = stderr ?? throw new ArgumentNullException(nameof(stderr));
        _resolveSpotifyTitleAsync = resolveSpotifyTitleAsync ?? FetchSpotifyOEmbedTitleAsync;
    }

    public async Task<PlaylistListResponse> ListOwnedAsync(
        IReadOnlyList<string> requestedSources,
        string? settingsHint,
        CancellationToken ct)
    {
        var tasks = requestedSources.Select(sourceId => ListSingleSourceAsync(sourceId, ct)).ToArray();
        var outcomes = await Task.WhenAll(tasks);

        var statuses = new List<PlaylistSourceStatusDto>(outcomes.Length);
        var playlists = new List<PlaylistSummaryDto>();

        foreach (var (status, items) in outcomes)
        {
            statuses.Add(status);
            playlists.AddRange(items);
        }

        return new PlaylistListResponse
        {
            Ok = true,
            Sources = statuses,
            Playlists = playlists,
            Warning = settingsHint,
        };
    }

    private async Task<(PlaylistSourceStatusDto Status, IReadOnlyList<PlaylistSummaryDto> Items)> ListSingleSourceAsync(
        string sourceId,
        CancellationToken ct)
    {
        if (!_backends.TryGetValue(sourceId, out var backend) || !backend.SupportsOwnedListing)
        {
            return (new PlaylistSourceStatusDto(sourceId, Connected: false, PlaylistAccess: false, Count: 0, Message: $"Source '{sourceId}' does not support owned playlists."), []);
        }

        try
        {
            var (hasCredentials, missingReason) = await backend.CheckOwnedCredentialsAsync(ct);
            if (!hasCredentials)
            {
                return (new PlaylistSourceStatusDto(backend.Id, Connected: false, PlaylistAccess: false, Count: 0, Message: missingReason), []);
            }

            var connect = await backend.ConnectAsync(ct);
            if (!connect.Connected)
            {
                var msg = string.IsNullOrWhiteSpace(connect.DiagnosticMessage)
                    ? $"{backend.DisplayName} sign-in failed."
                    : connect.DiagnosticMessage;
                return (new PlaylistSourceStatusDto(backend.Id, Connected: false, PlaylistAccess: false, Count: 0, Message: msg), []);
            }

            if (!await backend.CanListOwnedAsync(ct))
            {
                return (new PlaylistSourceStatusDto(backend.Id, Connected: true, PlaylistAccess: false, Count: 0, Message: $"{backend.DisplayName} account is not authorized to read owned playlists."), []);
            }

            var owned = await backend.GetOwnedPlaylistsAsync(ct);
            var summaries = owned
                .Select(p => new PlaylistSummaryDto(backend.Id, p.Id, p.Name, p.Url.AbsoluteUri))
                .ToArray();

            return (new PlaylistSourceStatusDto(backend.Id, Connected: true, PlaylistAccess: true, Count: summaries.Length), summaries);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (PlaylistWriteRejected ex)
        {
            _stderr.WriteLine($"[fluentdl-cli] {backend.DisplayName} playlists skipped: {ex.Message}");
            return (new PlaylistSourceStatusDto(backend.Id, Connected: false, PlaylistAccess: false, Count: 0, Message: ex.Message), []);
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"[fluentdl-cli] {backend.DisplayName} playlists error: {ex.Message}");
            return (new PlaylistSourceStatusDto(backend.Id, Connected: false, PlaylistAccess: false, Count: 0, Message: ex.Message), []);
        }
    }

    public async Task<PlaylistReadExecutionResult> ReadTracksAsync(
        ResolvedPlaylistTarget target,
        PlaylistProtocolWriter? jsonlWriter,
        CancellationToken ct)
    {
        if (!_backends.TryGetValue(target.Source, out var backend))
        {
            var msg = $"Playlist source '{target.Source}' is not registered.";
            jsonlWriter?.Error(msg, signInRequired: false, target.Source, target.Id, target.CanonicalUrl);
            return new PlaylistReadExecutionResult(
                PlaylistTracksResponse.Failure(msg, signInRequired: false, target.Source, target.Id, target.CanonicalUrl, target.NameHint),
                ExitCode: 1);
        }

        jsonlWriter?.Status($"Connecting to {backend.DisplayName}...");

        try
        {
            var connect = await backend.ConnectAsync(ct);
            if (!connect.Connected && !string.IsNullOrWhiteSpace(connect.DiagnosticMessage))
                _stderr.WriteLine($"[fluentdl-cli] {backend.DisplayName} connect note: {connect.DiagnosticMessage}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Keep going so public-API fallbacks (e.g. Deezer/Qobuz without user login) still run.
            _stderr.WriteLine($"[fluentdl-cli] {backend.DisplayName} connect warning: {ex.Message}");
        }

        var resolvedName = target.NameHint;
        var emittedName = (string?)null;
        var incomplete = false;
        string? lastWarning = null;
        string? lastError = null;

        void MaybeEmitPlaylistHeader(bool force = false)
        {
            if (jsonlWriter is null)
                return;
            if (!force && string.Equals(emittedName, resolvedName, StringComparison.Ordinal))
                return;
            emittedName = resolvedName;
            jsonlWriter.Playlist(target.Source, target.Id, target.CanonicalUrl, resolvedName);
        }

        if (!string.IsNullOrWhiteSpace(resolvedName))
            MaybeEmitPlaylistHeader(force: true);

        UrlStatusUpdateCallback statusCallback = (level, message, _) =>
        {
            var plain = ExtractPlainStatus(message);
            var candidateName = TryExtractPlaylistName(message, target.CanonicalUrl, target.Id);
            if (candidateName is not null && !string.Equals(candidateName, resolvedName, StringComparison.Ordinal))
            {
                resolvedName = candidateName;
                MaybeEmitPlaylistHeader();
            }

            if (string.IsNullOrWhiteSpace(plain))
                return;

            switch (level)
            {
                case StatusLevel.Error:
                    lastError = plain;
                    _stderr.WriteLine($"[fluentdl-cli] {plain}");
                    break;
                case StatusLevel.Warning:
                    lastWarning = plain;
                    if (LooksIncomplete(plain))
                        incomplete = true;
                    _stderr.WriteLine($"[fluentdl-cli] {plain}");
                    break;
                case StatusLevel.Informational:
                    jsonlWriter?.Status(plain);
                    break;
            }
        };

        var collector = new StreamingTrackCollector(target.Source, jsonlWriter, JsonlTrackChunkSize);

        try
        {
            await backend.AddTracksFromUrlAsync(collector, target.CanonicalUrl, statusCallback, ct);
            collector.Flush();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (SourceSignInRequiredException ex)
        {
            collector.Flush();
            jsonlWriter?.Error(ex.Message, signInRequired: true, target.Source, target.Id, target.CanonicalUrl);
            return new PlaylistReadExecutionResult(
                PlaylistTracksResponse.Failure(ex.Message, signInRequired: true, target.Source, target.Id, target.CanonicalUrl, resolvedName),
                ExitCode: 1);
        }
        catch (Exception ex)
        {
            collector.Flush();
            var signIn = LooksLikeSignInRequired(ex.Message);
            jsonlWriter?.Error(ex.Message, signInRequired: signIn, target.Source, target.Id, target.CanonicalUrl);
            return new PlaylistReadExecutionResult(
                PlaylistTracksResponse.Failure(ex.Message, signInRequired: signIn, target.Source, target.Id, target.CanonicalUrl, resolvedName),
                ExitCode: 1);
        }

        if (collector.Tracks.Count == 0 && !string.IsNullOrWhiteSpace(lastError))
        {
            var signIn = LooksLikeSignInRequired(lastError);
            jsonlWriter?.Error(lastError, signInRequired: signIn, target.Source, target.Id, target.CanonicalUrl);
            return new PlaylistReadExecutionResult(
                PlaylistTracksResponse.Failure(lastError, signInRequired: signIn, target.Source, target.Id, target.CanonicalUrl, resolvedName),
                ExitCode: 1);
        }

        // Best-effort title lookup for anonymous public Spotify playlists (GraphQL fetchPlaylistContents omits the title).
        if (string.IsNullOrWhiteSpace(resolvedName)
            && target.Source == SourceIds.Spotify
            && collector.Tracks.Count > 0)
        {
            try
            {
                var oembedTitle = await _resolveSpotifyTitleAsync(target.CanonicalUrl, ct);
                if (!string.IsNullOrWhiteSpace(oembedTitle))
                {
                    resolvedName = oembedTitle.Trim();
                    MaybeEmitPlaylistHeader();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _stderr.WriteLine($"[fluentdl-cli] Spotify oEmbed title lookup skipped: {ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(lastError))
        {
            incomplete = true;
            lastWarning ??= lastError;
        }

        var response = new PlaylistTracksResponse
        {
            Ok = true,
            Source = target.Source,
            Id = target.Id,
            Url = target.CanonicalUrl,
            Name = resolvedName,
            Count = collector.Tracks.Count,
            Incomplete = incomplete,
            Warning = lastWarning,
            SignInRequired = false,
            Error = null,
            Tracks = collector.Tracks,
        };

        jsonlWriter?.Done(target.Source, target.Id, target.CanonicalUrl, resolvedName, response.Count, response.Incomplete, response.Warning);
        return new PlaylistReadExecutionResult(response, ExitCode: 0);
    }

    internal static string ExtractPlainStatus(string? markup)
    {
        if (string.IsNullOrWhiteSpace(markup))
            return string.Empty;

        var parts = StatusMarkup.Parse(markup);
        var joined = string.Concat(parts.Select(p => p.Text));
        return Regex.Replace(joined, @"\s+", " ").Trim();
    }

    internal static string? TryExtractPlaylistName(string? markup, string canonicalUrl, string? playlistId)
    {
        if (string.IsNullOrWhiteSpace(markup))
            return null;

        foreach (var part in StatusMarkup.Parse(markup))
        {
            if (part.Link is null)
                continue;

            var text = part.Text.Trim();
            if (text.Length == 0)
                continue;
            if (string.Equals(text, "playlist", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(text, canonicalUrl, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrWhiteSpace(playlistId) && string.Equals(text, playlistId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                continue;

            return text;
        }

        return null;
    }

    private static bool LooksIncomplete(string message) =>
        message.Contains("incomplete", StringComparison.OrdinalIgnoreCase)
        || message.Contains("could not finish", StringComparison.OrdinalIgnoreCase)
        || message.Contains("could not be loaded", StringComparison.OrdinalIgnoreCase)
        || message.Contains("could not load metadata", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeSignInRequired(string message) =>
        message.Contains("private", StringComparison.OrdinalIgnoreCase)
        || message.Contains("sign in", StringComparison.OrdinalIgnoreCase)
        || message.Contains("ARL", StringComparison.Ordinal);

    private static async Task<string?> FetchSpotifyOEmbedTitleAsync(string playlistUrl, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        var endpoint = "https://open.spotify.com/oembed?url=" + Uri.EscapeDataString(playlistUrl);
        using var response = await SharedHttp.GetAsync(endpoint, cts.Token);
        if (!response.IsSuccessStatusCode)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
        if (doc.RootElement.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String)
            return titleEl.GetString();

        return null;
    }

    /// <summary>
    /// Collects <see cref="SongSearchObject"/> items directly from <see cref="ILinkSource.AddFromLinkAsync"/>
    /// and flushes batches to <see cref="PlaylistProtocolWriter"/> in JSONL mode without buffering the whole playlist first.
    /// </summary>
    private sealed class StreamingTrackCollector(
        string fallbackSource,
        PlaylistProtocolWriter? jsonlWriter,
        int chunkSize) : ICollection<SongSearchObject>
    {
        private readonly List<SongSearchObject> _raw = [];
        private readonly List<PlaylistTrackDto> _tracks = [];
        private readonly List<PlaylistTrackDto> _pendingChunk = [];

        public IReadOnlyList<PlaylistTrackDto> Tracks => _tracks;
        public int Count => _raw.Count;
        public bool IsReadOnly => false;

        public void Add(SongSearchObject item)
        {
            if (item is null)
                return;

            _raw.Add(item);
            var dto = PlaylistTrackDto.FromSong(item, _tracks.Count, fallbackSource);
            _tracks.Add(dto);

            if (jsonlWriter is not null)
            {
                _pendingChunk.Add(dto);
                if (_pendingChunk.Count >= chunkSize)
                    Flush();
            }
        }

        public void Flush()
        {
            if (jsonlWriter is null || _pendingChunk.Count == 0)
                return;

            jsonlWriter.Tracks(_pendingChunk.ToArray());
            _pendingChunk.Clear();
        }

        public void Clear() => throw new NotSupportedException("StreamingTrackCollector does not support Clear().");
        public bool Contains(SongSearchObject item) => _raw.Contains(item);
        public void CopyTo(SongSearchObject[] array, int arrayIndex) => _raw.CopyTo(array, arrayIndex);
        public bool Remove(SongSearchObject item) => throw new NotSupportedException("StreamingTrackCollector does not support Remove().");
        public IEnumerator<SongSearchObject> GetEnumerator() => _raw.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

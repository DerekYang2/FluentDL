using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentDL.Contracts.Sources;
using FluentDL.Helpers;

namespace FluentDL.Services.Playlists;

internal sealed record SpotifyPlaylistSession(string UserId, object Identity, Func<CancellationToken, Task<string>> AccessToken);

internal sealed record SpotifyOwnedPageDiagnostic(
    int RequestedOffset,
    int? ResponseOffset,
    int? Total,
    int ItemCount,
    int NullItems,
    int InvalidIds,
    int DuplicateIds,
    int MissingOwners,
    int OwnedItems,
    IReadOnlyList<string> Anomalies,
    string RawJson);

internal sealed record SpotifyOwnedDiagnostic(
    string UserId,
    int PageCount,
    int ReturnedItems,
    int OwnedItems,
    IReadOnlyList<string> Anomalies,
    IReadOnlyList<SpotifyOwnedPageDiagnostic> Pages);

internal sealed class SpotifyPlaylistClient(Func<SpotifyPlaylistSession?> session, HttpClient? transport = null, ProviderRequestPolicy? requests = null)
{
    private const string BaseUrl = "https://api.spotify.com/v1/";
    private readonly HttpClient http = transport ?? new(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
    private readonly ProviderRequestPolicy policy = requests ?? ProviderRequests.SpotifyPlaylists;
    internal static IReadOnlyList<PlaylistVisibility> Visibilities { get; } = [PlaylistVisibility.Private, PlaylistVisibility.Public];
    internal static bool ValidId(string? id) => id is { Length: 22 } && id.All(char.IsAsciiLetterOrDigit);

    internal async Task<bool> CanCreateAsync(CancellationToken token)
    {
        var account = session();
        if (account == null) return false;
        using var me = await Send("me", null, account, token);
        return me.RootElement.GetProperty("id").GetString() == account.UserId;
    }

    private SpotifyPlaylistSession Current(SpotifyPlaylistSession? expected = null)
    {
        var active = session();
        if (active == null || string.IsNullOrWhiteSpace(active.UserId) || (expected != null
            && (!ReferenceEquals(expected.Identity, active.Identity) || expected.UserId != active.UserId)))
            throw new PlaylistWriteRejected("The Spotify user sign-in changed or expired. Sign in again at Settings > Authentication > Spotify.");
        return active;
    }

    internal Task<PlaylistCreationResult> CreateAsync(PlaylistCreationRequest request, IProgress<int>? progress, CancellationToken token)
    {
        var account = session();
        string? id = request.Target?.Id;
        if (id != null && !ValidId(id))
            return Task.FromResult(new PlaylistCreationResult(null, 0, request.TrackIds.Count, PlaylistCreationStatus.Failed, "Choose a valid Spotify playlist."));
        return PlaylistUpload.RunAsync("Spotify", request, Visibilities,
            async (created, ct) =>
            {
                var active = Current(account);
                using var response = await Send("me/playlists", new
                {
                    name = request.Name.Trim(), description = request.Description.Trim(),
                    @public = request.Visibility == PlaylistVisibility.Public, collaborative = false,
                }, active, ct);
                id = response.RootElement.GetProperty("id").GetString();
                if (id == null || !ValidId(id)) throw new JsonException("Spotify did not return a playlist ID.");
                created(Url(id));
                EnsureOwner(response.RootElement, active);
                if (response.RootElement.GetProperty("public").GetBoolean() != (request.Visibility == PlaylistVisibility.Public)
                    || response.RootElement.GetProperty("collaborative").GetBoolean())
                    throw new PlaylistWriteRejected("Spotify did not confirm the requested profile visibility. No tracks were added.");
            },
            async (batch, expected, ct) =>
            {
                var active = Current(account);
                PlaylistUpload.EnsureUnchanged(await ReadTracks(id!, active, ct), expected.Take(expected.Count - batch.Count).ToArray());
                using var response = await Send($"playlists/{id}/items", new { uris = batch.Select(track => "spotify:track:" + track).ToArray() }, active, ct);
                if (string.IsNullOrWhiteSpace(response.RootElement.GetProperty("snapshot_id").GetString()))
                    throw new JsonException("Spotify did not acknowledge the playlist update.");
                return PlaylistUpload.Confirm(await ReadTracks(id!, active, ct, expected), expected, batch.Count);
            }, progress, token,
            async ct => new(Url(id!), await ReadTracks(id!, Current(account), ct)),
            nameLimit: 100, validTrackId: ValidId, normalizeTrackId: id => id, batchSize: 100);
    }

    internal async Task<IReadOnlyList<OwnedPlaylist>> GetOwnedAsync(CancellationToken token)
    {
        var active = Current();
        var playlists = new List<OwnedPlaylist>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var endpoint = "me/playlists?limit=50&offset=0";
        const int maxPages = 500;
        var pages = 0;
        while (endpoint is not null && pages < maxPages && visited.Add(endpoint))
        {
            pages++;
            using var page = await Send(endpoint, null, active, token);
            var root = page.RootElement;
            if (root.ValueKind != JsonValueKind.Object) break;
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) break;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString() : null;
                if (!ValidId(id) || !seen.Add(id!)) continue;
                if (!item.TryGetProperty("owner", out var owner) || owner.ValueKind != JsonValueKind.Object) continue;
                if (!owner.TryGetProperty("id", out var ownerId) || ownerId.ValueKind != JsonValueKind.String) continue;
                if (ownerId.GetString() != active.UserId) continue;
                var name = item.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                    ? nameElement.GetString() ?? "Untitled playlist" : "Untitled playlist";
                playlists.Add(new(id!, name, Url(id!)));
            }
            endpoint = NextEndpoint(root);
        }
        Current(active);
        return playlists.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static string? NextEndpoint(JsonElement root)
    {
        if (!root.TryGetProperty("next", out var next) || next.ValueKind != JsonValueKind.String) return null;
        var raw = next.GetString();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals("api.spotify.com", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !uri.AbsolutePath.StartsWith("/v1/", StringComparison.Ordinal))
            return null;
        var endpoint = uri.PathAndQuery["/v1/".Length..];
        return endpoint.Length > 0 ? endpoint : null;
    }

    internal async Task<SpotifyOwnedDiagnostic> DiagnoseOwnedAsync(CancellationToken token)
    {
        var active = Current();
        var pages = new List<SpotifyOwnedPageDiagnostic>();
        var allAnomalies = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int offset = 0;
        int? firstTotal = null;
        int returned = 0;
        int owned = 0;
        const int maxPages = 200;
        while (pages.Count < maxPages)
        {
            var body = await SendBodyAsync($"me/playlists?limit=50&offset={offset}", null, active, token);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var anomalies = new List<string>();
            if (root.ValueKind != JsonValueKind.Object)
            {
                anomalies.Add($"Response root is {root.ValueKind}, expected object.");
                allAnomalies.Add($"Page at offset {offset}: {anomalies[^1]}");
                pages.Add(new(offset, null, null, 0, 0, 0, 0, 0, 0, anomalies, body));
                break;
            }

            int? total = root.TryGetProperty("total", out var totalElement)
                && totalElement.ValueKind == JsonValueKind.Number && totalElement.TryGetInt32(out var parsedTotal) ? parsedTotal : null;
            if (total is null) anomalies.Add("Missing or non-integer 'total'.");
            else if (firstTotal is null) firstTotal = total;
            else if (total != firstTotal) anomalies.Add($"'total' changed from {firstTotal} to {total}.");

            int? responseOffset = root.TryGetProperty("offset", out var offsetElement)
                && offsetElement.ValueKind == JsonValueKind.Number && offsetElement.TryGetInt32(out var parsedOffset) ? parsedOffset : null;
            if (responseOffset is null) anomalies.Add("Missing or non-integer 'offset'.");
            else if (responseOffset != offset) anomalies.Add($"Response offset {responseOffset} does not match requested offset {offset}.");

            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                anomalies.Add("Missing or non-array 'items'.");
                allAnomalies.AddRange(anomalies.Select(message => $"Page at offset {offset}: {message}"));
                pages.Add(new(offset, responseOffset, total, 0, 0, 0, 0, 0, 0, anomalies, body));
                break;
            }

            int itemCount = 0, nullItems = 0, invalidIds = 0, duplicateIds = 0, missingOwners = 0, ownedItems = 0;
            foreach (var item in items.EnumerateArray())
            {
                var index = itemCount++;
                if (item.ValueKind == JsonValueKind.Null)
                {
                    nullItems++;
                    anomalies.Add($"items[{index}] is null.");
                    continue;
                }
                if (item.ValueKind != JsonValueKind.Object)
                {
                    anomalies.Add($"items[{index}] is {item.ValueKind}, expected object.");
                    continue;
                }

                string? id = item.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString() : null;
                if (!ValidId(id))
                {
                    invalidIds++;
                    anomalies.Add($"items[{index}] has invalid id {(id is null ? "null" : $"\"{id}\"")}: {ShowJson(item)}");
                }
                else if (!seen.Add(id!))
                {
                    duplicateIds++;
                    anomalies.Add($"items[{index}] repeats playlist id \"{id}\".");
                }

                if (!item.TryGetProperty("owner", out var owner) || owner.ValueKind != JsonValueKind.Object)
                {
                    missingOwners++;
                    anomalies.Add($"items[{index}] is missing an owner object.");
                }
                else
                {
                    string? ownerId = owner.TryGetProperty("id", out var ownerIdElement)
                        && ownerIdElement.ValueKind == JsonValueKind.String ? ownerIdElement.GetString() : null;
                    if (string.IsNullOrEmpty(ownerId))
                    {
                        missingOwners++;
                        anomalies.Add($"items[{index}] owner.id is null or missing.");
                    }
                    else if (ownerId == active.UserId && ValidId(id))
                    {
                        ownedItems++;
                    }
                }

                if (!item.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
                    anomalies.Add($"items[{index}] is missing a string name.");
            }

            returned += itemCount;
            owned += ownedItems;
            allAnomalies.AddRange(anomalies.Select(message => $"Page at offset {offset}: {message}"));
            pages.Add(new(offset, responseOffset, total, itemCount, nullItems, invalidIds, duplicateIds, missingOwners, ownedItems, anomalies, body));
            if (itemCount == 0)
            {
                if (firstTotal is null || offset < firstTotal.Value)
                    allAnomalies.Add($"Page at offset {offset} returned zero items before total {firstTotal?.ToString() ?? "unknown"} was reached.");
                break;
            }

            offset += itemCount;
            if (firstTotal is not null && offset >= firstTotal.Value) break;
        }

        if (pages.Count >= maxPages)
            allAnomalies.Add($"Stopped after {maxPages} pages at offset {offset}.");
        Current(active);
        return new SpotifyOwnedDiagnostic(active.UserId, pages.Count, returned, owned, allAnomalies, pages);
    }

    internal Task<IReadOnlyList<string>> GetOwnedTrackIdsAsync(string id, CancellationToken token)
    {
        if (!ValidId(id)) throw new PlaylistWriteRejected("Choose a valid Spotify playlist.");
        return ReadTracks(id, Current(), token);
    }

    private static void EnsureOwner(JsonElement playlist, SpotifyPlaylistSession account)
    {
        if (playlist.GetProperty("owner").GetProperty("id").GetString() != account.UserId)
            throw new PlaylistWriteRejected("Only playlists owned by the current Spotify user can receive tracks.");
    }

    private async Task<IReadOnlyList<string>> ReadTracks(string id, SpotifyPlaylistSession account, CancellationToken token,
        IReadOnlyList<string>? expected = null)
    {
        async Task<string> Snapshot()
        {
            using var metadata = await Send($"playlists/{id}?fields=id,owner(id),snapshot_id", null, account, token);
            var root = metadata.RootElement;
            if (root.GetProperty("id").GetString() != id) throw new JsonException("Spotify returned a different playlist.");
            EnsureOwner(root, account);
            var snapshot = root.GetProperty("snapshot_id").GetString();
            if (string.IsNullOrEmpty(snapshot)) throw new JsonException("Missing Spotify playlist version.");
            return snapshot;
        }
        IReadOnlyList<string>? previous = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var before = await Snapshot();
            var contents = new List<string>();
            int? total = null;
            var complete = true;
            while (true)
            {
                var offset = contents.Count;
                using var page = await Send($"playlists/{id}/items?limit=50&offset={offset}&additional_types=track,episode", null, account, token);
                var root = page.RootElement;
                var count = root.GetProperty("total").GetInt32();
                total ??= count;
                if (root.GetProperty("offset").GetInt32() != offset) throw new JsonException("Spotify returned a different playlist page.");
                if (count != total) { complete = false; break; }
                var items = root.GetProperty("items");
                foreach (var entry in items.EnumerateArray())
                {
                    // Keep non-track entries in their positions so an append never removes or ignores existing content.
                    if (!entry.TryGetProperty("item", out var item)) item = entry.GetProperty("track");
                    if (item.ValueKind == JsonValueKind.Null) contents.Add("@unavailable:" + contents.Count);
                    else if (entry.TryGetProperty("is_local", out var local) && local.GetBoolean())
                        contents.Add("@local:" + contents.Count + ":" + item.GetProperty("uri").GetString());
                    else
                    {
                        var type = item.GetProperty("type").GetString();
                        var trackId = item.TryGetProperty("linked_from", out var linked) && linked.ValueKind == JsonValueKind.Object
                            ? linked.GetProperty("id").GetString() : item.GetProperty("id").GetString();
                        if (trackId == null || !ValidId(trackId) || type is not ("track" or "episode"))
                            throw new JsonException("Spotify returned an unsupported playlist item.");
                        contents.Add(type == "track" ? trackId : "spotify:episode:" + trackId);
                    }
                }
                if (contents.Count == total) break;
                if (contents.Count > total || items.GetArrayLength() == 0) { complete = false; break; }
            }
            var after = await Snapshot();
            if (complete)
            {
                // A snapshot change alone does not prove the items changed. Require a stable snapshot or two identical full reads.
                var stable = after == before || (previous != null && previous.SequenceEqual(contents));
                if (stable && (expected == null || contents.SequenceEqual(expected))) return contents;
                if (stable && attempt == 2) return contents; // The caller reports a verified item mismatch without sending another batch.
                previous = contents;
            }
            else previous = null;
            if (attempt < 2) await Task.Delay(TimeSpan.FromMilliseconds(150), token);
        }
        throw new PlaylistWriteRejected("Spotify did not provide stable playlist contents after three read checks. No further tracks were sent. Check the playlist before trying again.", uncertain: true);
    }

    private async Task<JsonDocument> Send(string endpoint, object? body, SpotifyPlaylistSession account, CancellationToken token) =>
        JsonDocument.Parse(await SendBodyAsync(endpoint, body, account, token));

    private async Task<string> SendBodyAsync(string endpoint, object? body, SpotifyPlaylistSession account, CancellationToken token)
    {
        Current(account);
        var accessToken = await account.AccessToken(token);
        Current(account);
        using var response = await policy.SendAsync(http, () =>
        {
            Current(account);
            var message = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, BaseUrl + endpoint);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (body != null) message.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            return message;
        }, token, allowRetries: body == null);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync(token);
            var hint = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Spotify user authorization expired. Sign in again at Settings > Authentication > Spotify.",
                HttpStatusCode.Forbidden => "Spotify denied access. Check playlist permissions. For Development Mode, add this Spotify account in your developer app's Settings > Users Management.",
                HttpStatusCode.TooManyRequests => "Spotify is rate limiting requests. Wait before trying again.",
                _ => $"Spotify refused the playlist request, HTTP {(int)response.StatusCode}.",
            };
            if (!string.IsNullOrWhiteSpace(responseBody))
                hint += $" Spotify response: {ShowText(responseBody, 1000)}";
            if (body == null) throw new HttpRequestException(hint, null, response.StatusCode);
            throw new PlaylistWriteRejected(hint, uncertain: (int)response.StatusCode >= 500);
        }
        if (!ReferenceEquals(session()?.Identity, account.Identity))
            throw new PlaylistWriteRejected("The Spotify account changed during the request. Check the playlist before trying again.", uncertain: body != null);
        return await response.Content.ReadAsStringAsync(token);
    }

    private static string ShowJson(JsonElement item) => ShowText(item.GetRawText(), 240);

    private static string ShowText(string text, int limit) =>
        text.Length <= limit ? text : text[..limit] + $"... ({text.Length} chars)";

    private static Uri Url(string id) => new("https://open.spotify.com/playlist/" + id);
}

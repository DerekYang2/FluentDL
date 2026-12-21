using System.Globalization;
using System.Text;
using FluentDL.Models;
using Newtonsoft.Json.Linq;
using YouTubeMusicAPI.Models;
using YouTubeMusicAPI.Models.Search;

namespace FluentDL.Services.Sources;

// YouTubeMusicAPI 3.1.1's Songs parser assumes every row has three flex columns. YouTube Music mixes
// official music video rows into the Songs tab; those rows have only two (title, then artist, views and
// duration, with no album), so one such row makes GetSong throw and the whole page is lost. Repair those
// rows for the library and keep each raw Songs response in order so the caller can recover the page window
// without that assumption when the library still cannot parse it.
internal sealed class YtmSearchCaptureHandler : DelegatingHandler
{
    private readonly AsyncLocal<YtmSearchScope?> activeScope = new();

    public YtmSearchCaptureHandler() : base(new HttpClientHandler())
    {
    }

    public YtmSearchCaptureHandler(HttpMessageHandler innerHandler) : base(innerHandler)
    {
    }

    public YtmSearchScope BeginSongSearch()
    {
        var scope = new YtmSearchScope(this, activeScope.Value);
        activeScope.Value = scope;
        return scope;
    }

    internal void EndSongSearch(YtmSearchScope scope)
    {
        if (ReferenceEquals(activeScope.Value, scope))
            activeScope.Value = scope.Previous;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var scope = activeScope.Value;
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (scope is not null &&
            response.IsSuccessStatusCode &&
            response.Content is not null &&
            request.Method == HttpMethod.Post &&
            request.RequestUri is { Host: "music.youtube.com", AbsolutePath: "/youtubei/v1/search" })
        {
            var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            scope.Add(raw);
            var repaired = YtmSearchResponseRepair.Repair(raw);
            if (!string.Equals(raw, repaired, StringComparison.Ordinal))
            {
                response.Content.Dispose();
                response.Content = new StringContent(repaired, Encoding.UTF8, "application/json");
            }
        }

        return response;
    }
}

internal sealed class YtmSearchScope : IDisposable
{
    private readonly YtmSearchCaptureHandler owner;
    private readonly object gate = new();
    private readonly List<string> responses = [];

    internal YtmSearchScope(YtmSearchCaptureHandler owner, YtmSearchScope? previous)
    {
        this.owner = owner;
        Previous = previous;
    }

    internal YtmSearchScope? Previous { get; }

    internal void Add(string response)
    {
        lock (gate)
            responses.Add(response);
    }

    internal IReadOnlyList<string> GetResponses()
    {
        lock (gate)
            return responses.ToArray();
    }

    public void Dispose() => owner.EndSongSearch(this);
}

internal static class YtmSearchResponseRepair
{
    // Give YouTubeMusicAPI's Songs parser the shape it expects so it keeps handling offsets, continuations
    // and fields itself: three flex columns, with the album slot present even when the row has no album.
    public static string Repair(string responseJson)
    {
        JObject root;
        try
        {
            root = JObject.Parse(responseJson);
        }
        catch
        {
            return responseJson;
        }

        var changed = false;
        foreach (var item in root.SelectTokens("$..musicResponsiveListItemRenderer").OfType<JObject>().ToList())
            changed |= RepairSongItem(item);
        return changed ? root.ToString(Newtonsoft.Json.Formatting.None) : responseJson;
    }

    private static bool RepairSongItem(JObject item)
    {
        var flex = item["flexColumns"] as JArray;
        if (flex is null || flex.Count != 2)
            return false;
        if (flex[1]["musicResponsiveListItemFlexColumnRenderer"] is not JObject secondColumn ||
            secondColumn["text"] is not JObject secondText ||
            secondText["runs"] is not JArray runs)
            return false;

        var artistRuns = new JArray();
        JToken? albumRun = null;
        string? durationText = null;
        var plays = "0 plays";
        foreach (var run in runs.OfType<JObject>())
        {
            var text = run["text"]?.Value<string>()?.Trim();
            if (string.IsNullOrEmpty(text) || text is "•" or "&")
                continue;

            var pageType = run.SelectToken("navigationEndpoint.browseEndpoint.browseEndpointContextSupportedConfigs.browseEndpointContextMusicConfig.pageType")?.Value<string>();
            var browseId = run.SelectToken("navigationEndpoint.browseEndpoint.browseId")?.Value<string>();
            if (pageType == "MUSIC_PAGE_TYPE_ARTIST" || browseId?.StartsWith("UC", StringComparison.Ordinal) == true)
                artistRuns.Add(run.DeepClone());
            else if (pageType == "MUSIC_PAGE_TYPE_ALBUM" || browseId?.StartsWith("MPRE", StringComparison.Ordinal) == true)
                albumRun ??= run.DeepClone();
            else if (YtmSearchResponseParser.TryParseDuration(text, out _))
                durationText = text;
            else if (text.EndsWith(" views", StringComparison.OrdinalIgnoreCase) || text.EndsWith(" plays", StringComparison.OrdinalIgnoreCase))
                plays = text;
        }

        // Leave rows that are not clearly songs (album or playlist rows can also have two columns) untouched.
        if (artistRuns.Count == 0 || durationText is null)
            return false;

        var repairedRuns = new JArray();
        for (var i = 0; i < artistRuns.Count; i++)
        {
            if (i > 0)
                repairedRuns.Add(new JObject { ["text"] = " & " });
            repairedRuns.Add(artistRuns[i]);
        }
        repairedRuns.Add(new JObject { ["text"] = " • " });
        repairedRuns.Add(albumRun ?? new JObject { ["text"] = "" });
        repairedRuns.Add(new JObject { ["text"] = " • " });
        repairedRuns.Add(new JObject { ["text"] = durationText });

        secondText["runs"] = repairedRuns;
        flex.Add(new JObject
        {
            ["musicResponsiveListItemFlexColumnRenderer"] = new JObject
            {
                ["text"] = new JObject
                {
                    ["runs"] = new JArray(new JObject { ["text"] = plays }),
                },
            },
        });
        return true;
    }
}

internal static class YtmSearchResponseParser
{
    public static bool TryParseSongs(IReadOnlyList<string> responseJsons, out List<SongSearchObject> songs)
    {
        songs = [];
        foreach (var responseJson in responseJsons)
        {
            JObject root;
            try
            {
                root = JObject.Parse(responseJson);
            }
            catch
            {
                continue;
            }

            if (FindSongsShelfItems(root) is not { } items)
                continue;
            foreach (var entry in items)
            {
                if (entry["musicResponsiveListItemRenderer"] is JObject item && ParseSong(item) is { } song)
                    songs.Add(YoutubeSource.ConvertSongSearchResult(song));
            }
        }

        return songs.Count > 0;
    }

    private static JArray? FindSongsShelfItems(JObject root)
    {
        if (root.SelectToken("contents.tabbedSearchResultsRenderer.tabs[0].tabRenderer.content.sectionListRenderer.contents") is JArray sections)
        {
            JArray? firstShelf = null;
            foreach (var section in sections)
            {
                if (section["musicShelfRenderer"] is not JObject shelf || shelf["contents"] is not JArray contents)
                    continue;

                var title = shelf.SelectToken("title.runs[0].text")?.Value<string>();
                if (string.Equals(title, "Songs", StringComparison.OrdinalIgnoreCase))
                    return contents;
                firstShelf ??= contents;
            }

            return firstShelf;
        }

        return root.SelectToken("continuationContents.musicShelfContinuation.contents") as JArray;
    }

    private static SongSearchResult? ParseSong(JObject item)
    {
        if (item["flexColumns"] is not JArray flex || flex.Count < 2)
            return null;

        var titleRuns = GetRuns(flex[0]);
        var title = titleRuns?.FirstOrDefault()?["text"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(title))
            return null;

        var id = item.SelectToken("overlay.musicItemThumbnailOverlayRenderer.content.musicPlayButtonRenderer.playNavigationEndpoint.watchEndpoint.videoId")?.Value<string>()
            ?? titleRuns?.FirstOrDefault()?.SelectToken("navigationEndpoint.watchEndpoint.videoId")?.Value<string>();
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var artists = new List<NamedEntity>();
        NamedEntity? album = null;
        var duration = TimeSpan.Zero;
        if (GetRuns(flex[1]) is { } runs)
        {
            foreach (var run in runs)
            {
                var text = run["text"]?.Value<string>()?.Trim();
                if (string.IsNullOrEmpty(text) || text is "•" or "&")
                    continue;

                var pageType = run.SelectToken("navigationEndpoint.browseEndpoint.browseEndpointContextSupportedConfigs.browseEndpointContextMusicConfig.pageType")?.Value<string>();
                var browseId = run.SelectToken("navigationEndpoint.browseEndpoint.browseId")?.Value<string>();
                if (pageType == "MUSIC_PAGE_TYPE_ARTIST" || browseId?.StartsWith("UC", StringComparison.Ordinal) == true)
                    artists.Add(new NamedEntity(text, browseId));
                else if (pageType == "MUSIC_PAGE_TYPE_ALBUM" || browseId?.StartsWith("MPRE", StringComparison.Ordinal) == true)
                    album ??= new NamedEntity(text, browseId);
                else if (TryParseDuration(text, out var parsed))
                    duration = parsed;
            }

            if (artists.Count == 0)
            {
                var first = runs.FirstOrDefault()?["text"]?.Value<string>()?.Trim();
                if (!string.IsNullOrEmpty(first) && !TryParseDuration(first, out _))
                    artists.Add(new NamedEntity(first, null));
            }
        }

        var explicitBadge = item["badges"] is JArray badges &&
            badges.Any(badge => badge.ToString().Contains("MUSIC_EXPLICIT_BADGE", StringComparison.Ordinal));
        var thumbnails = (item.SelectToken("thumbnail.musicThumbnailRenderer.thumbnail.thumbnails") as JArray)?
            .OfType<JObject>()
            .Select(t => new
            {
                Url = t["url"]?.Value<string>(),
                Width = t["width"]?.Value<int?>() ?? 0,
                Height = t["height"]?.Value<int?>() ?? 0,
            })
            .Where(t => !string.IsNullOrWhiteSpace(t.Url))
            .Select(t => new Thumbnail(t.Url!, t.Width, t.Height))
            .ToArray() ?? [];

        return new SongSearchResult(
            name: title,
            id: id,
            artists: artists.ToArray(),
            album: album,
            duration: duration,
            isExplicit: explicitBadge,
            playsInfo: "",
            radio: null,
            thumbnails: thumbnails);
    }

    private static JArray? GetRuns(JToken column) =>
        column.SelectToken("musicResponsiveListItemFlexColumnRenderer.text.runs") as JArray;

    internal static bool TryParseDuration(string text, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        var parts = text.Split(':');
        if (parts.Length is not (2 or 3) || parts.Any(p => p.Length is 0 or > 2 || !int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            return false;

        var values = parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        var hours = values.Length == 3 ? values[0] : 0;
        var minutes = values.Length == 3 ? values[1] : values[0];
        var seconds = values.Length == 3 ? values[2] : values[1];
        if (minutes >= 60 || seconds >= 60)
            return false;

        duration = new TimeSpan(hours, minutes, seconds);
        return true;
    }
}

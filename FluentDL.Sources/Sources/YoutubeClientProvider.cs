using System.Net;
using System.Runtime.CompilerServices;
using YoutubeExplode;
using YoutubeExplode.Exceptions;
using YoutubeExplode.Playlists;
using YoutubeExplode.Search;
using YoutubeExplode.Videos;

namespace FluentDL.Services.Sources;

/// Replaces an anonymous YouTube client when YouTube rejects its visitor session.
internal sealed class YoutubeClientProvider
{
    public const int MaxVisitors = 3;

    private readonly object renewLock = new();
    private readonly Func<YoutubeClient> create;
    private YoutubeClient current;

    public YoutubeClientProvider(Func<YoutubeClient> create)
    {
        this.create = create;
        current = create();
    }

    internal YoutubeClient Current => Volatile.Read(ref current);

    public Task<Video> GetVideoAsync(string videoId) =>
        RunAsync(client => client.Videos.GetAsync(videoId).AsTask());

    public Task<Playlist> GetPlaylistAsync(string url) =>
        RunAsync(client => client.Playlists.GetAsync(url).AsTask());

    public IAsyncEnumerable<VideoSearchResult> SearchVideosAsync(string query, CancellationToken cancellationToken = default) =>
        EnumerateAsync(client => client.Search.GetVideosAsync(query, cancellationToken), cancellationToken);

    public IAsyncEnumerable<PlaylistVideo> GetPlaylistVideosAsync(string url, CancellationToken cancellationToken = default) =>
        EnumerateAsync(client => client.Playlists.GetVideosAsync(url, cancellationToken), cancellationToken);

    public async Task<T> RunAsync<T>(Func<YoutubeClient, Task<T>> action, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            var client = Current;
            try
            {
                return await action(client).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsVisitorRejection(ex) && !cancellationToken.IsCancellationRequested)
            {
                // Also replace the client after the final attempt, so the next call does not start on a rejected visitor.
                Renew(client);
                if (attempt >= MaxVisitors)
                    throw;
            }
        }
    }

    private async IAsyncEnumerable<T> EnumerateAsync<T>(
        Func<YoutubeClient, IAsyncEnumerable<T>> source,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var client = Current;
            var enumerator = source(client).GetAsyncEnumerator(cancellationToken);
            var yielded = false;
            var retry = false;
            try
            {
                while (true)
                {
                    bool hasItem;
                    try
                    {
                        hasItem = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!yielded && IsVisitorRejection(ex) && !cancellationToken.IsCancellationRequested)
                    {
                        Renew(client);
                        if (attempt >= MaxVisitors)
                            throw;
                        retry = true;
                        hasItem = false;
                    }

                    if (retry || !hasItem)
                        break;

                    yielded = true;
                    yield return enumerator.Current;
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            if (!retry)
                yield break;
        }
    }

    private void Renew(YoutubeClient rejected)
    {
        lock (renewLock)
        {
            if (ReferenceEquals(current, rejected))
                Volatile.Write(ref current, create());
        }
    }

    public static bool IsVisitorRejection(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => true,
        VideoUnplayableException e => e.Message.Contains("not a bot", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };
}

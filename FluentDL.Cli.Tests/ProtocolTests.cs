using System.Text.Json;
using FluentDL.Cli.Protocol;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void StdinPayload_DeserializesHydrateWishlistFormat()
    {
        const string json = """
            {
              "protocolVersion": 1,
              "actionId": "fluentdl-lossless",
              "actionName": "Download with FluentDL",
              "scope": "selection",
              "musicFolders": ["D:\\Music", "E:\\Archive"],
              "items": [
                {
                  "id": 42,
                  "title": "Get Lucky",
                  "artists": ["Daft Punk", "Pharrell Williams"],
                  "album": "Random Access Memories",
                  "isrc": "USQX91300108",
                  "tidalId": "19901846",
                  "deezerId": "67238735",
                  "qobuzId": "9627739",
                  "coverUrl": "https://example.test/cover.jpg",
                  "durationMs": 369626,
                  "explicit": false,
                  "source": "tidal",
                  "addedUtc": 1730000000,
                  "note": "LP version",
                  "owned": false,
                  "localTrackId": null
                }
              ]
            }
            """;

        var payload = WishlistInputPayload.Parse(json);

        Assert.Equal(1, payload.ProtocolVersion);
        Assert.Equal("fluentdl-lossless", payload.ActionId);
        Assert.Equal("Download with FluentDL", payload.ActionName);
        Assert.Equal("selection", payload.Scope);
        Assert.Equal([@"D:\Music", @"E:\Archive"], payload.MusicFolders);

        var item = Assert.Single(payload.Items);
        Assert.Equal(42, item.Id);
        Assert.Equal("Get Lucky", item.Title);
        Assert.Equal(["Daft Punk", "Pharrell Williams"], item.Artists);
        Assert.Equal("Random Access Memories", item.Album);
        Assert.Equal("USQX91300108", item.Isrc);
        Assert.Equal("19901846", item.TidalId);
        Assert.Equal("67238735", item.DeezerId);
        Assert.Equal("9627739", item.QobuzId);
        Assert.Equal(369626, item.DurationMs);
        Assert.False(item.Explicit);
        Assert.Equal("tidal", item.Source);
        Assert.Equal(1730000000, item.AddedUtc);
        Assert.Equal("LP version", item.Note);
        Assert.False(item.Owned);
        Assert.Null(item.LocalTrackId);
    }

    [Fact]
    public void ProtocolWriter_EmitsExactHydrateJsonlFields()
    {
        using var sw = new StringWriter();
        var writer = new ProtocolWriter(sw);

        writer.Status("Connected: Qobuz, Deezer");
        writer.Progress(42, "Matching on Qobuz...", 25);
        writer.Progress(42, "Clamped high", 180);
        writer.Done(42, "Downloaded (Qobuz)", @"D:\Music\Daft Punk - Get Lucky.flac", remove: true);
        writer.Done(43, "Matched (Deezer): Artist - Song", path: null, remove: false);
        writer.Done(45, "Downloaded (TIDAL)", @"D:\Music\Track.flac", remove: null);
        writer.Error(44, "Could not find a playable match");

        var lines = sw.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(7, lines.Length);

        using (var doc = JsonDocument.Parse(lines[0]))
        {
            var root = doc.RootElement;
            Assert.Equal("status", root.GetProperty("type").GetString());
            Assert.Equal("Connected: Qobuz, Deezer", root.GetProperty("message").GetString());
            Assert.False(root.TryGetProperty("id", out _));
        }

        using (var doc = JsonDocument.Parse(lines[1]))
        {
            var root = doc.RootElement;
            Assert.Equal("progress", root.GetProperty("type").GetString());
            Assert.Equal(42, root.GetProperty("id").GetInt64());
            Assert.Equal("Matching on Qobuz...", root.GetProperty("status").GetString());
            Assert.Equal(25, root.GetProperty("percent").GetInt32());
        }

        using (var doc = JsonDocument.Parse(lines[2]))
        {
            Assert.Equal(100, doc.RootElement.GetProperty("percent").GetInt32());
        }

        using (var doc = JsonDocument.Parse(lines[3]))
        {
            var root = doc.RootElement;
            Assert.Equal("done", root.GetProperty("type").GetString());
            Assert.Equal(42, root.GetProperty("id").GetInt64());
            Assert.Equal("Downloaded (Qobuz)", root.GetProperty("status").GetString());
            Assert.Equal(@"D:\Music\Daft Punk - Get Lucky.flac", root.GetProperty("path").GetString());
            Assert.True(root.GetProperty("remove").GetBoolean());
        }

        using (var doc = JsonDocument.Parse(lines[4]))
        {
            var root = doc.RootElement;
            Assert.Equal("done", root.GetProperty("type").GetString());
            Assert.Equal(43, root.GetProperty("id").GetInt64());
            Assert.False(root.TryGetProperty("path", out _));
            Assert.False(root.GetProperty("remove").GetBoolean());
        }

        using (var doc = JsonDocument.Parse(lines[5]))
        {
            var root = doc.RootElement;
            Assert.Equal("done", root.GetProperty("type").GetString());
            Assert.Equal(45, root.GetProperty("id").GetInt64());
            Assert.Equal(@"D:\Music\Track.flac", root.GetProperty("path").GetString());
            Assert.False(root.TryGetProperty("remove", out _));
        }

        using (var doc = JsonDocument.Parse(lines[6]))
        {
            var root = doc.RootElement;
            Assert.Equal("error", root.GetProperty("type").GetString());
            Assert.Equal(44, root.GetProperty("id").GetInt64());
            Assert.Equal("Could not find a playable match", root.GetProperty("message").GetString());
        }
    }
}

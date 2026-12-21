using System.Net;
using FluentDL.Services.Sources;
using YoutubeExplode;
using YoutubeExplode.Exceptions;

namespace FluentDL.Characterization.Tests;

[TestClass]
public class YoutubeClientProviderTests
{
    [TestMethod]
    public async Task ReplacesRejectedVisitorAndSucceeds()
    {
        var created = 0;
        var provider = new YoutubeClientProvider(() =>
        {
            created++;
            return new YoutubeClient();
        });
        var first = provider.Current;
        var calls = new List<YoutubeClient>();

        var result = await provider.RunAsync<string>(client =>
        {
            calls.Add(client);
            if (calls.Count == 1)
                throw Forbidden();
            return Task.FromResult("ok");
        });

        Assert.AreEqual("ok", result);
        Assert.AreEqual(2, created);
        Assert.AreSame(first, calls[0]);
        Assert.AreNotSame(first, calls[1]);
        Assert.AreSame(calls[1], provider.Current);
    }

    [TestMethod]
    public async Task StopsAfterThreeVisitorsAndReplacesTheRejectedOne()
    {
        var created = 0;
        var provider = new YoutubeClientProvider(() =>
        {
            created++;
            return new YoutubeClient();
        });
        var calls = 0;

        await Assert.ThrowsExceptionAsync<HttpRequestException>(() =>
            provider.RunAsync<string>(_ =>
            {
                calls++;
                throw Forbidden();
            }));

        Assert.AreEqual(YoutubeClientProvider.MaxVisitors, calls);
        Assert.AreEqual(YoutubeClientProvider.MaxVisitors + 1, created);

        var fresh = provider.Current;
        YoutubeClient? nextCallClient = null;
        var result = await provider.RunAsync(client =>
        {
            nextCallClient = client;
            return Task.FromResult("ok");
        });

        Assert.AreEqual("ok", result);
        Assert.AreSame(fresh, nextCallClient);
        Assert.AreEqual(YoutubeClientProvider.MaxVisitors + 1, created);
    }

    [TestMethod]
    public async Task DoesNotRetryOtherErrors()
    {
        var provider = new YoutubeClientProvider(() => new YoutubeClient());
        var calls = 0;

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            provider.RunAsync<string>(_ =>
            {
                calls++;
                throw new InvalidOperationException("no audio");
            }));

        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public void VisitorRejectionRequiresForbiddenOrBotCheck()
    {
        Assert.IsTrue(YoutubeClientProvider.IsVisitorRejection(Forbidden()));
        Assert.IsTrue(YoutubeClientProvider.IsVisitorRejection(
            new VideoUnplayableException("Video 'x' is unplayable. Reason: 'Sign in to confirm you're not a bot'.")));

        Assert.IsFalse(YoutubeClientProvider.IsVisitorRejection(
            new HttpRequestException("not found", null, HttpStatusCode.NotFound)));
        Assert.IsFalse(YoutubeClientProvider.IsVisitorRejection(
            new VideoUnplayableException("Video 'x' is unplayable. Reason: 'Sign in to confirm your age'.")));
        Assert.IsFalse(YoutubeClientProvider.IsVisitorRejection(
            new VideoUnavailableException("Video 'x' is not available. Reason: Private video. Sign in if you've been granted access to this video.")));
        Assert.IsFalse(YoutubeClientProvider.IsVisitorRejection(
            new VideoUnavailableException("Video 'x' is not available. Reason: This video has been removed by the uploader.")));
        Assert.IsFalse(YoutubeClientProvider.IsVisitorRejection(new InvalidOperationException()));
    }

    [TestMethod]
    public async Task RejectionOnOldClientKeepsAnotherCallsReplacement()
    {
        var created = 0;
        var provider = new YoutubeClientProvider(() =>
        {
            created++;
            return new YoutubeClient();
        });
        var old = provider.Current;
        var oldRejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = provider.RunAsync(async client =>
        {
            if (ReferenceEquals(client, old))
            {
                oldRejected.SetResult();
                await replacementDone.Task;
                throw Forbidden();
            }
            return "first";
        });

        await oldRejected.Task;

        var second = await provider.RunAsync(client =>
            ReferenceEquals(client, old) ? Task.FromException<string>(Forbidden()) : Task.FromResult("second"));

        replacementDone.SetResult();

        Assert.AreEqual("second", second);
        Assert.AreEqual("first", await first);
        Assert.AreEqual(2, created);
    }

    private static HttpRequestException Forbidden() =>
        new("Response status code does not indicate success: 403 (Forbidden).", null, HttpStatusCode.Forbidden);
}

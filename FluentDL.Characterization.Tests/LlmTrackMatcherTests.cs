using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.Sources;
using FluentDL.Helpers;
using FluentDL.Models;
using FluentDL.Services.Matching;
using FluentDL.Services.Sources;

namespace FluentDL.Characterization.Tests;

[TestClass]
public class LlmTrackMatcherTests
{
    [TestMethod]
    [DataRow("https://api.groq.com/openai/v1", "https://api.groq.com/openai/v1/chat/completions", true)]
    [DataRow("https://generativelanguage.googleapis.com/v1beta/openai/", "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions", true)]
    [DataRow("https://api.openai.com/v1/chat/completions", "https://api.openai.com/v1/chat/completions", true)]
    [DataRow("https://example.openai.azure.com/openai/deployments/gpt/chat/completions?api-version=2024-06-01", "https://example.openai.azure.com/openai/deployments/gpt/chat/completions?api-version=2024-06-01", true)]
    [DataRow("http://localhost:11434/v1", "http://localhost:11434/v1/chat/completions", false)]
    [DataRow("http://127.0.0.1:1234/v1/", "http://127.0.0.1:1234/v1/chat/completions", false)]
    public void TryNormalizeEndpoint_AcceptsHttpsAndLoopback(string input, string expected, bool expectedRequiresKey)
    {
        var ok = LlmMatchGuardrails.TryNormalizeEndpoint(input, out var uri, out var requiresKey, out var error);

        Assert.IsTrue(ok, error);
        Assert.AreEqual(expected, uri!.AbsoluteUri);
        Assert.AreEqual(expectedRequiresKey, requiresKey);
        Assert.IsNull(error);
    }

    [TestMethod]
    [DataRow("https://api.groq.com/openai/v1", "https://api.groq.com/openai/v1/models", true)]
    [DataRow("https://generativelanguage.googleapis.com/v1beta/openai/", "https://generativelanguage.googleapis.com/v1beta/openai/models", true)]
    [DataRow("https://api.openai.com/v1/chat/completions", "https://api.openai.com/v1/models", true)]
    [DataRow("http://localhost:11434/v1", "http://localhost:11434/v1/models", false)]
    public void TryNormalizeModelsEndpoint_DerivesModelsPathCleanly(string input, string expected, bool expectedRequiresKey)
    {
        var ok = LlmMatchGuardrails.TryNormalizeModelsEndpoint(input, out var uri, out var requiresKey, out var error);

        Assert.IsTrue(ok, error);
        Assert.AreEqual(expected, uri!.AbsoluteUri);
        Assert.AreEqual(expectedRequiresKey, requiresKey);
    }

    [TestMethod]
    public void TryParseRateLimitResetDuration_ParsesPlainSecondsAndGoDurations()
    {
        Assert.IsTrue(LlmMatchGuardrails.TryParseRateLimitResetDuration("12", out var d1));
        Assert.AreEqual(TimeSpan.FromSeconds(12), d1);

        Assert.IsTrue(LlmMatchGuardrails.TryParseRateLimitResetDuration("500ms", out var d2));
        Assert.AreEqual(TimeSpan.FromMilliseconds(500), d2);

        Assert.IsTrue(LlmMatchGuardrails.TryParseRateLimitResetDuration("1m12.5s", out var d3));
        Assert.AreEqual(TimeSpan.FromSeconds(72.5), d3);

        Assert.IsTrue(LlmMatchGuardrails.TryParseRateLimitResetDuration("1h2m3s", out var d4));
        Assert.AreEqual(TimeSpan.FromSeconds(3723), d4);

        Assert.IsFalse(LlmMatchGuardrails.TryParseRateLimitResetDuration("", out _));
        Assert.IsFalse(LlmMatchGuardrails.TryParseRateLimitResetDuration("0", out _));
        Assert.IsFalse(LlmMatchGuardrails.TryParseRateLimitResetDuration("-5s", out _));
        Assert.IsFalse(LlmMatchGuardrails.TryParseRateLimitResetDuration("bad", out _));
        Assert.IsFalse(LlmMatchGuardrails.TryParseRateLimitResetDuration("100000s", out _));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("not-a-url")]
    [DataRow("ftp://example.com/v1")]
    [DataRow("http://api.groq.com/openai/v1")]
    [DataRow("https://user:pass@api.groq.com/openai/v1")]
    public void TryNormalizeEndpoint_RejectsUnsafeOrMalformedUrls(string input)
    {
        var ok = LlmMatchGuardrails.TryNormalizeEndpoint(input, out var uri, out _, out var error);

        Assert.IsFalse(ok);
        Assert.IsNull(uri);
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }

    [TestMethod]
    public void ParseQueriesAndSelection_HandleThinkBlocksFencesOperatorsAndNumericIds()
    {
        var rawQueries = """
            Checking {artist} template first... stray { brace before </think>
            ```json
            {"queries": ["artist: \"周深\" 若梦", "周深 若梦", "若梦", "  ", "extra fourth query"]}
            ```
            """;

        var queries = LlmMatchGuardrails.ParseQueries(rawQueries, maxQueries: 3);
        CollectionAssert.AreEqual(new[] { "周深 若梦", "若梦", "extra fourth query" }, queries.ToArray());

        var rawSelection = """
            Ignoring {not_json} and {"other": 1} before final answer:
            ```json
            {"selected_id": 2468218445, "confidence": "HIGH", "reason": "Same track by 周深 (Zhou Shen)"}
            ```
            """;

        var selection = LlmMatchGuardrails.ParseSelection(rawSelection);
        Assert.IsNotNull(selection);
        Assert.AreEqual("2468218445", selection.SelectedId);
        Assert.AreEqual("high", selection.Confidence);
        Assert.IsNotNull(LlmMatchGuardrails.ParseSelection("""{"selected_id": "none", "confidence": "low"}"""));
        Assert.IsNull(LlmMatchGuardrails.ParseSelection("""{"selected_id": "none", "confidence": "low"}""")!.SelectedId);

        // ExtractAssistantContent skips thinking/reasoning array parts and keeps text parts.
        var multiPartResponse = """
            {"choices":[{"message":{"content":[
              {"type":"thinking","text":"{\"selected_id\":\"wrong\"}"},
              {"type":"text","text":"{\"selected_id\":\"2468218445\",\"confidence\":\"high\"}"}
            ]}}]}
            """;
        var extracted = OpenAiCompatibleLlmTrackMatcher.ExtractAssistantContent(multiPartResponse);
        Assert.AreEqual("2468218445", LlmMatchGuardrails.ParseSelection(extracted)?.SelectedId);

        // Unclosed <think> block (truncated reasoning trace) must not yield draft JSON inside the reasoning text.
        var unclosedThink = """<think>Maybe {"selected_id": "2468218445", "confidence": "high"} wait let me check...""";
        Assert.IsNull(LlmMatchGuardrails.ParseSelection(unclosedThink));
        Assert.AreEqual(0, LlmMatchGuardrails.ParseQueries("""<think>draft {"queries": ["wrong"]}""").Count);

        // Degenerate repeated unclosed braces or <think> tags must stay linear/bounded and finish quickly.
        var degenerateBraces = new string('{', 200_000);
        Assert.IsNull(LlmMatchGuardrails.ExtractJsonObject(degenerateBraces));
        var degenerateThink = string.Concat(Enumerable.Repeat("<think>", 25_000));
        Assert.IsNull(LlmMatchGuardrails.ExtractJsonObject(degenerateThink));

        // ExtractAssistantContent returns null cleanly on non-object JSON roots or null choice entries.
        Assert.IsNull(OpenAiCompatibleLlmTrackMatcher.ExtractAssistantContent("[]"));
        Assert.IsNull(OpenAiCompatibleLlmTrackMatcher.ExtractAssistantContent("null"));
        Assert.IsNull(OpenAiCompatibleLlmTrackMatcher.ExtractAssistantContent("""{"choices":[null]}"""));

        // LlmMatchSettings.ToString() must never expose ApiKey.
        var cfg = new LlmMatchSettings(true, "https://api.openai.com/v1", "sk-super-secret", "gpt-4o-mini",
            new LlmProviderConfig("https://api.groq.com/openai/v1", "sk-backup-secret", "qwen/qwen3.8-27b"));
        Assert.IsFalse(cfg.ToString().Contains("sk-super-secret", StringComparison.Ordinal));
        Assert.IsFalse(cfg.ToString().Contains("sk-backup-secret", StringComparison.Ordinal));

        // Provider preset resolution expands shorthand IDs and identifies matching presets.
        Assert.AreEqual("https://api.groq.com/openai/v1", LlmMatchGuardrails.ResolvePresetOrEndpoint("groq"));
        Assert.AreEqual("https://generativelanguage.googleapis.com/v1beta/openai", LlmMatchGuardrails.ResolvePresetOrEndpoint("gemini"));
        Assert.AreEqual("http://localhost:11434/v1", LlmMatchGuardrails.ResolvePresetOrEndpoint("ollama"));
        Assert.AreEqual("groq", LlmMatchGuardrails.MatchPresetForEndpoint("https://api.groq.com/openai/v1/chat/completions").Id);
        Assert.AreEqual(LlmMatchGuardrails.CustomPresetId, LlmMatchGuardrails.MatchPresetForEndpoint("https://custom.example.com/v1").Id);
    }

    [TestMethod]
    public void Guardrails_AcceptCrossScriptAndLegitimateMasterDeltaButRejectCoversLiveAndWildDurations()
    {
        var zhouSource = Track("sp-1", "若梦 (《与君歌》电视剧主题曲)", "Zhou Shen", "若梦 (《与君歌》电视剧主题曲)", "244");
        var zhouCandidate = Track("2468218445", "若梦", "周深", "若梦", "244");
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(zhouSource, zhouCandidate, out _));

        var steeperSource = Track("sp-2", "Steeper", "Ash O'Connor, Curbi", "You / Steeper", "251");
        var steeperCandidate = Track("3794588382", "Steeper", "Ash O'Connor, Curbi", "You / Steeper", "236");
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(steeperSource, steeperCandidate, out _));

        // Studio album with the word "Live" in its own name should not be falsely blocked.
        var holeSource = Track("sp-hole", "Violet", "Hole", "Live Through This", "205");
        var holeCandidate = Track("dz-hole", "Violet", "Hole", "Live Through This", "205");
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(holeSource, holeCandidate, out _));

        // Reject live, tour, piano cover, karaoke, tribute, lofi, remix, and wild duration mismatches.
        var studioSource = Track("sp-3", "CLIK CLAK", "BABYMONSTER", "DRIP", "169");
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(studioSource, Track("1", "CLIK CLAK (Live Version)", "BABYMONSTER", "2025 WORLD TOUR", "168"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(studioSource, Track("2", "CLIK CLAK (Piano Cover)", "Pianella Piano", "Piano Collection", "166"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(studioSource, Track("3", "CLIK CLAK (Originally Performed by BABYMONSTER)", "Troy", "Karaoke", "167"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(studioSource, Track("4", "CLIK CLAK (DJ Remix)", "DJ X", "Remixes", "169"), out _));

        var ikonSource = Track("sp-4", "LOVE SCENARIO", "iKON", "Return", "209");
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(ikonSource, Track("5", "LOVE SCENARIO (iKON JAPAN TOUR 2018)", "iKON", "iKON JAPAN TOUR 2018", "211"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(ikonSource, Track("6", "Love Scenario [backing version]", "Party Tyme", "Pop Male Hits", "207"), out _));

        var izoneSource = Track("sp-5", "Panorama", "IZ*ONE", "One-reeler / Act IV", "222");
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(izoneSource, Track("7", "Panorama", "Other Artist", "Short Clip", "44"), out _));

        // Allow instrumental candidate when source itself is instrumental, and reject plain studio candidate for an instrumental source (symmetric).
        var instSource = Track("sp-6", "Ghost (Instrumental)", "Trap Nation", "Revenge", "255");
        var instCandidate = Track("8", "Ghost (Instrumental)", "Trap Nation", "Revenge", "255");
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(instSource, instCandidate, out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(instSource, Track("9", "Ghost", "Trap Nation", "Revenge", "255"), out _));

        // Cross-marker independence: a song literally titled "Lullaby" must still reject karaoke or 8-bit covers.
        var lullabySource = Track("sp-lull", "Lullaby", "The Cure", "Disintegration", "249");
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(lullabySource, Track("10", "Lullaby (Karaoke Version)", "The Cure", "Hits", "249"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(lullabySource, Track("11", "Lullaby", "8-Bit Arcade", "By Request", "249"), out _));

        // Artist-level karaoke/tribute markers must be caught even when title and album look clean.
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(studioSource, Track("12", "CLIK CLAK", "ProSource Karaoke Band", "K-Pop Hits", "169"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(studioSource, Track("13", "CLIK CLAK", "Piano Tribute Players", "Pop Hits", "169"), out _));

        // Studio titles containing the word "Live" must still reject real live recordings.
        var liveForever = Track("sp-lf", "Live Forever", "Oasis", "Definitely Maybe", "276");
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(liveForever, Track("14", "Live Forever", "Oasis", "Definitely Maybe", "276"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(liveForever, Track("15", "Live Forever (Live at Wembley)", "Oasis", "Definitely Maybe", "276"), out _));

        // Catch "a cappella", "(Inst.)", "Off Vocal", and acoustic/instrumental album editions.
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(studioSource, Track("16", "CLIK CLAK (A Cappella)", "BABYMONSTER", "DRIP", "169"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(studioSource, Track("17", "CLIK CLAK (Inst.)", "BABYMONSTER", "DRIP", "169"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(studioSource, Track("18", "CLIK CLAK (Off Vocal)", "BABYMONSTER", "DRIP", "169"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(studioSource, Track("19", "CLIK CLAK", "BABYMONSTER", "Acoustic Sessions", "169"), out _));
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(Track("sp-inst-word", "Instant Crush", "Daft Punk", "RAM", "337"), Track("20", "Instant Crush", "Daft Punk", "RAM", "337"), out _));

        // Multi-word disqualifying markers must not match across Title/Album/Artists boundaries (source album differs so candidateHas would reject if concatenated).
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(
            Track("sp-cross-1", "Music", "Some Artist", "Single", "200"),
            Track("21", "Music", "Some Artist", "Box", "200"), out _));
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(
            Track("sp-cross-2", "Cover", "Artist A", "Single", "200"),
            Track("22", "Cover", "Artist A", "By Design", "200"), out _));
    }

    [TestMethod]
    public async Task Matcher_ResolvesCrossScriptTrackThroughTwoStagesAndSkipsWhenDisabled()
    {
        var settings = new InMemorySettings();
        var llmHandler = new ScriptedLlmHandler(
            ("""{"queries": ["周深 若梦", "若梦"]}""", HttpStatusCode.OK),
            ("""{"selected_id": "2468218445", "confidence": "high", "reason": "Zhou Shen is 周深"}""", HttpStatusCode.OK));
        using var httpClient = new HttpClient(llmHandler);
        using var matcher = new OpenAiCompatibleLlmTrackMatcher(settings, injectedHttpClient: httpClient);

        var sourceSong = Track("1CjXdRw1MHQRja4V3DDC4m", "若梦 (《与君歌》电视剧主题曲)", "Zhou Shen", "若梦 (《与君歌》电视剧主题曲)", "244");
        var preview = Track("2468218445", "若梦", "周深", "若梦", "244");
        var full = Track("2468218445", "若梦", "周深", "若梦", "244", isrc: "HKG732288170");

        // Disabled by default: zero LLM calls.
        var disabledResult = await matcher.MatchAsync(
            sourceSong, SourceIds.Deezer, "Deezer",
            (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([preview]),
            (_, _) => Task.FromResult<SongSearchObject?>(full),
            CancellationToken.None);
        Assert.IsNull(disabledResult);
        Assert.AreEqual(0, llmHandler.RequestCount);

        // Enable with valid HTTPS config.
        await settings.SaveSettingAsync(SettingKeys.LlmMatchEnabled, true);
        await settings.SaveSettingAsync(SettingKeys.LlmMatchEndpoint, "https://api.groq.com/openai/v1");
        await settings.SaveSettingAsync(SettingKeys.LlmMatchModel, "llama-3.3-70b-versatile");
        await settings.SaveSettingAsync(SettingKeys.LlmMatchApiKey, "secret-test-key");

        var queriesExecuted = new List<string>();
        var matched = await matcher.MatchAsync(
            sourceSong, SourceIds.Deezer, "Deezer",
            (q, _, _) =>
            {
                queriesExecuted.Add(q);
                return Task.FromResult<IReadOnlyList<SongSearchObject>>(q == "周深 若梦" ? [preview] : []);
            },
            (id, _) => Task.FromResult<SongSearchObject?>(id == "2468218445" ? full : null),
            CancellationToken.None);

        Assert.IsNotNull(matched);
        Assert.AreEqual("2468218445", matched.Id);
        Assert.AreEqual("HKG732288170", matched.Isrc);
        Assert.AreEqual(2, llmHandler.RequestCount);
        CollectionAssert.AreEqual(new[] { "周深 若梦", "若梦" }, queriesExecuted);
        Assert.AreEqual("Bearer secret-test-key", llmHandler.LastAuthHeader);
    }

    [TestMethod]
    public async Task Matcher_SkipsStage2WhenAllCandidatesFailPreFilterAndRejectsHallucinatedOrLowConfidencePicks()
    {
        var settings = await ConfiguredSettingsAsync();
        var clikClak = Track("sp-clik", "CLIK CLAK", "BABYMONSTER", "DRIP", "169");
        var onlyBadCandidates = new[]
        {
            Track("live-1", "CLIK CLAK (Live Version)", "BABYMONSTER", "2025 WORLD TOUR", "168"),
            Track("piano-1", "CLIK CLAK (Piano Cover)", "Pianella Piano", "Piano Collection", "166"),
        };

        var handler1 = new ScriptedLlmHandler(("""{"queries": ["BABYMONSTER CLIK CLAK"]}""", HttpStatusCode.OK));
        using (var client = new HttpClient(handler1))
        using (var matcher = new OpenAiCompatibleLlmTrackMatcher(settings, injectedHttpClient: client))
        {
            var matched = await matcher.MatchAsync(
                clikClak, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>(onlyBadCandidates),
                (_, _) => Task.FromResult<SongSearchObject?>(onlyBadCandidates[0]),
                CancellationToken.None);
            Assert.IsNull(matched);
            Assert.AreEqual(1, handler1.RequestCount, "Stage 2 must be skipped when zero candidates survive deterministic pre-filtering.");
        }

        // Hallucinated ID or medium confidence must be rejected even if candidates survive pre-filtering.
        var validCandidate = Track("real-1", "CLIK CLAK", "BABYMONSTER", "DRIP", "169");
        var handler2 = new ScriptedLlmHandler(
            ("""{"queries": ["BABYMONSTER CLIK CLAK"]}""", HttpStatusCode.OK),
            ("""{"selected_id": "hallucinated-999", "confidence": "high"}""", HttpStatusCode.OK),
            ("""{"queries": ["BABYMONSTER CLIK CLAK"]}""", HttpStatusCode.OK),
            ("""{"selected_id": "real-1", "confidence": "medium"}""", HttpStatusCode.OK));
        using (var client = new HttpClient(handler2))
        using (var matcher = new OpenAiCompatibleLlmTrackMatcher(settings, injectedHttpClient: client))
        {
            Assert.IsNull(await matcher.MatchAsync(
                clikClak, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([validCandidate]),
                (_, _) => Task.FromResult<SongSearchObject?>(validCandidate),
                CancellationToken.None));

            Assert.IsNull(await matcher.MatchAsync(
                clikClak, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([validCandidate]),
                (_, _) => Task.FromResult<SongSearchObject?>(validCandidate),
                CancellationToken.None));
        }
    }

    [TestMethod]
    public async Task Matcher_Retries400WithoutTemperatureHandlesAuthBackoffAndSupportsLoopbackWithoutKey()
    {
        var settings = await ConfiguredSettingsAsync(endpoint: "http://localhost:11434/v1", apiKey: "");
        var handler = new ScriptedLlmHandler(
            ("""{"error":{"message":"temperature is not supported for this model"}}""", HttpStatusCode.BadRequest),
            ("""{"queries": ["周深 若梦"]}""", HttpStatusCode.OK),
            ("""{"selected_id": "2468218445", "confidence": "high"}""", HttpStatusCode.OK));

        using (var client = new HttpClient(handler))
        using (var matcher = new OpenAiCompatibleLlmTrackMatcher(settings, injectedHttpClient: client))
        {
            var source = Track("sp-1", "若梦 (《与君歌》电视剧主题曲)", "Zhou Shen", "若梦", "244");
            var candidate = Track("2468218445", "若梦", "周深", "若梦", "244");

            var matched = await matcher.MatchAsync(
                source, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([candidate]),
                (_, _) => Task.FromResult<SongSearchObject?>(candidate),
                CancellationToken.None);

            Assert.IsNotNull(matched);
            Assert.AreEqual("2468218445", matched.Id);
            Assert.IsNull(handler.LastAuthHeader, "Loopback endpoint with empty API key must not send an Authorization header.");
            Assert.IsTrue(handler.RequestBodies[0].Contains("\"temperature\"", StringComparison.Ordinal));
            Assert.IsFalse(handler.RequestBodies[1].Contains("\"temperature\"", StringComparison.Ordinal));
            Assert.IsFalse(handler.RequestBodies[2].Contains("\"temperature\"", StringComparison.Ordinal), "Stage 2 should remember that this model rejects temperature.");
        }

        // Blank-title ISRC-only seeds must bail out with zero LLM requests.
        var blankTitleHandler = new ScriptedLlmHandler(("""{"queries": ["hallucinated"]}""", HttpStatusCode.OK));
        using (var client = new HttpClient(blankTitleHandler))
        using (var matcher = new OpenAiCompatibleLlmTrackMatcher(settings, injectedHttpClient: client))
        {
            var isrcOnlySeed = Track("sp-blank", "", "", "", "0", isrc: "USRC17607839");
            Assert.IsNull(await matcher.MatchAsync(isrcOnlySeed, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([]),
                (_, _) => Task.FromResult<SongSearchObject?>(null), CancellationToken.None));
            Assert.AreEqual(0, blankTitleHandler.RequestCount);
        }

        // HTTP-date Retry-After > 5s must not fall through to a 1s retry, and long echoed API keys crossing char 180 must be fully redacted before truncation.
        var longSecretKey = "sk-proj-" + new string('A', 160) + "TAIL999";
        var retryAndScrubHandler = new RawResponseHandler(
            () =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":{"message":"Rate limited"}}""", Encoding.UTF8, "application/json"),
                };
                resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(60));
                return resp;
            },
            () => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    error = new { message = "Incorrect API key provided: " + longSecretKey + " (please verify your credentials)" },
                }), Encoding.UTF8, "application/json"),
            });
        using (var client = new HttpClient(retryAndScrubHandler))
        using (var matcher = new OpenAiCompatibleLlmTrackMatcher(await ConfiguredSettingsAsync(apiKey: longSecretKey), injectedHttpClient: client))
        {
            var rateLimited = await matcher.TestConnectionAsync(
                new LlmProviderConfig("https://api.openai.com/v1", longSecretKey, "gpt-4o-mini"),
                CancellationToken.None);
            Assert.IsFalse(rateLimited.Succeeded);
            Assert.AreEqual(1, retryAndScrubHandler.RequestCount, "Retry-After HTTP-date > 5s must not sleep and retry.");

            var scrubbed = await matcher.TestConnectionAsync(
                new LlmProviderConfig("https://api.openai.com/v1", longSecretKey, "gpt-4o-mini"),
                CancellationToken.None);
            Assert.IsFalse(scrubbed.Succeeded);
            Assert.IsFalse(scrubbed.Message.Contains("sk-proj-", StringComparison.Ordinal), "Long API key crossing the 180-char truncation boundary must be scrubbed before truncation.");
            Assert.IsFalse(scrubbed.Message.Contains("AAAA", StringComparison.Ordinal));
            Assert.IsTrue(scrubbed.Message.Contains("[REDACTED]", StringComparison.Ordinal));
        }

        // Rate-limit adaptive retry (429 with short header delay succeeds), proactive header pacing, and 404 fast-fail + single scrubbed warning.
        var throttleHandler = new RawResponseHandler(
            () =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":{"message":"Slow down"}}""", Encoding.UTF8, "application/json"),
                };
                resp.Headers.TryAddWithoutValidation("x-ratelimit-reset-requests", "50ms");
                return resp;
            },
            () =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = """{"queries": ["周深 若梦"]}""" } } } }), Encoding.UTF8, "application/json"),
                };
                resp.Headers.TryAddWithoutValidation("x-ratelimit-remaining-requests", "0");
                resp.Headers.TryAddWithoutValidation("x-ratelimit-reset-requests", "50ms");
                return resp;
            },
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = """{"selected_id": "2468218445", "confidence": "high"}""" } } } }), Encoding.UTF8, "application/json"),
            });
        using (var client = new HttpClient(throttleHandler))
        using (var matcher = new OpenAiCompatibleLlmTrackMatcher(await ConfiguredSettingsAsync(), injectedHttpClient: client))
        {
            var source = Track("sp-rl", "若梦", "Zhou Shen", "若梦", "244");
            var candidate = Track("2468218445", "若梦", "周深", "若梦", "244");
            var matched = await matcher.MatchAsync(source, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([candidate]),
                (_, _) => Task.FromResult<SongSearchObject?>(candidate), CancellationToken.None);
            Assert.IsNotNull(matched);
            Assert.AreEqual(3, throttleHandler.RequestCount, "First 429 should retry after x-ratelimit-reset-requests and succeed.");
        }

        // 404 model_not_found pauses repeated calls and emits one scrubbed diagnostic warning.
        var warnings = new List<string>();
        var notFoundHandler = new RawResponseHandler(
            () => new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"error":{"message":"The model `old-model` does not exist for key sk-404-secret"}}""", Encoding.UTF8, "application/json"),
            });
        using (var client = new HttpClient(notFoundHandler))
        using (var matcher = new OpenAiCompatibleLlmTrackMatcher(
            await ConfiguredSettingsAsync(apiKey: "sk-404-secret", model: "old-model"),
            injectedHttpClient: client,
            diagnosticWarning: warnings.Add))
        {
            var source = Track("sp-404", "若梦", "Zhou Shen", "若梦", "244");
            Assert.IsNull(await matcher.MatchAsync(source, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([]),
                (_, _) => Task.FromResult<SongSearchObject?>(null), CancellationToken.None));
            Assert.IsNull(await matcher.MatchAsync(source, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([]),
                (_, _) => Task.FromResult<SongSearchObject?>(null), CancellationToken.None));
            Assert.AreEqual(1, notFoundHandler.RequestCount, "404 model_not_found should fast-fail subsequent tracks for the same config.");
            Assert.AreEqual(1, warnings.Count);
            Assert.IsFalse(warnings[0].Contains("sk-404-secret", StringComparison.Ordinal));
            Assert.IsTrue(warnings[0].Contains("config models", StringComparison.OrdinalIgnoreCase));
        }

        // ListModelsAsync filters out non-chat audio/guard/inactive models and scrubs keys on errors.
        var modelsHandler = new RawResponseHandler(
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"data":[
                      {"id":"whisper-large-v3","active":true},
                      {"id":"canopylabs/orpheus-v1-english","active":true},
                      {"id":"meta-llama/llama-prompt-guard-2-86m","active":true},
                      {"id":"openai/gpt-oss-safeguard-20b","active":true},
                      {"id":"deprecated-chat-model","active":false},
                      {"id":"qwen/qwen3.8-27b","active":true},
                      {"id":"openai/gpt-oss-20b","active":true}
                    ]}
                    """, Encoding.UTF8, "application/json"),
            },
            () => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":{"message":"Bad key sk-models-secret"}}""", Encoding.UTF8, "application/json"),
            });
        using (var client = new HttpClient(modelsHandler))
        using (var matcher = new OpenAiCompatibleLlmTrackMatcher(await ConfiguredSettingsAsync(), injectedHttpClient: client))
        {
            var listed = await matcher.ListModelsAsync(new LlmProviderConfig("https://api.groq.com/openai/v1", "k", ""), CancellationToken.None);
            Assert.IsTrue(listed.Succeeded, listed.Message);
            CollectionAssert.AreEqual(new[] { "openai/gpt-oss-20b", "qwen/qwen3.8-27b" }, listed.Models.ToArray());

            var failedList = await matcher.ListModelsAsync(new LlmProviderConfig("https://api.groq.com/openai/v1", "sk-models-secret", ""), CancellationToken.None);
            Assert.IsFalse(failedList.Succeeded);
            Assert.IsFalse(failedList.Message.Contains("sk-models-secret", StringComparison.Ordinal));
            Assert.IsTrue(failedList.Message.Contains("[REDACTED]", StringComparison.Ordinal));
        }

        // Cancellation during a non-throwing search or hydration must propagate OperationCanceledException.
        var cancelHandler = new ScriptedLlmHandler(
            ("""{"queries": ["周深 若梦"]}""", HttpStatusCode.OK),
            ("""{"queries": ["周深 若梦"]}""", HttpStatusCode.OK),
            ("""{"selected_id": "2468218445", "confidence": "high"}""", HttpStatusCode.OK));
        using (var client = new HttpClient(cancelHandler))
        using (var matcher = new OpenAiCompatibleLlmTrackMatcher(await ConfiguredSettingsAsync(), injectedHttpClient: client))
        {
            var source = Track("sp-c", "若梦", "Zhou Shen", "若梦", "244");
            var candidate = Track("2468218445", "若梦", "周深", "若梦", "244");

            using var cts1 = new CancellationTokenSource();
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(async () =>
                await matcher.MatchAsync(source, SourceIds.Spotify, "Spotify",
                    (_, _, _) => { cts1.Cancel(); return Task.FromResult<IReadOnlyList<SongSearchObject>>([]); },
                    (_, _) => Task.FromResult<SongSearchObject?>(candidate), cts1.Token));

            using var cts2 = new CancellationTokenSource();
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(async () =>
                await matcher.MatchAsync(source, SourceIds.Spotify, "Spotify",
                    (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([candidate]),
                    (_, _) => { cts2.Cancel(); return Task.FromResult<SongSearchObject?>(candidate); }, cts2.Token));
        }

        // 401 pauses repeated calls for the same key, and updating the key immediately recovers.
        var remoteSettings = await ConfiguredSettingsAsync(endpoint: "https://api.openai.com/v1", apiKey: "bad-key");
        var authHandler = new ScriptedLlmHandler(
            ("""{"error":{"message":"Invalid API key"}}""", HttpStatusCode.Unauthorized),
            ("""{"queries": ["周深 若梦"]}""", HttpStatusCode.OK),
            ("""{"selected_id": "2468218445", "confidence": "high"}""", HttpStatusCode.OK));
        using (var client = new HttpClient(authHandler))
        using (var matcher = new OpenAiCompatibleLlmTrackMatcher(remoteSettings, injectedHttpClient: client))
        {
            var source = Track("sp-1", "若梦", "Zhou Shen", "若梦", "244");
            var candidate = Track("2468218445", "若梦", "周深", "若梦", "244");

            Assert.IsNull(await matcher.MatchAsync(source, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([candidate]),
                (_, _) => Task.FromResult<SongSearchObject?>(candidate), CancellationToken.None));
            Assert.AreEqual(1, authHandler.RequestCount);

            // Second call with the same bad key is short-circuited without hitting the network.
            Assert.IsNull(await matcher.MatchAsync(source, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([candidate]),
                (_, _) => Task.FromResult<SongSearchObject?>(candidate), CancellationToken.None));
            Assert.AreEqual(1, authHandler.RequestCount);

            // Updating the key changes the config fingerprint and immediately succeeds.
            await remoteSettings.SaveSettingAsync(SettingKeys.LlmMatchApiKey, "good-key");
            var recovered = await matcher.MatchAsync(source, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([candidate]),
                (_, _) => Task.FromResult<SongSearchObject?>(candidate), CancellationToken.None);
            Assert.IsNotNull(recovered);
            Assert.AreEqual("2468218445", recovered.Id);
            Assert.AreEqual(3, authHandler.RequestCount);

            var testOk = await matcher.TestConnectionAsync(
                new LlmProviderConfig("https://api.openai.com/v1", "good-key", "gpt-4o-mini"),
                CancellationToken.None);
            Assert.IsFalse(testOk.Succeeded); // Scripted handler queue exhausted -> graceful error message
        }

        // Failover to backup provider when primary hits 429 rate limit.
        var failoverSettings = await ConfiguredSettingsAsync(endpoint: "https://api.groq.com/openai/v1", apiKey: "groq-key", model: "qwen/qwen3.8-27b");
        await failoverSettings.SaveSettingAsync(SettingKeys.LlmMatchFallbackEndpoint, "https://generativelanguage.googleapis.com/v1beta/openai");
        await failoverSettings.SaveSettingAsync(SettingKeys.LlmMatchFallbackApiKey, "gemini-key");
        await failoverSettings.SaveSettingAsync(SettingKeys.LlmMatchFallbackModel, "gemini-2.5-flash-lite");

        var hostsHit = new List<string>();
        var failoverHandler = new RoutingHandler(req =>
        {
            hostsHit.Add(req.RequestUri!.Host);
            if (req.RequestUri.Host == "api.groq.com")
            {
                var r429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":{"message":"Rate limit reached"}}""", Encoding.UTF8, "application/json"),
                };
                r429.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(10));
                return r429;
            }
            var content = hostsHit.Count(h => h == "generativelanguage.googleapis.com") == 1
                ? """{"queries": ["周深 若梦"]}"""
                : """{"selected_id": "2468218445", "confidence": "high"}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } }), Encoding.UTF8, "application/json"),
            };
        });
        using (var client = new HttpClient(failoverHandler))
        using (var matcher = new OpenAiCompatibleLlmTrackMatcher(failoverSettings, injectedHttpClient: client))
        {
            var source = Track("sp-fo", "若梦", "Zhou Shen", "若梦", "244");
            var candidate = Track("2468218445", "若梦", "周深", "若梦", "244");
            var matched = await matcher.MatchAsync(source, SourceIds.Deezer, "Deezer",
                (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([candidate]),
                (_, _) => Task.FromResult<SongSearchObject?>(candidate), CancellationToken.None);
            Assert.IsNotNull(matched);
            Assert.AreEqual("2468218445", matched.Id);
            // Stage 1 hits Groq (429), immediately fails over to Gemini; Stage 2 skips cooling Groq and uses Gemini directly.
            CollectionAssert.AreEqual(new[] { "api.groq.com", "generativelanguage.googleapis.com", "generativelanguage.googleapis.com" }, hostsHit);
        }
    }

    [TestMethod]
    public async Task DeezerSource_UsesLlmFallbackOnlyOnNonStrictNotFoundAndFiltersUnreadableTracks()
    {
        var settings = await ConfiguredSettingsAsync();
        var llmHandler = new ScriptedLlmHandler(
            ("""{"queries": ["周深 若梦"]}""", HttpStatusCode.OK),
            ("""{"selected_id": "2468218445", "confidence": "high"}""", HttpStatusCode.OK));
        using var llmHttp = new HttpClient(llmHandler);
        using var llmMatcher = new OpenAiCompatibleLlmTrackMatcher(settings, injectedHttpClient: llmHttp);

        var deezerCatalog = new FakeDeezerCatalog();
        var deezer = new DeezerSource(settings, null!, llmMatcher)
        {
            restClient = new RestHelper("https://catalog.test", handler: deezerCatalog),
        };

        var zhouSong = Track("1CjXdRw1MHQRja4V3DDC4m", "若梦 (《与君歌》电视剧主题曲)", "Zhou Shen", "若梦 (《与君歌》电视剧主题曲)", "244", isrc: "HKG731595526");

        // Strict ISRC mode must never call the LLM.
        var strictMiss = await deezer.FindEquivalentAsync(zhouSong, zhouSong.Isrc, CancellationToken.None, isrcOnly: true);
        Assert.AreEqual(MatchKind.NotFound, strictMiss.Kind);
        Assert.IsFalse(strictMiss.UsedLlm);
        Assert.AreEqual(0, llmHandler.RequestCount);

        // Non-strict mode falls back to LLM after deterministic miss, ignores unreadable preview tracks, and hydrates via GetReadableTrackAsync.
        var match = await deezer.FindEquivalentAsync(zhouSong, zhouSong.Isrc, CancellationToken.None, isrcOnly: false);
        Assert.AreEqual(MatchKind.Close, match.Kind);
        Assert.IsTrue(match.UsedLlm);
        Assert.IsNotNull(match.Track);
        Assert.AreEqual("2468218445", match.Track.Id);
        Assert.AreEqual("周深", match.Track.Artists);
        Assert.AreEqual("HKG732288170", match.Track.Isrc);
        Assert.AreEqual(2, llmHandler.RequestCount);
        Assert.IsFalse(llmHandler.RequestBodies[1].Contains("9999999", StringComparison.Ordinal), "Unreadable Deezer tracks must never be passed to the LLM.");
    }

    [TestMethod]
    public void ConversionResultEntry_PreservesUsedLlmFlagAndLlmBadgeVisibility()
    {
        var before = new FluentDL.ViewModels.QueueObject(Track("sp-1", "若梦", "Zhou Shen", "若梦", "244"));
        var after = new FluentDL.ViewModels.QueueObject(Track("dz-1", "若梦", "周深", "若梦", "244"));

        var deterministicEntry = new FluentDL.Helpers.ConversionResultEntry(StatusLevel.Warning, before, after, (0, 0));
        var llmEntry = new FluentDL.Helpers.ConversionResultEntry(StatusLevel.Warning, before, after, (1, 0), usedLlm: true);

        Assert.IsFalse(deterministicEntry.UsedLlm);
        Assert.IsTrue(llmEntry.UsedLlm);
        Assert.AreEqual(Microsoft.UI.Xaml.Visibility.Collapsed, FluentDL.Views.ConversionComparisonRow.LlmBadgeVisibility(false));
        Assert.AreEqual(Microsoft.UI.Xaml.Visibility.Visible, FluentDL.Views.ConversionComparisonRow.LlmBadgeVisibility(true));
    }

    private static SongSearchObject Track(string id, string title, string artists, string album, string duration, string? isrc = null) =>
        new()
        {
            Id = id,
            Title = title,
            Artists = artists,
            AlbumName = album,
            Duration = duration,
            Isrc = isrc,
            Source = SourceIds.Spotify,
        };

    private static async Task<InMemorySettings> ConfiguredSettingsAsync(
        string endpoint = "https://api.groq.com/openai/v1",
        string apiKey = "test-key",
        string model = "llama-3.3-70b-versatile")
    {
        var settings = new InMemorySettings();
        await settings.SaveSettingAsync(SettingKeys.LlmMatchEnabled, true);
        await settings.SaveSettingAsync(SettingKeys.LlmMatchEndpoint, endpoint);
        await settings.SaveSettingAsync(SettingKeys.LlmMatchApiKey, apiKey);
        await settings.SaveSettingAsync(SettingKeys.LlmMatchModel, model);
        return settings;
    }

    private sealed class InMemorySettings : ILocalSettingsService
    {
        private readonly Dictionary<string, object?> values = new(StringComparer.Ordinal);

        public Task<T?> ReadSettingAsync<T>(string key) =>
            Task.FromResult(values.TryGetValue(key, out var val) && val is T typed ? typed : default);

        public Task SaveSettingAsync<T>(string key, T value)
        {
            values[key] = value;
            return Task.CompletedTask;
        }

        public Task<string> ExportSettingsAsync() => Task.FromResult("{}");
        public Task<string?> ImportSettingsAsync(string json) => Task.FromResult<string?>(null);
        public Task ClearSettings() { values.Clear(); return Task.CompletedTask; }
    }

    private sealed class ScriptedLlmHandler(params (string Body, HttpStatusCode Status)[] responses) : HttpMessageHandler
    {
        private readonly Queue<(string Body, HttpStatusCode Status)> queue = new(responses);
        public int RequestCount { get; private set; }
        public string? LastAuthHeader { get; private set; }
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            LastAuthHeader = request.Headers.Authorization?.ToString();
            RequestBodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));

            if (queue.Count == 0)
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":{"message":"No scripted response remaining"}}""", Encoding.UTF8, "application/json"),
                };
            }

            var (body, status) = queue.Dequeue();
            var payload = status == HttpStatusCode.OK
                ? JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = body } } } })
                : body;

            return new HttpResponseMessage(status)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class RawResponseHandler(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> queue = new(responses);
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(queue.Dequeue()());
        }
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class FakeDeezerCatalog : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            object body;
            if (path == "/search")
            {
                var q = HttpUtility.ParseQueryString(uri.Query)["q"] ?? string.Empty;
                body = q == "周深 若梦"
                    ? new
                    {
                        data = new object[]
                        {
                            new { id = "9999999", title = "若梦", readable = false, rank = 999999, duration = "244", artist = new { name = "周深" }, album = new { id = "1", title = "若梦" } },
                            new { id = "2468218445", title = "若梦", readable = true, rank = 142129, duration = "244", artist = new { name = "周深" }, album = new { id = "491695915", title = "若梦" } },
                        },
                    }
                    : new { data = Array.Empty<object>() };
            }
            else if (path == "/track/2468218445")
            {
                body = new
                {
                    id = "2468218445",
                    title = "若梦",
                    readable = true,
                    rank = 142129,
                    isrc = "HKG732288170",
                    duration = "244",
                    artist = new { name = "周深" },
                    album = new { id = "491695915", title = "若梦" },
                };
            }
            else
            {
                body = new { error = new { code = 800, message = "no data" } };
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });
        }
    }

    [TestMethod]
    public void YoutubeHelpers_TitleMatchVersionGuardrailsAndVideoSelectionRejectFalsePositives()
    {
        Assert.IsTrue(YoutubeSource.IsYoutubeTitleMatch("Dreams (2004 Remaster)", "Dreams"));
        Assert.IsTrue(YoutubeSource.IsYoutubeTitleMatch("사랑을 했다 (LOVE SCENARIO)", "LOVE SCENARIO"));
        Assert.IsTrue(YoutubeSource.IsYoutubeTitleMatch("若梦", "若梦 (《与君歌》电视剧主题曲)"));
        Assert.IsFalse(YoutubeSource.IsYoutubeTitleMatch("Chicago", "Go"));
        Assert.IsFalse(YoutubeSource.IsYoutubeTitleMatch("Turn It Up", "10 Before 12"));

        Assert.IsTrue(YoutubeSource.IsCompilationAlbumArtist("Various Artists"));
        Assert.IsTrue(YoutubeSource.IsCompilationAlbumArtist("群星"));
        Assert.IsFalse(YoutubeSource.IsCompilationAlbumArtist("Fleetwood Mac"));

        Assert.IsTrue(YoutubeSource.IsYoutubeArtistMatch("IZ*ONE (아이즈원)", "IZ*ONE"));
        Assert.IsTrue(YoutubeSource.IsYoutubeArtistMatch("摩登兄弟刘宇宁", "刘宇宁"));
        Assert.IsTrue(YoutubeSource.IsYoutubeArtistMatch("AI", "AI"));
        Assert.IsFalse(YoutubeSource.IsYoutubeArtistMatch("99", "Nonexistent Indie Band 999"));
        Assert.IsFalse(YoutubeSource.IsYoutubeArtistMatch("AI", "The Chainsmokers"));

        var loveScenario = new SongSearchObject
        {
            Source = "spotify",
            Id = "sp-1",
            Title = "LOVE SCENARIO",
            Artists = "iKON",
            AlbumName = "Return",
            Duration = "209",
        };
        Assert.IsTrue(YoutubeSource.IsAcceptableYoutubeCandidate(loveScenario, "사랑을 했다 (LOVE SCENARIO)", "iKON", "Return", TimeSpan.FromSeconds(210)));
        Assert.IsFalse(YoutubeSource.IsAcceptableYoutubeCandidate(loveScenario, "iKON - '사랑을 했다 (LOVE SCENARIO)' DANCE PRACTICE VIDEO", "iKON", "", TimeSpan.FromSeconds(210)));

        var dreams = new SongSearchObject
        {
            Source = "spotify",
            Id = "sp-2",
            Title = "Dreams",
            Artists = "Fleetwood Mac",
            AlbumName = "Rumours",
            Duration = "257",
        };
        Assert.IsTrue(YoutubeSource.IsAcceptableYoutubeCandidate(dreams, "Dreams (2004 Remaster)", "Fleetwood Mac", "Rumours", TimeSpan.FromSeconds(258)));
        Assert.IsFalse(YoutubeSource.IsAcceptableYoutubeCandidate(dreams, "Dreams (Live 1982)", "Fleetwood Mac", "Mirage", TimeSpan.FromSeconds(258)));

        var supine = new SongSearchObject
        {
            Source = "spotify",
            Id = "sp-3",
            Title = "Supine",
            Artists = "Trap Nation",
            AlbumName = "Revenge",
            Duration = "235",
        };
        Assert.IsFalse(YoutubeSource.IsAcceptableYoutubeCandidate(supine, "Only on the left side crip chimpmunks version", "cripwalker200", "", TimeSpan.FromSeconds(235)));

        // Video pass selection: must require BOTH artist AND title (rejects old Pass 2 channel-only, Pass 6 title-only, Pass 7 blind results[0])
        static YoutubeExplode.Search.VideoSearchResult Video(string id, string title, string channel, int sec) =>
            new(
                new YoutubeExplode.Videos.VideoId(id),
                title,
                new YoutubeExplode.Common.Author(new YoutubeExplode.Channels.ChannelId("UC1234567890123456789012"), channel),
                TimeSpan.FromSeconds(sec),
                []);

        var trapNationFalsePositives = new[]
        {
            Video("4wpN5XAPoTc", "Justin Bieber - What Do You Mean (Angelika Vee Cover) [Justin Caruso Remix]", "Trap Nation", 255),
            Video("rpZzIc869_U", "Travis Porter - Upside Down", "MeVsYou14", 225),
            Video("S6RWY8OYwbk", "Anikdote - Turn It Up", "NoCopyrightSounds", 249),
        };
        Assert.IsNull(YoutubeSource.SelectBestVideoResult(trapNationFalsePositives, "Ghost", ["trap nation"]));
        Assert.IsNull(YoutubeSource.SelectBestVideoResult(trapNationFalsePositives, "Upside Down", ["trap nation"]));
        Assert.IsNull(YoutubeSource.SelectBestVideoResult(trapNationFalsePositives, "10 Before 12", ["trap nation"]));

        var genuineVideos = new[]
        {
            Video("other123456", "Unrelated Track", "Random Channel", 257),
            Video("swJOIjjW69U", "Dreams (2004 Remaster)", "Fleetwood Mac", 258),
        };
        var picked = YoutubeSource.SelectBestVideoResult(genuineVideos, "Dreams", ["fleetwood mac"]);
        Assert.IsNotNull(picked);
        Assert.AreEqual("swJOIjjW69U", picked.Id.Value);
    }

    [TestMethod]
    public void Guardrails_SameScriptLatinTitleFloorBlocksWeakModelHallucinationsWithoutBlockingCrossScript()
    {
        static SongSearchObject Track(string title, string artists, string duration = "220") => new()
        {
            Source = "spotify",
            Id = "id",
            Title = title,
            Artists = artists,
            AlbumName = "",
            Duration = duration,
        };

        // Blocks all weak-model Latin hallucinations observed on allam-2-7b
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(Track("Sultan", "Trap Nation", "211"), Track("Pesin (Mastered)", "Limerick", "211"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(Track("Inception", "Trap Nation", "233"), Track("Speech", "King Tut", "233"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(Track("Cruel Summer", "strawberrychuu, JO YURI", "183"), Track("GLASSY", "JO YURI", "183"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(Track("Supine", "Trap Nation", "235"), Track("Exercise Index - Supine Cable Side Laterals", "mountaindog1", "235"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(Track("Dollar for Dollar - Special Version", "2many_opps", "185"), Track("Need A Dollar", "Zillionaire Doe", "183"), out _));
        Assert.IsFalse(LlmMatchGuardrails.IsAcceptableCandidate(Track("Ghost", "Trap Nation", "255"), Track("FATE - GHOSTS", "Trap Nation", "255"), out _));

        // Preserves genuine Latin matches, YouTube "Artist - Title" uploads, and cross-script CJK/Korean titles
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(Track("Dreams", "Fleetwood Mac", "257"), Track("Dreams (2004 Remaster)", "Fleetwood Mac", "258"), out _));
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(Track("Dreams", "Fleetwood Mac", "257"), Track("Fleetwood Mac - Dreams (Official Audio)", "Fleetwood Mac", "258"), out _));
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(Track("Don't Stop", "Fleetwood Mac", "191"), Track("Dont Stop", "Fleetwood Mac", "191"), out _));
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(Track("LOVE SCENARIO", "iKON", "209"), Track("사랑을 했다 (LOVE SCENARIO)", "iKON", "210"), out _));
        Assert.IsTrue(LlmMatchGuardrails.IsAcceptableCandidate(Track("Like A Dream", "Zhou Shen", "244"), Track("若梦", "周深", "245"), out _));

        // Google AI Studio non-chat models (Live API, Lyria, Genie, Nano Banana, Image, AQA, Robotics, Decision) are filtered out of Fetch models.
        var filteredGoogle = LlmMatchGuardrails.FilterChatModels([
            "models/gemini-3.5-flash-lite",
            "models/gemma-4-31b-it",
            "models/gemini-4-live",
            "models/lyria-4",
            "models/genie-4",
            "models/gemini-nano-banana-3",
            "models/gemini-3.1-flash-image",
            "models/aqa",
            "models/gemini-decision-2",
            "models/gemini-robotics-er-2-preview",
        ]);
        CollectionAssert.AreEquivalent(
            new[] { "models/gemini-3.5-flash-lite", "models/gemma-4-31b-it" },
            filteredGoogle.ToArray());
    }

    [TestMethod]
    public async Task Matcher_SameEndpointSecondModelFailoverDoesNotSharePrimaryCooldown()
    {
        var settings = await ConfiguredSettingsAsync(
            endpoint: "https://api.groq.com/openai/v1",
            apiKey: "gsk-test",
            model: "qwen/qwen3.8-27b");
        await settings.SaveSettingAsync(SettingKeys.LlmMatchFallbackEndpoint, "https://api.groq.com/openai/v1");
        await settings.SaveSettingAsync(SettingKeys.LlmMatchFallbackModel, "openai/gpt-oss-20b");
        await settings.SaveSettingAsync(SettingKeys.LlmMatchFallbackApiKey, "gsk-test");

        var requestedModels = new List<string>();
        var stage = 0;
        var handler = new RoutingHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(body);
            var model = doc.RootElement.GetProperty("model").GetString()!;
            requestedModels.Add(model);

            if (model == "qwen/qwen3.8-27b")
            {
                var rl = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":{"message":"Rate limit reached for model qwen/qwen3.8-27b"}}""", Encoding.UTF8, "application/json"),
                };
                rl.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
                return rl;
            }

            stage++;
            var json = stage == 1
                ? """{"choices":[{"message":{"content":"{\"queries\":[\"周深 若梦\"]}"}}]}"""
                : """{"choices":[{"message":{"content":"{\"selected_id\":\"2468218445\",\"confidence\":\"high\"}"}}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new HttpClient(handler);
        using var matcher = new OpenAiCompatibleLlmTrackMatcher(settings, injectedHttpClient: client);

        var source = Track("sp-1", "若梦 (《与君歌》电视剧主题曲)", "Zhou Shen", "若梦", "244");
        var candidate = Track("2468218445", "若梦", "周深", "若梦", "244");

        var matched = await matcher.MatchAsync(
            source, SourceIds.Deezer, "Deezer",
            (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([candidate]),
            (_, _) => Task.FromResult<SongSearchObject?>(candidate),
            cts.Token);

        Assert.IsNotNull(matched);
        Assert.AreEqual("2468218445", matched.Id);
        // Call 1 hit primary (429 -> cooldown only on qwen), Call 2 immediately spilled to gpt-oss-20b,
        // and Stage 2 (Call 3) routed directly to idle gpt-oss-20b without re-hitting cooling qwen.
        CollectionAssert.AreEqual(
            new[] { "qwen/qwen3.8-27b", "openai/gpt-oss-20b", "openai/gpt-oss-20b" },
            requestedModels);
    }

    [TestMethod]
    public async Task Matcher_OrderedModelListFailsOverAcrossPrimaryModelsThenToBackupModels()
    {
        CollectionAssert.AreEqual(
            new[] { "qwen/qwen3.8-27b", "openai/gpt-oss-20b", "openai/gpt-oss-120b" },
            LlmMatchGuardrails.ParseModelList(" qwen/qwen3.8-27b, openai/gpt-oss-20b , QWEN/QWEN3.8-27B ; openai/gpt-oss-120b ").ToArray());

        var settings = await ConfiguredSettingsAsync(
            endpoint: "https://api.groq.com/openai/v1",
            apiKey: "gsk-test",
            model: "qwen/qwen3.8-27b, openai/gpt-oss-20b");
        await settings.SaveSettingAsync(SettingKeys.LlmMatchFallbackEndpoint, "https://generativelanguage.googleapis.com/v1beta/openai");
        await settings.SaveSettingAsync(SettingKeys.LlmMatchFallbackModel, "models/gemini-3.5-flash-lite, models/gemini-3.1-flash-lite");
        await settings.SaveSettingAsync(SettingKeys.LlmMatchFallbackApiKey, "AIza-test");

        var seen = new List<string>();
        var stage = 0;
        var handler = new RoutingHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(body);
            var model = doc.RootElement.GetProperty("model").GetString()!;
            seen.Add(model);

            // Both Groq models rate-limited + first Gemini model rate-limited -> fourth model (3.1-flash-lite) succeeds!
            if (model is "qwen/qwen3.8-27b" or "openai/gpt-oss-20b" or "models/gemini-3.5-flash-lite")
            {
                var rl = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":{"message":"rate limit"}}""", Encoding.UTF8, "application/json"),
                };
                rl.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
                return rl;
            }

            stage++;
            var json = stage == 1
                ? """{"choices":[{"message":{"content":"{\"queries\":[\"周深 若梦\"]}"}}]}"""
                : """{"choices":[{"message":{"content":"{\"selected_id\":\"2468218445\",\"confidence\":\"high\"}"}}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new HttpClient(handler);
        using var matcher = new OpenAiCompatibleLlmTrackMatcher(settings, injectedHttpClient: client);

        var source = Track("sp-1", "若梦 (《与君歌》电视剧主题曲)", "Zhou Shen", "若梦", "244");
        var candidate = Track("2468218445", "若梦", "周深", "若梦", "244");

        var matched = await matcher.MatchAsync(
            source, SourceIds.Deezer, "Deezer",
            (_, _, _) => Task.FromResult<IReadOnlyList<SongSearchObject>>([candidate]),
            (_, _) => Task.FromResult<SongSearchObject?>(candidate),
            cts.Token);

        Assert.IsNotNull(matched);
        Assert.AreEqual("2468218445", matched.Id);
        // Stage 1 walks qwen -> oss-20b -> 3.5-flash-lite -> 3.1-flash-lite; Stage 2 routes directly to idle 3.1-flash-lite.
        CollectionAssert.AreEqual(
            new[]
            {
                "qwen/qwen3.8-27b",
                "openai/gpt-oss-20b",
                "models/gemini-3.5-flash-lite",
                "models/gemini-3.1-flash-lite",
                "models/gemini-3.1-flash-lite",
            },
            seen);

        // Multi-model TestConnectionAsync reports partial/full status cleanly
        var testHandler = new RoutingHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(body);
            var model = doc.RootElement.GetProperty("model").GetString()!;
            if (model == "missing-model")
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"error":{"message":"not found"}}""", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"choices":[{"message":{"content":"{\"ok\":true}"}}]}""", Encoding.UTF8, "application/json") };
        });
        using var testClient = new HttpClient(testHandler);
        using var testMatcher = new OpenAiCompatibleLlmTrackMatcher(settings, injectedHttpClient: testClient);
        var partial = await testMatcher.TestConnectionAsync(new LlmProviderConfig("groq", "gsk-test", "qwen/qwen3.8-27b, missing-model, openai/gpt-oss-20b"), CancellationToken.None);
        Assert.IsTrue(partial.Succeeded);
        StringAssert.Contains(partial.Message, "2/3 models ready");
        StringAssert.Contains(partial.Message, "missing-model");
    }
}

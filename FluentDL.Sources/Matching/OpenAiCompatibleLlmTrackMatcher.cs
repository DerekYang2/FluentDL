using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.Sources;
using FluentDL.Models;

namespace FluentDL.Services.Matching;

/// <summary>
/// Two-stage failure-only fallback track matcher using user-configured OpenAI-compatible chat completions endpoint(s)
/// (Groq, Gemini OpenAI compat, OpenRouter, xAI, OpenAI, Ollama, LM Studio, etc.).
/// Supports an optional backup provider that automatically takes over when the primary provider hits rate limits,
/// auth/model errors, server failures, or timeouts, plus adaptive header-driven rate-limit pacing.
/// </summary>
internal sealed class OpenAiCompatibleLlmTrackMatcher : ILlmTrackMatcher, IDisposable
{
    public const string HttpClientName = "LlmTrackMatcher";

    private const int MaxProposedQueries = 3;
    private const int CandidatesPerQuery = 8;
    private const int MaxTotalCandidates = 16;
    private const int MaxConcurrentRequests = 2;
    private const int MaxRateLimitRetries = 2;
    private const int LowTokenRemainingThreshold = 1500;
    private static readonly TimeSpan PerRequestTimeout = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan ModelsRequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConfigFailureBackoff = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxThrottleWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MaxRetryAfterDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DailyQuotaThreshold = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DailyQuotaCooldown = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions PromptJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private const string QuerySystemPrompt =
        """
        You help match a music track on a streaming catalog when exact ISRC and direct text search failed.
        Given the source track metadata, propose up to 3 short plain-text catalog search queries likely to find the exact same studio recording on the target service.
        Rules:
        - Use plain words only. Never use search operators like artist:"", track:"", album:"", or quotes.
        - Consider native-script, Traditional/Simplified Chinese, and romanized artist or title names (for example Zhou Shen <-> 周深, Della <-> 丁噹, 孫楠 <-> 孙楠, Eason Chan <-> 陳奕迅/陈奕迅, Korean or Japanese native titles).
        - Consider stripping soundtrack/drama/movie subtitles, remaster/edition tags, or secondary featured artists.
        - Keep queries concise (typically artist + title, or native title alone when the artist script differs).
        Respond with valid JSON only: {"queries": ["query 1", "query 2"]}
        """;

    private const string SelectionSystemPrompt =
        """
        You verify whether any real streamable track candidate from a music catalog is the exact same underlying recording as the source track.
        Rules:
        - Accept a candidate ONLY when you are highly confident it is the same artist(s) and same studio recording (cross-script, Traditional/Simplified Chinese, or stage-name artist equivalents such as Zhou Shen = 周深 and 孫楠 = 孙楠, stripped soundtrack subtitles, and regional or re-released masters of the same song are allowed).
        - Reject covers, tributes, karaoke, backing tracks, mashups, medleys, dance practice videos, reactions, tutorials, non-music videos, piano/lofi/8-bit/music-box/orgel arrangements, or different artists.
        - Reject live, concert, tour, remix, acoustic, instrumental, sped-up, or slowed versions unless the source track itself is that version.
        - On YouTube or label/curator channels, if a video title is formatted as "Artist - Track", verify that the artist before the dash actually matches the source track's artist.
        - When multiple valid studio candidates match, prefer the release on the source track's album; otherwise prefer an official studio album or single (with a real album name) over a compilation, greatest hits, Various Artists release, fan lyric upload, or empty-album video upload, and match explicit_lyrics when possible.
        - If none of the candidates is a high-confidence match, return selected_id as null.
        - selected_id MUST be an exact id string from the provided candidates array, or null.
        Respond with valid JSON only: {"selected_id": "<exact id or null>", "confidence": "high|medium|low", "reason": "<short reason>"}
        """;

    private sealed record ResolvedProvider(
        string Role,
        Uri EndpointUri,
        string Model,
        string ApiKey,
        string Fingerprint,
        string EndpointAuthFingerprint);

    private readonly ILocalSettingsService settings;
    private readonly IHttpClientFactory? httpClientFactory;
    private readonly HttpClient? injectedHttpClient;
    private readonly TimeProvider timeProvider;
    private readonly Action<string>? diagnosticWarning;
    private readonly SemaphoreSlim requestGate = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private readonly ConcurrentDictionary<string, DateTimeOffset> configFailureUntil = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> endpointCooldownUntil = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> modelsWithoutTemperature = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> modelsWithoutReasoningEffort = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> reportedWarningKeys = new(StringComparer.Ordinal);

    public OpenAiCompatibleLlmTrackMatcher(ILocalSettingsService settings, IHttpClientFactory httpClientFactory)
        : this(settings, httpClientFactory, injectedHttpClient: null, timeProvider: null, diagnosticWarning: null)
    {
    }

    internal OpenAiCompatibleLlmTrackMatcher(
        ILocalSettingsService settings,
        IHttpClientFactory? httpClientFactory = null,
        HttpClient? injectedHttpClient = null,
        TimeProvider? timeProvider = null,
        Action<string>? diagnosticWarning = null)
    {
        this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
        this.httpClientFactory = httpClientFactory;
        this.injectedHttpClient = injectedHttpClient;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.diagnosticWarning = diagnosticWarning;
    }

    public async Task<bool> IsEnabledAsync()
    {
        var config = await ReadSettingsAsync();
        return config.Enabled && ResolveActiveProviders(config).Count > 0;
    }

    public async Task<SongSearchObject?> MatchAsync(
        SongSearchObject sourceSong,
        string targetSourceId,
        string targetDisplayName,
        Func<string, int, CancellationToken, Task<IReadOnlyList<SongSearchObject>>> searchCandidatesAsync,
        Func<string, CancellationToken, Task<SongSearchObject?>> hydrateTrackAsync,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        // Require a title so ISRC-only seeds without track metadata never ask the LLM to guess a track.
        if (sourceSong is null || sourceSong is AlbumSearchObject || string.IsNullOrWhiteSpace(sourceSong.Title))
            return null;

        var config = await ReadSettingsAsync();
        if (!config.Enabled)
            return null;

        var providers = ResolveActiveProviders(config);
        if (providers.Count == 0)
            return null;

        // Stage 1: Ask an active provider for alternate plain-text search queries.
        var queryUserPayload = JsonSerializer.Serialize(new
        {
            target_service = targetDisplayName,
            source_track = BuildTrackPayload(sourceSong),
        }, PromptJsonOptions);

        var queryContent = await SendChatCompletionWithFailoverAsync(
            providers,
            QuerySystemPrompt,
            queryUserPayload,
            token);
        if (string.IsNullOrWhiteSpace(queryContent))
            return null;

        var queries = LlmMatchGuardrails.ParseQueries(queryContent, MaxProposedQueries);
        if (queries.Count == 0)
            return null;

        // Execute catalog searches through the source's own streamable candidate fetcher.
        var candidates = new List<SongSearchObject>(MaxTotalCandidates);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var query in queries)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<SongSearchObject> page;
            try
            {
                page = await searchCandidatesAsync(query, CandidatesPerQuery, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "LLM fallback search query failed on {Provider}", targetDisplayName);
                continue;
            }

            // Sources such as Spotify/YouTube return early without throwing on cancellation.
            token.ThrowIfCancellationRequested();

            foreach (var candidate in page)
            {
                if (string.IsNullOrWhiteSpace(candidate.Id) || !seenIds.Add(candidate.Id))
                    continue;

                if (!LlmMatchGuardrails.IsAcceptableCandidate(sourceSong, candidate, out _))
                    continue;

                candidates.Add(candidate);
                if (candidates.Count >= MaxTotalCandidates)
                    break;
            }

            if (candidates.Count >= MaxTotalCandidates)
                break;
        }

        token.ThrowIfCancellationRequested();
        if (candidates.Count == 0)
            return null;

        // Stage 2: Ask an active provider to pick the exact studio recording among surviving streamable candidates.
        var selectionUserPayload = JsonSerializer.Serialize(new
        {
            target_service = targetDisplayName,
            source_track = BuildTrackPayload(sourceSong),
            candidates = candidates.Select(BuildCandidatePayload).ToArray(),
        }, PromptJsonOptions);

        var selectionContent = await SendChatCompletionWithFailoverAsync(
            providers,
            SelectionSystemPrompt,
            selectionUserPayload,
            token);
        if (string.IsNullOrWhiteSpace(selectionContent))
            return null;

        var selection = LlmMatchGuardrails.ParseSelection(selectionContent);
        if (selection is null
            || string.IsNullOrWhiteSpace(selection.SelectedId)
            || !string.Equals(selection.Confidence, "high", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var chosenPreview = candidates.FirstOrDefault(c => string.Equals(c.Id, selection.SelectedId, StringComparison.Ordinal));
        if (chosenPreview is null)
            return null;

        SongSearchObject? hydrated;
        try
        {
            hydrated = await hydrateTrackAsync(chosenPreview.Id, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "LLM fallback hydration failed on {Provider} for id {TrackId}", targetDisplayName, chosenPreview.Id);
            return null;
        }

        token.ThrowIfCancellationRequested();
        if (hydrated is null)
            return null;

        if (!LlmMatchGuardrails.IsAcceptableCandidate(sourceSong, hydrated, out var rejectionReason))
        {
            Serilog.Log.Debug("LLM fallback match rejected after hydration on {Provider}: {Reason}", targetDisplayName, rejectionReason);
            return null;
        }

        Serilog.Log.Debug("LLM fallback matched {SourceTitle} on {Provider} to track {TrackId}", sourceSong.Title, targetSourceId, hydrated.Id);
        return hydrated;
    }

    public async Task<LlmMatchTestResult> TestConnectionAsync(LlmProviderConfig config, CancellationToken token)
    {
        if (!LlmMatchGuardrails.TryNormalizeEndpoint(config.Endpoint, out var endpointUri, out var requiresApiKey, out var endpointError))
            return new LlmMatchTestResult(false, endpointError ?? "Invalid endpoint URL.");

        var models = LlmMatchGuardrails.ParseModelList(config.Model);
        if (models.Count == 0)
            return new LlmMatchTestResult(false, "At least one model name is required.");

        var apiKey = config.ApiKey?.Trim() ?? string.Empty;
        if (requiresApiKey && apiKey.Length == 0)
            return new LlmMatchTestResult(false, "API key is required for remote endpoints.");

        var authFingerprint = ComputeConfigFingerprint(endpointUri!, string.Empty, apiKey);
        configFailureUntil.TryRemove(authFingerprint, out _);

        if (models.Count == 1)
        {
            var singleModel = models[0];
            configFailureUntil.TryRemove(ComputeConfigFingerprint(endpointUri!, singleModel, apiKey), out _);
            endpointCooldownUntil.TryRemove(BuildModelKey(endpointUri!, singleModel), out _);

            try
            {
                var (ok, content, errorMessage, _) = await SendChatCompletionWithStatusAsync(
                    endpointUri!,
                    singleModel,
                    apiKey,
                    "Reply with valid JSON only: {\"ok\": true}",
                    "Ping",
                    failFastOnRateLimit: false,
                    token);

                if (!ok)
                    return new LlmMatchTestResult(false, LlmMatchGuardrails.ScrubSecret(errorMessage ?? "Connection failed.", apiKey));

                return string.IsNullOrWhiteSpace(content)
                    ? new LlmMatchTestResult(false, "Endpoint responded without message content.")
                    : new LlmMatchTestResult(true, $"Connected to {endpointUri!.Host} using model '{singleModel}'.");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new LlmMatchTestResult(false, "Connection test cancelled.");
            }
            catch (Exception ex)
            {
                return new LlmMatchTestResult(false, $"Connection failed: {LlmMatchGuardrails.ScrubSecret(ex.Message, apiKey)}");
            }
        }

        var passed = new List<string>(models.Count);
        var failed = new List<string>();
        foreach (var model in models)
        {
            token.ThrowIfCancellationRequested();
            configFailureUntil.TryRemove(ComputeConfigFingerprint(endpointUri!, model, apiKey), out _);
            endpointCooldownUntil.TryRemove(BuildModelKey(endpointUri!, model), out _);

            try
            {
                var (ok, content, errorMessage, statusCode) = await SendChatCompletionWithStatusAsync(
                    endpointUri!,
                    model,
                    apiKey,
                    "Reply with valid JSON only: {\"ok\": true}",
                    "Ping",
                    failFastOnRateLimit: false,
                    token);

                if (ok && !string.IsNullOrWhiteSpace(content))
                {
                    passed.Add(model);
                    continue;
                }

                var safeErr = LlmMatchGuardrails.ScrubSecret(errorMessage ?? "Connection failed.", apiKey);
                if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return new LlmMatchTestResult(false, safeErr);

                failed.Add($"{model} ({safeErr})");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new LlmMatchTestResult(false, "Connection test cancelled.");
            }
            catch (Exception ex)
            {
                return new LlmMatchTestResult(false, $"Connection failed: {LlmMatchGuardrails.ScrubSecret(ex.Message, apiKey)}");
            }
        }

        if (passed.Count == models.Count)
            return new LlmMatchTestResult(true, $"Connected to {endpointUri!.Host}: all {passed.Count} models ready ({string.Join(", ", passed)}).");

        if (passed.Count > 0)
            return new LlmMatchTestResult(true, $"Connected to {endpointUri!.Host}: {passed.Count}/{models.Count} models ready. Failed: {string.Join("; ", failed)}.");

        return new LlmMatchTestResult(false, $"All {models.Count} models failed on {endpointUri!.Host}: {string.Join("; ", failed)}.");
    }

    public async Task<LlmModelListResult> ListModelsAsync(LlmProviderConfig config, CancellationToken token)
    {
        if (!LlmMatchGuardrails.TryNormalizeModelsEndpoint(config.Endpoint, out var modelsUri, out var requiresApiKey, out var endpointError))
            return new LlmModelListResult(false, [], endpointError ?? "Invalid endpoint URL.");

        var apiKey = config.ApiKey?.Trim() ?? string.Empty;
        if (requiresApiKey && apiKey.Length == 0)
            return new LlmModelListResult(false, [], "API key is required for remote endpoints.");

        var client = injectedHttpClient ?? httpClientFactory?.CreateClient(HttpClientName)
            ?? throw new InvalidOperationException("No HttpClient is configured for LLM fallback matching.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(ModelsRequestTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Get, modelsUri);
        if (!string.IsNullOrEmpty(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            var body = await ReadBodyBoundedAsync(response.Content, maxBytes: 2 * 1024 * 1024, timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                var detail = TryExtractErrorMessage(body, apiKey);
                var msg = string.IsNullOrWhiteSpace(detail)
                    ? $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}"
                    : $"HTTP {(int)response.StatusCode}: {detail}";
                return new LlmModelListResult(false, [], msg);
            }

            var models = ExtractModelIds(body);
            if (models.Count == 0)
                return new LlmModelListResult(false, [], $"No active models returned by {modelsUri!.Host}.");

            return new LlmModelListResult(true, models, $"Loaded {models.Count} model{(models.Count == 1 ? "" : "s")} from {modelsUri!.Host}.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new LlmModelListResult(false, [], "Model lookup cancelled.");
        }
        catch (OperationCanceledException)
        {
            return new LlmModelListResult(false, [], "Model lookup timed out.");
        }
        catch (Exception ex)
        {
            return new LlmModelListResult(false, [], $"Could not fetch models: {LlmMatchGuardrails.ScrubSecret(ex.Message, apiKey)}");
        }
    }

    public async Task<LlmMatchSettings> ReadSettingsAsync()
    {
        var enabled = await settings.ReadSettingAsync<bool>(SettingKeys.LlmMatchEnabled);
        var endpoint = (await settings.ReadSettingAsync<string>(SettingKeys.LlmMatchEndpoint))?.Trim() ?? string.Empty;
        var apiKey = (await settings.ReadSettingAsync<string>(SettingKeys.LlmMatchApiKey))?.Trim() ?? string.Empty;
        var model = (await settings.ReadSettingAsync<string>(SettingKeys.LlmMatchModel))?.Trim() ?? string.Empty;

        var fbEndpoint = (await settings.ReadSettingAsync<string>(SettingKeys.LlmMatchFallbackEndpoint))?.Trim() ?? string.Empty;
        var fbApiKey = (await settings.ReadSettingAsync<string>(SettingKeys.LlmMatchFallbackApiKey))?.Trim() ?? string.Empty;
        var fbModel = (await settings.ReadSettingAsync<string>(SettingKeys.LlmMatchFallbackModel))?.Trim() ?? string.Empty;
        var fallback = fbEndpoint.Length > 0 || fbApiKey.Length > 0 || fbModel.Length > 0
            ? new LlmProviderConfig(fbEndpoint, fbApiKey, fbModel)
            : null;

        return new LlmMatchSettings(enabled, endpoint, apiKey, model, fallback);
    }

    private static List<ResolvedProvider> ResolveActiveProviders(LlmMatchSettings config)
    {
        var list = new List<ResolvedProvider>(4);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AppendResolvedModels("primary", config.Primary, list, seen);
        if (config.Fallback is not null)
            AppendResolvedModels("backup", config.Fallback, list, seen);
        return list;
    }

    private static void AppendResolvedModels(
        string role,
        LlmProviderConfig provider,
        List<ResolvedProvider> target,
        HashSet<string> seenFingerprints)
    {
        var models = LlmMatchGuardrails.ParseModelList(provider.Model);
        if (models.Count == 0)
            return;

        if (!LlmMatchGuardrails.TryNormalizeEndpoint(provider.Endpoint, out var endpointUri, out var requiresApiKey, out _))
            return;

        var apiKey = provider.ApiKey?.Trim() ?? string.Empty;
        if (requiresApiKey && apiKey.Length == 0)
            return;

        var endpointAuthFingerprint = ComputeConfigFingerprint(endpointUri!, string.Empty, apiKey);
        foreach (var model in models)
        {
            var fingerprint = ComputeConfigFingerprint(endpointUri!, model, apiKey);
            if (seenFingerprints.Add(fingerprint))
                target.Add(new ResolvedProvider(role, endpointUri!, model, apiKey, fingerprint, endpointAuthFingerprint));
        }
    }

    private bool IsConfigBackedOff(string fingerprint)
    {
        if (!configFailureUntil.TryGetValue(fingerprint, out var until))
            return false;

        if (timeProvider.GetUtcNow() < until)
            return true;

        configFailureUntil.TryRemove(new KeyValuePair<string, DateTimeOffset>(fingerprint, until));
        return false;
    }

    private static string BuildModelKey(Uri endpointUri, string model) =>
        $"{endpointUri.AbsoluteUri}\n{model}";

    private bool IsEndpointCoolingDown(string modelKey)
    {
        if (!endpointCooldownUntil.TryGetValue(modelKey, out var until))
            return false;

        if (timeProvider.GetUtcNow() < until)
            return true;

        endpointCooldownUntil.TryRemove(new KeyValuePair<string, DateTimeOffset>(modelKey, until));
        return false;
    }

    private async Task<string?> SendChatCompletionWithFailoverAsync(
        IReadOnlyList<ResolvedProvider> providers,
        string systemPrompt,
        string userPrompt,
        CancellationToken token)
    {
        await requestGate.WaitAsync(token);
        try
        {
            // Order providers that are not currently backed off or cooling down first, so a rate-limited primary
            // seamlessly spills over to an idle backup model or provider in priority order.
            var ordered = providers
                .Where(p => !IsConfigBackedOff(p.Fingerprint) && !IsConfigBackedOff(p.EndpointAuthFingerprint))
                .OrderBy(p => IsEndpointCoolingDown(BuildModelKey(p.EndpointUri, p.Model)) ? 1 : 0)
                .ToList();

            if (ordered.Count == 0)
                return null;

            for (var i = 0; i < ordered.Count; i++)
            {
                var provider = ordered[i];
                if (IsConfigBackedOff(provider.Fingerprint) || IsConfigBackedOff(provider.EndpointAuthFingerprint))
                    continue;

                var hasNextFallback = i + 1 < ordered.Count;

                var (ok, content, errorMessage, statusCode) = await TrySingleProviderAsync(
                    provider,
                    systemPrompt,
                    userPrompt,
                    failFastOnRateLimit: hasNextFallback,
                    token);

                if (ok && !string.IsNullOrWhiteSpace(content))
                    return content;

                if (hasNextFallback)
                {
                    Serilog.Log.Debug("LLM fallback {Role} provider ({Host}) unavailable; failing over to {NextRole} provider ({NextHost})",
                        provider.Role, provider.EndpointUri.Host, ordered[i + 1].Role, ordered[i + 1].EndpointUri.Host);
                }
            }

            return null;
        }
        finally
        {
            requestGate.Release();
        }
    }

    private async Task<(bool Ok, string? Content, string? ErrorMessage, HttpStatusCode? StatusCode)> TrySingleProviderAsync(
        ResolvedProvider provider,
        string systemPrompt,
        string userPrompt,
        bool failFastOnRateLimit,
        CancellationToken token)
    {
        try
        {
            var (ok, content, errorMessage, statusCode) = await SendChatCompletionWithStatusAsync(
                provider.EndpointUri,
                provider.Model,
                provider.ApiKey,
                systemPrompt,
                userPrompt,
                failFastOnRateLimit,
                token);

            if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                // Auth failures (401/403) affect every model sharing this endpoint+key; 404 affects only this model.
                var backoffKey = statusCode == HttpStatusCode.NotFound ? provider.Fingerprint : provider.EndpointAuthFingerprint;
                configFailureUntil[backoffKey] = timeProvider.GetUtcNow() + ConfigFailureBackoff;
                var safeError = LlmMatchGuardrails.ScrubSecret(errorMessage, provider.ApiKey);
                var hint = statusCode == HttpStatusCode.NotFound
                    ? " Run 'fluentdl-cli config models' or click Fetch models in Settings to check available model IDs."
                    : string.Empty;
                var warning = $"LLM fallback {provider.Role} provider error on {provider.EndpointUri.Host} ({(int)statusCode}): {safeError}{hint}";
                Serilog.Log.Warning("{Warning}", warning);
                EmitWarningOnce($"cfg:{backoffKey}:{(int)statusCode}", warning);
                return (false, null, safeError, statusCode);
            }

            if (!ok)
            {
                var safeError = LlmMatchGuardrails.ScrubSecret(errorMessage, provider.ApiKey);
                if (statusCode == HttpStatusCode.TooManyRequests)
                {
                    var warning = $"LLM fallback {provider.Role} provider rate-limited on {provider.EndpointUri.Host}: {safeError}";
                    Serilog.Log.Warning("{Warning}", warning);
                    EmitWarningOnce($"rl:{provider.EndpointUri.Host}:{provider.Role}", warning);
                }
                else
                {
                    var codeLabel = statusCode.HasValue ? $" ({(int)statusCode.Value})" : string.Empty;
                    var warning = $"LLM fallback {provider.Role} provider error on {provider.EndpointUri.Host}{codeLabel}: {safeError}";
                    Serilog.Log.Debug("LLM fallback {Role} request to {Host} did not succeed: {Error}", provider.Role, provider.EndpointUri.Host, safeError);
                    EmitWarningOnce($"err:{provider.Fingerprint}:{codeLabel}", warning);
                }
                return (false, null, safeError, statusCode);
            }

            return (true, content, null, statusCode);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            var safeMsg = LlmMatchGuardrails.ScrubSecret(ex.Message, provider.ApiKey);
            if (failFastOnRateLimit)
            {
                // When another provider is available for failover, back off an unreachable host (for example a stopped
                // local Ollama server) across all of its models so subsequent tracks spill over immediately.
                configFailureUntil[provider.EndpointAuthFingerprint] = timeProvider.GetUtcNow() + ConfigFailureBackoff;
                EmitWarningOnce($"net:{provider.EndpointAuthFingerprint}", $"LLM fallback {provider.Role} provider unreachable on {provider.EndpointUri.Host}: {safeMsg}");
            }
            Serilog.Log.Debug("LLM fallback {Role} request to {Host} failed (HttpRequestException): {Message}",
                provider.Role, provider.EndpointUri.Host, safeMsg);
            return (false, null, safeMsg, null);
        }
        catch (Exception ex)
        {
            var safeMsg = LlmMatchGuardrails.ScrubSecret(ex.Message, provider.ApiKey);
            Serilog.Log.Debug("LLM fallback {Role} request to {Host} failed ({ErrorType}): {Message}",
                provider.Role, provider.EndpointUri.Host, ex.GetType().Name, safeMsg);
            return (false, null, safeMsg, null);
        }
    }

    private void EmitWarningOnce(string key, string message)
    {
        if (diagnosticWarning is null || !reportedWarningKeys.TryAdd(key, 0))
            return;

        try { diagnosticWarning(message); }
        catch { }
    }

    private async Task<(bool Ok, string? Content, string? ErrorMessage, HttpStatusCode? StatusCode)> SendChatCompletionWithStatusAsync(
        Uri endpointUri,
        string model,
        string apiKey,
        string systemPrompt,
        string userPrompt,
        bool failFastOnRateLimit,
        CancellationToken token)
    {
        var client = injectedHttpClient ?? httpClientFactory?.CreateClient(HttpClientName)
            ?? throw new InvalidOperationException("No HttpClient is configured for LLM fallback matching.");

        var modelKey = BuildModelKey(endpointUri, model);
        var includeTemperature = !modelsWithoutTemperature.ContainsKey(modelKey);
        var includeReasoningEffort = !modelsWithoutReasoningEffort.ContainsKey(modelKey);
        var retriedWithoutTemperature = false;
        var retriedWithoutReasoningEffort = false;
        var rateLimitRetries = 0;
        var transientRetries = 0;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            token.ThrowIfCancellationRequested();

            if (!await WaitForEndpointCooldownAsync(modelKey, failFastOnRateLimit, token))
                return (false, null, "Rate limit cooldown active.", HttpStatusCode.TooManyRequests);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(PerRequestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri);
            if (!string.IsNullOrEmpty(apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var payload = new Dictionary<string, object>(4, StringComparer.Ordinal)
            {
                ["model"] = model,
                ["messages"] = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt },
                },
            };
            if (includeTemperature)
                payload["temperature"] = 0;
            if (includeReasoningEffort)
                payload["reasoning_effort"] = "low";

            request.Content = new StringContent(JsonSerializer.Serialize(payload, PromptJsonOptions), Encoding.UTF8, "application/json");

            HttpStatusCode statusCode;
            string? reasonPhrase;
            TimeSpan? explicitRetryAfter;
            TimeSpan proactiveCooldown;
            string body;

            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                statusCode = response.StatusCode;
                reasonPhrase = response.ReasonPhrase;
                proactiveCooldown = ComputeProactiveRateLimitCooldown(response);
                explicitRetryAfter = statusCode == HttpStatusCode.TooManyRequests ? TryReadRateLimitDelay(response) : null;
                body = await ReadBodyBoundedAsync(response.Content, maxBytes: 256 * 1024, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return (false, null, "Request timed out.", null);
            }

            if (proactiveCooldown > TimeSpan.Zero)
                AdvanceEndpointCooldown(modelKey, proactiveCooldown);

            if (statusCode == HttpStatusCode.BadRequest && (includeReasoningEffort || includeTemperature))
            {
                var mentionsTemp = body.Contains("temperature", StringComparison.OrdinalIgnoreCase);
                var mentionsReasoning = body.Contains("reasoning", StringComparison.OrdinalIgnoreCase);
                if (includeTemperature && mentionsTemp && !mentionsReasoning)
                {
                    includeTemperature = false;
                    retriedWithoutTemperature = true;
                    continue;
                }
                if (includeReasoningEffort)
                {
                    includeReasoningEffort = false;
                    retriedWithoutReasoningEffort = true;
                    continue;
                }
                if (includeTemperature)
                {
                    includeTemperature = false;
                    retriedWithoutTemperature = true;
                    continue;
                }
            }

            if (statusCode == HttpStatusCode.TooManyRequests)
            {
                var delay = explicitRetryAfter ?? TimeSpan.FromSeconds(2 * (rateLimitRetries + 1));
                if (delay > DailyQuotaThreshold)
                {
                    AdvanceEndpointCooldown(modelKey, DailyQuotaCooldown);
                    var detail429 = TryExtractErrorMessage(body, apiKey);
                    var msg429 = string.IsNullOrWhiteSpace(detail429)
                        ? $"HTTP 429 Too Many Requests (retry after {(int)Math.Ceiling(delay.TotalSeconds)}s)"
                        : $"HTTP 429: {detail429}";
                    return (false, null, msg429, statusCode);
                }

                // When a backup provider is available, record the cooldown on this model and fail over immediately.
                if (failFastOnRateLimit)
                {
                    AdvanceEndpointCooldown(modelKey, delay <= MaxThrottleWait ? delay : MaxThrottleWait);
                    var fastDetail = TryExtractErrorMessage(body, apiKey);
                    var fastMsg = string.IsNullOrWhiteSpace(fastDetail)
                        ? $"HTTP 429 Too Many Requests (retry after {(int)Math.Ceiling(delay.TotalSeconds)}s)"
                        : $"HTTP 429: {fastDetail}";
                    return (false, null, fastMsg, statusCode);
                }

                if (delay <= MaxRetryAfterDelay && rateLimitRetries < MaxRateLimitRetries)
                {
                    rateLimitRetries++;
                    AdvanceEndpointCooldown(modelKey, delay);
                    await Task.Delay(delay, timeProvider, token);
                    continue;
                }

                AdvanceEndpointCooldown(modelKey, delay <= MaxThrottleWait ? delay : MaxThrottleWait);
                var limitDetail = TryExtractErrorMessage(body, apiKey);
                var limitMsg = string.IsNullOrWhiteSpace(limitDetail)
                    ? $"HTTP 429 Too Many Requests (retry after {(int)Math.Ceiling(delay.TotalSeconds)}s)"
                    : $"HTTP 429: {limitDetail}";
                return (false, null, limitMsg, statusCode);
            }

            if (statusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            {
                if (!failFastOnRateLimit && transientRetries < 1)
                {
                    transientRetries++;
                    await Task.Delay(TimeSpan.FromMilliseconds(1500), timeProvider, token);
                    continue;
                }
            }

            if ((int)statusCode is < 200 or >= 300)
            {
                var detail = TryExtractErrorMessage(body, apiKey);
                var msg = string.IsNullOrWhiteSpace(detail)
                    ? $"HTTP {(int)statusCode} {reasonPhrase}"
                    : $"HTTP {(int)statusCode}: {detail}";
                return (false, null, msg, statusCode);
            }

            if (retriedWithoutTemperature)
                modelsWithoutTemperature[modelKey] = 0;
            if (retriedWithoutReasoningEffort)
                modelsWithoutReasoningEffort[modelKey] = 0;

            var content = ExtractAssistantContent(body);
            return string.IsNullOrWhiteSpace(content)
                ? (false, null, "Empty completion content.", statusCode)
                : (true, content, null, statusCode);
        }

        return (false, null, "Exhausted LLM request retries.", null);
    }

    private async Task<bool> WaitForEndpointCooldownAsync(string endpointKey, bool failFastIfCooling, CancellationToken token)
    {
        if (!endpointCooldownUntil.TryGetValue(endpointKey, out var until))
            return true;

        var remaining = until - timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            endpointCooldownUntil.TryRemove(new KeyValuePair<string, DateTimeOffset>(endpointKey, until));
            return true;
        }

        if (failFastIfCooling || remaining > MaxThrottleWait)
            return false;

        await Task.Delay(remaining, timeProvider, token);
        return true;
    }

    private void AdvanceEndpointCooldown(string endpointKey, TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
            return;

        var target = timeProvider.GetUtcNow() + delay;
        endpointCooldownUntil.AddOrUpdate(
            endpointKey,
            target,
            (_, existing) => target > existing ? target : existing);
    }

    private TimeSpan? TryReadRateLimitDelay(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            return delta;

        if (response.Headers.RetryAfter?.Date is { } date)
        {
            var remaining = date - timeProvider.GetUtcNow();
            if (remaining > TimeSpan.Zero)
                return remaining;
        }

        var resetReq = TryGetHeaderDuration(response, "x-ratelimit-reset-requests");
        var resetTok = TryGetHeaderDuration(response, "x-ratelimit-reset-tokens");
        if (resetReq.HasValue && resetTok.HasValue)
            return resetReq.Value > resetTok.Value ? resetReq.Value : resetTok.Value;
        return resetReq ?? resetTok;
    }

    private static TimeSpan ComputeProactiveRateLimitCooldown(HttpResponseMessage response)
    {
        var cooldown = TimeSpan.Zero;

        if (TryGetHeaderInt(response, "x-ratelimit-remaining-requests", out var remReq)
            && remReq <= 0
            && TryGetHeaderDuration(response, "x-ratelimit-reset-requests") is { } reqReset
            && reqReset > cooldown
            && reqReset <= MaxThrottleWait)
        {
            cooldown = reqReset;
        }

        if (TryGetHeaderInt(response, "x-ratelimit-remaining-tokens", out var remTok)
            && remTok < LowTokenRemainingThreshold
            && TryGetHeaderDuration(response, "x-ratelimit-reset-tokens") is { } tokReset
            && tokReset > cooldown
            && tokReset <= MaxThrottleWait)
        {
            cooldown = tokReset;
        }

        return cooldown;
    }

    private static bool TryGetHeaderInt(HttpResponseMessage response, string headerName, out int value)
    {
        value = 0;
        if (!response.Headers.TryGetValues(headerName, out var values))
            return false;

        var raw = values.FirstOrDefault()?.Trim();
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static TimeSpan? TryGetHeaderDuration(HttpResponseMessage response, string headerName)
    {
        if (!response.Headers.TryGetValues(headerName, out var values))
            return null;

        var raw = values.FirstOrDefault();
        return LlmMatchGuardrails.TryParseRateLimitResetDuration(raw, out var parsed) ? parsed : null;
    }

    private static async Task<string> ReadBodyBoundedAsync(HttpContent content, int maxBytes, CancellationToken token)
    {
        await using var stream = await content.ReadAsStreamAsync(token);
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, token)) > 0)
        {
            var allowed = Math.Min(read, maxBytes - (int)ms.Length);
            if (allowed > 0)
                ms.Write(buffer, 0, allowed);
            if (ms.Length >= maxBytes)
                break;
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static IReadOnlyList<string> ExtractModelIds(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return [];

            JsonElement arrayEl;
            if (doc.RootElement.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
                arrayEl = dataEl;
            else if (doc.RootElement.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
                arrayEl = modelsEl;
            else
                return [];

            var active = new List<string>();
            foreach (var entry in arrayEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;

                if (entry.TryGetProperty("active", out var activeEl) && activeEl.ValueKind == JsonValueKind.False)
                    continue;

                string? id = null;
                if (entry.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    id = idEl.GetString()?.Trim();
                else if (entry.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                    id = nameEl.GetString()?.Trim();

                if (!string.IsNullOrWhiteSpace(id))
                    active.Add(id);
            }

            return LlmMatchGuardrails.FilterChatModels(active);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static string? ExtractAssistantContent(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                return null;
            }

            var first = choices[0];
            if (first.ValueKind != JsonValueKind.Object
                || !first.TryGetProperty("message", out var message)
                || message.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!message.TryGetProperty("content", out var contentEl))
                return null;

            if (contentEl.ValueKind == JsonValueKind.String)
                return contentEl.GetString();

            if (contentEl.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in contentEl.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object)
                        continue;

                    // Skip non-text reasoning/thinking content blocks if present.
                    if (part.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
                    {
                        var partType = typeEl.GetString();
                        if (!string.Equals(partType, "text", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(partType, "output_text", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }

                    if (part.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
                        sb.Append(textEl.GetString());
                }
                return sb.ToString();
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryExtractErrorMessage(string responseBody, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var errorEl))
            {
                if (errorEl.ValueKind == JsonValueKind.String)
                    return Truncate(LlmMatchGuardrails.ScrubSecret(errorEl.GetString(), apiKey), 180);

                if (errorEl.ValueKind == JsonValueKind.Object
                    && errorEl.TryGetProperty("message", out var msgEl)
                    && msgEl.ValueKind == JsonValueKind.String)
                {
                    return Truncate(LlmMatchGuardrails.ScrubSecret(msgEl.GetString(), apiKey), 180);
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "...";
    }

    private static object BuildTrackPayload(SongSearchObject song)
    {
        var durationSeconds = LlmMatchGuardrails.TryParseDurationSeconds(song.Duration, out var sec)
            ? (int?)Math.Round(sec)
            : null;
        return new
        {
            title = song.Title ?? string.Empty,
            artists = song.Artists ?? string.Empty,
            album = song.AlbumName ?? string.Empty,
            duration_seconds = durationSeconds,
            explicit_lyrics = song.Explicit,
            release_date = string.IsNullOrWhiteSpace(song.ReleaseDate) ? null : song.ReleaseDate,
            isrc = string.IsNullOrWhiteSpace(song.Isrc) ? null : song.Isrc,
            source = song.Source ?? string.Empty,
        };
    }

    private static object BuildCandidatePayload(SongSearchObject candidate)
    {
        var durationSeconds = LlmMatchGuardrails.TryParseDurationSeconds(candidate.Duration, out var sec)
            ? (int?)Math.Round(sec)
            : null;
        return new
        {
            id = candidate.Id,
            title = candidate.Title ?? string.Empty,
            artists = candidate.Artists ?? string.Empty,
            album = candidate.AlbumName ?? string.Empty,
            duration_seconds = durationSeconds,
            explicit_lyrics = candidate.Explicit,
            release_date = string.IsNullOrWhiteSpace(candidate.ReleaseDate) ? null : candidate.ReleaseDate,
            isrc = string.IsNullOrWhiteSpace(candidate.Isrc) ? null : candidate.Isrc,
        };
    }

    private static string ComputeConfigFingerprint(Uri endpointUri, string model, string apiKey)
    {
        var material = $"{endpointUri.AbsoluteUri}\n{model}\n{apiKey}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(hash);
    }

    public void Dispose()
    {
        requestGate.Dispose();
    }
}

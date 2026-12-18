using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentDL.Core.Helpers;
using FluentDL.Core.Matching;
using FluentDL.Models;

namespace FluentDL.Services.Matching;

internal sealed record LlmSelectionResult(
    string? SelectedId,
    string Confidence,
    string? Reason);

/// <summary>
/// Deterministic validation and guardrails around LLM-assisted fallback track matching:
/// provider presets, endpoint safety, strict JSON extraction, cover/live/version rejection,
/// rate-limit header parsing, and duration bounds.
/// </summary>
internal static class LlmMatchGuardrails
{
    private const int MaxQueryLength = 140;

    public const string CustomPresetId = "custom";

    public static readonly IReadOnlyList<LlmProviderPreset> ProviderPresets =
    [
        new("groq", "Groq", "https://api.groq.com/openai/v1", RequiresApiKey: true),
        new("gemini", "Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", RequiresApiKey: true),
        new("openrouter", "OpenRouter", "https://openrouter.ai/api/v1", RequiresApiKey: true),
        new("xai", "xAI (Grok)", "https://api.x.ai/v1", RequiresApiKey: true),
        new("openai", "OpenAI", "https://api.openai.com/v1", RequiresApiKey: true),
        new("ollama", "Ollama (Local)", "http://localhost:11434/v1", RequiresApiKey: false),
        new(CustomPresetId, "Custom", "", RequiresApiKey: true),
    ];

    private static readonly Regex ThinkBlockRegex = new(
        @"<think>[\s\S]*?</think>",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static readonly Regex MarkdownFenceRegex = new(
        @"^```(?:json)?\s*|\s*```$",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static readonly Regex SearchFieldOperatorRegex = new(
        @"\b(?:artist|track|album|title):\s*(?:""([^""]+)""|(\S+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private static readonly Regex NonChatModelRegex = new(
        @"whisper|orpheus|\btts\b|text-to-speech|embed(?:ding)?|moderation|prompt-guard|safeguard|dall-e|imagen|rerank|\bocr\b|transcrib|speech|\blyria\b|\bgenie\b|nano-banana|\baqa\b|computer-use|robotics|deep-research|antigravity|decision|\blive\b|\bimage\b|native-audio",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly (string Name, Regex Pattern)[] AlwaysDisqualifyingCategories =
    [
        ("karaoke", new Regex(@"\bkaraoke\b|卡拉\s*ok", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("tribute", new Regex(@"\btribute\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("backing", new Regex(@"\bbacking\s+(?:track|version|vocals?)\b|伴奏", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("originally performed by", new Regex(@"\b(?:originally\s+performed\s+by|made\s+popular\s+by)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("piano arrangement", new Regex(@"\bpiano\s+(?:cover|arrangement|rendition|version)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("8-bit", new Regex(@"\b8-?bit\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("music box/orgel", new Regex(@"\b(?:music\s+box|orgel)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("lullaby", new Regex(@"\blullaby\b|\blullabies\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("ringtone", new Regex(@"\bringtone\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("cover version", new Regex(@"\bcover\s+(?:version|by)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("lofi", new Regex(@"\blo-?fi\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("pure instrumental", new Regex(@"纯音乐|純音樂", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("dance practice", new Regex(@"\bdance\s+practice\b|\bchoreography\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("reaction/tutorial", new Regex(@"\breaction\b|\btutorial\b|\bhow\s+to\s+play\b|\b(?:guitar|piano|drum|bass)\s+lesson\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("chipmunk/pitched", new Regex(@"\bchipm?unks?\b|\bchimpm?unks?\b|\bpitch(?:ed)?\s+(?:up|down)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("behind the scenes", new Regex(@"\bbehind\s+the\s+scenes?\b|\bmaking\s+(?:of|film)\b|\binterview\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("mashup/medley", new Regex(@"\bmash[\s-]?up\b|\bmedley\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
    ];

    // Match explicit live-recording qualifiers without falsely matching studio titles like "Live Forever" or "Live Through This".
    private static readonly Regex LiveRecordingMarkerRegex = new(
        @"[\(\[]\s*live(?:\s+[^)\]]*)?\s*[\)\]]|\s[-–—]\s*live(?:\b|$)|\blive\s+(?:version|ver\.?|at|in|from|on|album|edition|recording|session|sessions|concert|tour|performance|unplugged|mtv)\b|\b(?:concert|unplugged|world\s+tour|japan\s+tour|dome\s+tour|tour\s+(?:19|20)\d\d)\b|现场|現場|演唱会|演唱會",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly (string Name, Regex Pattern, bool CheckAlbum)[] AlternateVersionMarkers =
    [
        ("remix", new Regex(@"\bremix(?:es)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), true),
        ("instrumental", new Regex(@"\binstrumental\b|\boff[\s-]?vocal\b|(?:^|[\(\[\-\s])inst\.?(?=$|[\)\]\s])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), true),
        ("acoustic", new Regex(@"\bacoustic\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), true),
        ("sped up", new Regex(@"\bsped\s*up\b|\bnightcore\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), false),
        ("slowed", new Regex(@"\bslowed\b|\bchopped\b|\bscrewed\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), false),
        ("demo", new Regex(@"\bdemo\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), false),
        ("a cappella", new Regex(@"\ba\s*capp?ella\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), false),
        ("8d", new Regex(@"\b8d\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), false),
        ("cover", new Regex(@"\bcover\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), false),
    ];

    /// <summary>
    /// Resolves a preset ID (such as "groq", "gemini", "ollama") to its canonical base URL, or returns the trimmed input unchanged.
    /// </summary>
    public static string ResolvePresetOrEndpoint(string? raw)
    {
        var trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return string.Empty;

        var preset = ProviderPresets.FirstOrDefault(p =>
            p.Endpoint.Length > 0 && string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));
        return preset?.Endpoint ?? trimmed;
    }

    public static LlmProviderPreset MatchPresetForEndpoint(string? rawEndpoint)
    {
        var trimmed = rawEndpoint?.Trim().TrimEnd('/') ?? string.Empty;
        if (trimmed.Length > 0)
        {
            foreach (var preset in ProviderPresets)
            {
                if (preset.Endpoint.Length == 0)
                    continue;
                if (string.Equals(preset.Endpoint.TrimEnd('/'), trimmed, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(preset.Endpoint.TrimEnd('/') + "/chat/completions", trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return preset;
                }
            }
        }

        return ProviderPresets[^1]; // Custom
    }

    private static readonly char[] ModelListSeparators = [',', ';', '\r', '\n'];

    public static IReadOnlyList<string> ParseModelList(string? rawModels)
    {
        if (string.IsNullOrWhiteSpace(rawModels))
            return [];

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in rawModels.Split(ModelListSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
                list.Add(trimmed);
        }

        return list;
    }

    public static string FormatModelList(IEnumerable<string> models) =>
        string.Join(", ", ParseModelList(string.Join(",", models)));

    public static bool IsProviderConfigured(LlmProviderConfig? provider)
    {
        if (provider is null || ParseModelList(provider.Model).Count == 0)
            return false;

        if (!TryNormalizeEndpoint(provider.Endpoint, out _, out var requiresApiKey, out _))
            return false;

        return !requiresApiKey || !string.IsNullOrWhiteSpace(provider.ApiKey);
    }

    public static string? GetProviderConfigGap(LlmProviderConfig provider)
    {
        var endpoint = provider.Endpoint?.Trim() ?? string.Empty;
        if (endpoint.Length == 0)
            return "Endpoint URL is empty.";

        if (!TryNormalizeEndpoint(endpoint, out _, out var requiresApiKey, out var endpointError))
            return endpointError ?? "Invalid endpoint URL.";

        if (ParseModelList(provider.Model).Count == 0)
            return "At least one model is required.";

        if (requiresApiKey && string.IsNullOrWhiteSpace(provider.ApiKey))
            return "API key is required for remote HTTPS endpoints.";

        return null;
    }

    public static bool IsConfigured(LlmMatchSettings settings) =>
        settings.Enabled && (IsProviderConfigured(settings.Primary) || IsProviderConfigured(settings.Fallback));

    public static bool TryNormalizeEndpoint(
        string? rawEndpoint,
        out Uri? chatCompletionsUri,
        out bool requiresApiKey,
        out string? error)
    {
        chatCompletionsUri = null;
        requiresApiKey = true;
        error = null;

        var trimmed = ResolvePresetOrEndpoint(rawEndpoint);
        if (trimmed.Length == 0)
        {
            error = "Endpoint URL is required.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            error = "Endpoint URL must be a valid absolute URL (or preset: groq, gemini, openrouter, xai, openai, ollama).";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            error = "Endpoint URL must use https:// (or http:// for localhost).";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "Endpoint URL must not contain embedded credentials.";
            return false;
        }

        var isLoopback = uri.IsLoopback;
        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && !isLoopback)
        {
            error = "Plain HTTP is only allowed for localhost endpoints. Use HTTPS for remote endpoints.";
            return false;
        }

        var builder = new UriBuilder(uri)
        {
            Fragment = string.Empty,
        };

        var normalizedPath = builder.Path.TrimEnd('/');
        if (!normalizedPath.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            builder.Path = normalizedPath + "/chat/completions";
        }
        else
        {
            builder.Path = normalizedPath;
        }

        chatCompletionsUri = builder.Uri;
        requiresApiKey = !isLoopback;
        return true;
    }

    public static bool TryNormalizeModelsEndpoint(
        string? rawEndpoint,
        out Uri? modelsUri,
        out bool requiresApiKey,
        out string? error)
    {
        modelsUri = null;
        if (!TryNormalizeEndpoint(rawEndpoint, out var chatUri, out requiresApiKey, out error))
            return false;

        var builder = new UriBuilder(chatUri!)
        {
            Fragment = string.Empty,
        };
        var path = builder.Path.TrimEnd('/');
        const string suffix = "/chat/completions";
        if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            path = path[..^suffix.Length];
        if (!path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            path += "/models";

        builder.Path = path;
        modelsUri = builder.Uri;
        return true;
    }

    public static IReadOnlyList<string> FilterChatModels(IEnumerable<string> activeModels)
    {
        var all = activeModels
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (all.Count == 0)
            return [];

        var chatOnly = all.Where(m => !NonChatModelRegex.IsMatch(m)).ToList();
        return chatOnly.Count > 0 ? chatOnly : all;
    }

    /// <summary>
    /// Parses numeric seconds ("12", "1.5") or Go-style reset durations ("500ms", "2s", "1m12.3s", "1h2m3s")
    /// emitted by OpenAI-compatible rate-limit headers such as x-ratelimit-reset-requests.
    /// </summary>
    public static bool TryParseRateLimitResetDuration(string? raw, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var text = raw.Trim();
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var plainSeconds))
        {
            if (!double.IsFinite(plainSeconds) || plainSeconds <= 0 || plainSeconds > 86400)
                return false;
            duration = TimeSpan.FromSeconds(plainSeconds);
            return true;
        }

        double totalSeconds = 0;
        var i = 0;
        var matchedAny = false;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) break;

            var numStart = i;
            var hasDot = false;
            while (i < text.Length && (char.IsAsciiDigit(text[i]) || (!hasDot && text[i] == '.')))
            {
                if (text[i] == '.') hasDot = true;
                i++;
            }
            if (i == numStart) return false;

            if (!double.TryParse(text[numStart..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
                || !double.IsFinite(amount) || amount < 0)
            {
                return false;
            }

            var unitStart = i;
            while (i < text.Length && char.IsAsciiLetter(text[i])) i++;
            if (i == unitStart) return false;

            var unit = text[unitStart..i].ToLowerInvariant();
            double scale = unit switch
            {
                "ms" => 0.001,
                "s" => 1.0,
                "m" => 60.0,
                "h" => 3600.0,
                _ => -1.0,
            };
            if (scale < 0) return false;

            totalSeconds += amount * scale;
            matchedAny = true;
        }

        if (!matchedAny || !double.IsFinite(totalSeconds) || totalSeconds <= 0 || totalSeconds > 86400)
            return false;

        duration = TimeSpan.FromSeconds(totalSeconds);
        return true;
    }

    public static string? ExtractJsonObject(string? rawContent) =>
        EnumerateJsonObjects(rawContent).FirstOrDefault();

    internal static IEnumerable<string> EnumerateJsonObjects(string? rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
            yield break;

        var cleaned = ThinkBlockRegex.Replace(rawContent, string.Empty);
        // Handle chat templates that prefill <think> so the completion only emits a closing </think> tag.
        var orphanClose = cleaned.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (orphanClose >= 0)
            cleaned = cleaned[(orphanClose + "</think>".Length)..];

        // Drop truncated reasoning blocks whose opening <think> tag was never closed before output ended.
        var unclosedOpen = cleaned.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (unclosedOpen >= 0)
            cleaned = cleaned[..unclosedOpen];

        cleaned = MarkdownFenceRegex.Replace(cleaned.Trim(), string.Empty).Trim();

        const int maxStartAttempts = 64;
        const int maxScanSteps = 512_000;
        var startAttempts = 0;
        var scanSteps = 0;

        for (var start = 0; start < cleaned.Length && startAttempts < maxStartAttempts && scanSteps < maxScanSteps; start++)
        {
            if (cleaned[start] != '{')
                continue;

            startAttempts++;
            var depth = 0;
            var inString = false;
            var escaped = false;
            var matchedEnd = -1;

            for (var i = start; i < cleaned.Length && scanSteps < maxScanSteps; i++)
            {
                scanSteps++;
                var ch = cleaned[i];
                if (inString)
                {
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (ch == '\\')
                    {
                        escaped = true;
                    }
                    else if (ch == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (ch == '"')
                {
                    inString = true;
                    continue;
                }

                if (ch == '{')
                {
                    depth++;
                }
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        matchedEnd = i;
                        break;
                    }
                }
            }

            if (matchedEnd >= start)
            {
                var candidate = cleaned[start..(matchedEnd + 1)];
                if (IsValidJsonObject(candidate))
                {
                    yield return candidate;
                    start = matchedEnd;
                }
            }
        }
    }

    private static bool IsValidJsonObject(string candidate)
    {
        try
        {
            using var doc = JsonDocument.Parse(candidate);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static IReadOnlyList<string> ParseQueries(string? rawContent, int maxQueries = 3)
    {
        foreach (var json in EnumerateJsonObjects(rawContent))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object
                    || !doc.RootElement.TryGetProperty("queries", out var queriesEl)
                    || queriesEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var results = new List<string>(maxQueries);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var item in queriesEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        continue;

                    var q = item.GetString()?.Trim();
                    if (string.IsNullOrWhiteSpace(q))
                        continue;

                    // Strip field operators such as artist:"..." since catalogs like Deezer return nothing for them.
                    q = SearchFieldOperatorRegex.Replace(q, "$1$2");
                    q = q.Replace("\"", string.Empty).Trim();
                    q = WhitespaceRegex.Replace(q, " ");

                    if (q.Length == 0 || q.Length > MaxQueryLength)
                        continue;

                    if (seen.Add(q))
                    {
                        results.Add(q);
                        if (results.Count >= maxQueries)
                            break;
                    }
                }

                return results;
            }
            catch (JsonException)
            {
            }
        }

        return [];
    }

    public static LlmSelectionResult? ParseSelection(string? rawContent)
    {
        foreach (var json in EnumerateJsonObjects(rawContent))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object
                    || !doc.RootElement.TryGetProperty("selected_id", out var idEl))
                {
                    continue;
                }

                var selectedId = idEl.ValueKind switch
                {
                    JsonValueKind.String => idEl.GetString()?.Trim(),
                    JsonValueKind.Number => idEl.GetRawText().Trim(),
                    _ => null,
                };
                if (string.IsNullOrWhiteSpace(selectedId)
                    || string.Equals(selectedId, "null", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(selectedId, "none", StringComparison.OrdinalIgnoreCase))
                {
                    selectedId = null;
                }

                var confidence = doc.RootElement.TryGetProperty("confidence", out var confEl) && confEl.ValueKind == JsonValueKind.String
                    ? confEl.GetString()?.Trim().ToLowerInvariant() ?? string.Empty
                    : string.Empty;

                var reason = doc.RootElement.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String
                    ? reasonEl.GetString()?.Trim()
                    : null;

                return new LlmSelectionResult(selectedId, confidence, reason);
            }
            catch (JsonException)
            {
            }
        }

        return null;
    }

    public static bool IsAcceptableCandidate(SongSearchObject source, SongSearchObject candidate, out string? rejectionReason)
    {
        rejectionReason = null;

        var sourceTitle = source.Title ?? string.Empty;
        var sourceAlbum = source.AlbumName ?? string.Empty;
        var sourceArtists = source.Artists ?? string.Empty;

        var candidateTitle = candidate.Title ?? string.Empty;
        var candidateAlbum = candidate.AlbumName ?? string.Empty;
        var candidateArtists = candidate.Artists ?? string.Empty;

        // Check each disqualifying cover/karaoke/tribute/arrangement category independently per field so multi-word
        // patterns never match across adjacent Title/Album/Artists boundaries.
        foreach (var (name, pattern) in AlwaysDisqualifyingCategories)
        {
            var sourceHas = pattern.IsMatch(sourceTitle) || pattern.IsMatch(sourceAlbum) || pattern.IsMatch(sourceArtists);
            var candidateHas = pattern.IsMatch(candidateTitle) || pattern.IsMatch(candidateAlbum) || pattern.IsMatch(candidateArtists);
            if (candidateHas && !sourceHas)
            {
                rejectionReason = $"disqualifying marker ({name})";
                return false;
            }
        }

        // Symmetric live-recording check: studio tracks reject live recordings, and live tracks reject studio recordings.
        var sourceHasLive = LiveRecordingMarkerRegex.IsMatch(sourceTitle) || LiveRecordingMarkerRegex.IsMatch(sourceAlbum);
        var candidateHasLive = LiveRecordingMarkerRegex.IsMatch(candidateTitle) || LiveRecordingMarkerRegex.IsMatch(candidateAlbum);
        if (candidateHasLive != sourceHasLive)
        {
            rejectionReason = "live/concert/tour version mismatch";
            return false;
        }

        // Symmetric alternate-version checks (remix, instrumental/inst/off-vocal, acoustic, sped up, slowed, demo, a cappella, 8d, cover).
        foreach (var (name, pattern, checkAlbum) in AlternateVersionMarkers)
        {
            var sourceHas = pattern.IsMatch(sourceTitle) || (checkAlbum && pattern.IsMatch(sourceAlbum));
            var candidateHas = pattern.IsMatch(candidateTitle) || (checkAlbum && pattern.IsMatch(candidateAlbum));
            if (candidateHas != sourceHas)
            {
                rejectionReason = $"alternate version marker ({name})";
                return false;
            }
        }

        if (TryParseDurationSeconds(source.Duration, out var expectedSec)
            && TryParseDurationSeconds(candidate.Duration, out var actualSec))
        {
            var maxDelta = Math.Clamp(expectedSec * 0.15, 10.0, 30.0);
            var delta = Math.Abs(expectedSec - actualSec);
            if (delta > maxDelta)
            {
                rejectionReason = string.Create(
                    CultureInfo.InvariantCulture,
                    $"duration mismatch ({delta:0.#}s > {maxDelta:0.#}s)");
                return false;
            }
        }

        if (!HasPlausibleSameScriptTitleOverlap(source, candidate, out rejectionReason))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Deterministic safety floor for weaker/smaller LLMs: when both source and candidate titles are
    /// pure Latin script (never blocking cross-script CJK/Hangul/Kana/Cyrillic translations), reject
    /// candidates whose title shares no plausible word overlap with the source track.
    /// </summary>
    internal static bool HasPlausibleSameScriptTitleOverlap(
        SongSearchObject source,
        SongSearchObject candidate,
        out string? rejectionReason)
    {
        rejectionReason = null;

        var sourceTitle = source.Title ?? string.Empty;
        var candidateTitle = candidate.Title ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sourceTitle) || string.IsNullOrWhiteSpace(candidateTitle))
            return true;

        // Only apply when BOTH titles are Latin-script so cross-script translations are never blocked.
        if (!IsLatinScriptText(sourceTitle) || !IsLatinScriptText(candidateTitle))
            return true;

        var srcTokens = TokenizeLatinTitle(TitleNormalizer.MainTitle(sourceTitle));
        if (srcTokens.Count == 0)
            return true;

        var hasArtistOverlap = HasAnyArtistTokenOverlap(source.Artists, candidate.Artists);
        var candMainTokens = TokenizeLatinTitle(TitleNormalizer.MainTitle(candidateTitle));
        if (candMainTokens.Count > 0 && TokensMeetTitleOverlap(srcTokens, candMainTokens, hasArtistOverlap))
            return true;

        // Handle YouTube "Artist - Title (Official Audio)" style video titles ONLY when the artist prefix
        // before the dash actually overlaps the requested artist(s), preventing curator channels like
        // Trap Nation from matching "FATE - GHOSTS" against "Ghost - Trap Nation".
        var dashSplit = TrySplitArtistDashTitle(candidateTitle);
        if (dashSplit is { } parts)
        {
            var leftMatchesSourceArtist = HasAnyArtistTokenOverlap(source.Artists, parts.Left);
            if (leftMatchesSourceArtist)
            {
                var rightTokens = TokenizeLatinTitle(TitleNormalizer.MainTitle(parts.Right));
                if (rightTokens.Count > 0 && TokensMeetTitleOverlap(srcTokens, rightTokens, hasArtistOverlap: true))
                    return true;
            }
        }

        rejectionReason = "unrelated Latin title";
        return false;
    }

    private static bool TokensMeetTitleOverlap(
        IReadOnlyList<string> srcTokens,
        IReadOnlyList<string> candTokens,
        bool hasArtistOverlap)
    {
        // Multiset 1-to-1 matching so repeated words ("Dollar for Dollar") do not double-count a single "Dollar".
        var used = new bool[candTokens.Count];
        var matched = 0;

        foreach (var s in srcTokens)
        {
            for (var j = 0; j < candTokens.Count; j++)
            {
                if (used[j]) continue;
                if (LatinTokensMatch(s, candTokens[j]))
                {
                    used[j] = true;
                    matched++;
                    break;
                }
            }
        }

        if (matched == 0)
            return false;

        var srcCoverage = (double)matched / srcTokens.Count;
        var candCoverage = (double)matched / candTokens.Count;

        if (srcCoverage >= 0.5 && candCoverage >= 0.4)
            return true;

        // When the artist also matches, allow one side to carry an extra subtitle ("Track: Extended Subtitle" vs "Track").
        if (hasArtistOverlap && Math.Max(srcCoverage, candCoverage) >= 0.5 && Math.Min(srcCoverage, candCoverage) >= 0.25)
            return true;

        return false;
    }

    private static bool LatinTokensMatch(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
            return true;

        // Allow minor spelling/plural variation ("ghost" <-> "ghosts", "color" <-> "colour") on words >= 4 chars.
        if (a.Length >= 4 && b.Length >= 4 && Math.Abs(a.Length - b.Length) <= 1)
            return FluentDL.Core.Matching.FuzzyMatch.LevenshteinDistance(a, b) <= 1;

        return false;
    }

    private static bool IsLatinScriptText(string text)
    {
        var sawLetter = false;
        foreach (var ch in text)
        {
            if (!char.IsLetter(ch))
                continue;

            sawLetter = true;
            // Basic Latin, Latin-1 Supplement, Latin Extended-A/B, Latin Extended Additional
            if (ch > '\u024F' && !(ch >= '\u1E00' && ch <= '\u1EFF'))
                return false;
        }

        return sawLetter;
    }

    private static List<string> TokenizeLatinTitle(string text)
    {
        var cleaned = FluentDL.Core.Matching.TextNormalization.RemoveAccentsAndSymbols(
            text.Replace("'", string.Empty, StringComparison.Ordinal)
                .Replace("\u2019", string.Empty, StringComparison.Ordinal)
                .ToLowerInvariant());

        var tokens = new List<string>();
        var start = -1;
        for (var i = 0; i <= cleaned.Length; i++)
        {
            var isAlnum = i < cleaned.Length && char.IsLetterOrDigit(cleaned[i]);
            if (isAlnum)
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                var token = cleaned[start..i];
                if (token.Length > 0)
                    tokens.Add(token);
                start = -1;
            }
        }

        return tokens;
    }

    private static (string Left, string Right)? TrySplitArtistDashTitle(string title)
    {
        foreach (var sep in new[] { " - ", " — ", " – " })
        {
            var idx = title.IndexOf(sep, StringComparison.Ordinal);
            if (idx > 0 && idx + sep.Length < title.Length)
                return (title[..idx].Trim(), title[(idx + sep.Length)..].Trim());
        }

        return null;
    }

    private static bool HasAnyArtistTokenOverlap(string? sourceArtists, string? candidateArtists)
    {
        if (string.IsNullOrWhiteSpace(sourceArtists) || string.IsNullOrWhiteSpace(candidateArtists))
            return false;

        var src = TokenizeLatinTitle(sourceArtists);
        var cand = TokenizeLatinTitle(candidateArtists);
        if (src.Count == 0 || cand.Count == 0)
            return false;

        foreach (var s in src)
        {
            if (s.Length < 2) continue;
            if (cand.Any(c => string.Equals(s, c, StringComparison.Ordinal)))
                return true;
        }

        return false;
    }

    public static string ScrubSecret(string? text, string? secret)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(secret))
            return text ?? string.Empty;

        var scrubbed = text.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        var escaped = Uri.EscapeDataString(secret);
        if (!string.Equals(escaped, secret, StringComparison.Ordinal))
            scrubbed = scrubbed.Replace(escaped, "[REDACTED]", StringComparison.Ordinal);
        return scrubbed;
    }

    public static bool TryParseDurationSeconds(string? raw, out double seconds)
    {
        if (DurationParser.TryParse(raw, out var duration) && duration > TimeSpan.Zero)
        {
            seconds = duration.TotalSeconds;
            return true;
        }

        seconds = 0;
        return false;
    }
}

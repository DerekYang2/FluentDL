using FluentDL.Models;

namespace FluentDL.Services.Matching;

internal sealed record LlmProviderPreset(
    string Id,
    string DisplayName,
    string Endpoint,
    bool RequiresApiKey);

internal sealed record LlmProviderConfig(
    string Endpoint,
    string ApiKey,
    string Model)
{
    public bool HasAnyField =>
        !string.IsNullOrWhiteSpace(Endpoint)
        || !string.IsNullOrWhiteSpace(ApiKey)
        || !string.IsNullOrWhiteSpace(Model);

    public override string ToString() =>
        $"LlmProviderConfig {{ Endpoint = {Endpoint}, Model = {Model}, ApiKey = {(string.IsNullOrWhiteSpace(ApiKey) ? "(empty)" : "(redacted)")} }}";
}

internal sealed record LlmMatchSettings(
    bool Enabled,
    string Endpoint,
    string ApiKey,
    string Model,
    LlmProviderConfig? Fallback = null)
{
    public LlmProviderConfig Primary => new(Endpoint, ApiKey, Model);

    public override string ToString() =>
        $"LlmMatchSettings {{ Enabled = {Enabled}, Primary = {Primary}, Fallback = {(Fallback is null ? "(none)" : Fallback.ToString())} }}";
}

internal sealed record LlmMatchTestResult(
    bool Succeeded,
    string Message);

internal sealed record LlmModelListResult(
    bool Succeeded,
    IReadOnlyList<string> Models,
    string Message);

/// <summary>
/// Optional failure-only fallback matcher backed by user-configured OpenAI-compatible model endpoint(s).
/// Used only after deterministic ISRC and metadata matching fail on a source.
/// </summary>
internal interface ILlmTrackMatcher
{
    Task<bool> IsEnabledAsync();

    Task<SongSearchObject?> MatchAsync(
        SongSearchObject sourceSong,
        string targetSourceId,
        string targetDisplayName,
        Func<string, int, CancellationToken, Task<IReadOnlyList<SongSearchObject>>> searchCandidatesAsync,
        Func<string, CancellationToken, Task<SongSearchObject?>> hydrateTrackAsync,
        CancellationToken token);

    Task<LlmMatchTestResult> TestConnectionAsync(LlmProviderConfig provider, CancellationToken token);

    Task<LlmModelListResult> ListModelsAsync(LlmProviderConfig provider, CancellationToken token);
}

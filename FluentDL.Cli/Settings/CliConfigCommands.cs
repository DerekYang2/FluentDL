using System.Text.Json;
using System.Text.Json.Nodes;
using FluentDL.Core.Sources;
using FluentDL.Services.Matching;

namespace FluentDL.Cli.Settings;

/// <summary>
/// Runs <c>fluentdl-cli config path|set|unset|show</c>. Only the CLI's own settings file is ever written, and secret
/// values are never printed: <c>set</c> reports the key and file, and <c>show</c> reports secrets as booleans.
/// </summary>
internal static class CliConfigCommands
{
    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> RunAsync(
        CliOptions options,
        TextWriter stdout,
        TextWriter stderr,
        Func<TextReader>? openStdin = null,
        Func<string, string?>? getEnvironmentVariable = null,
        CancellationToken ct = default)
    {
        var getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        string path;
        try
        {
            path = CliConfigStore.ResolvePath(options.SettingsPath, getEnv);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail(stdout, stderr, 2, $"Invalid settings path: {ex.Message}");
        }

        return options.Command switch
        {
            CliCommandKind.ConfigPath => Write(stdout, 0, new JsonObject
            {
                ["ok"] = true,
                ["path"] = path,
                ["exists"] = File.Exists(path),
            }),
            CliCommandKind.ConfigSet => await SetAsync(options, path, stdout, stderr, openStdin, ct),
            CliCommandKind.ConfigUnset => Unset(options, path, stdout, stderr),
            CliCommandKind.ConfigShow => Show(path, !string.IsNullOrWhiteSpace(options.SettingsPath), stdout, stderr, getEnv),
            CliCommandKind.ConfigModels => await ListModelsAsync(options, stdout, stderr, getEnv, ct),
            _ => Fail(stdout, stderr, 2, "Unknown config subcommand."),
        };
    }

    private static async Task<int> SetAsync(
        CliOptions options,
        string path,
        TextWriter stdout,
        TextWriter stderr,
        Func<TextReader>? openStdin,
        CancellationToken ct)
    {
        if (!CliConfigStore.TryGetKey(options.ConfigKey, out var key))
            return Fail(stdout, stderr, 2, $"Unknown config key '{options.ConfigKey}'. Supported keys: {CliConfigStore.KeyNames}.");

        string? raw;
        if (options.ConfigFromStdin)
        {
            var reader = openStdin?.Invoke();
            if (reader is null)
            {
                raw = await Console.In.ReadToEndAsync(ct);
            }
            else
            {
                using (reader)
                    raw = await reader.ReadToEndAsync(ct);
            }
            raw = raw.TrimEnd('\r', '\n');
        }
        else
        {
            raw = options.ConfigValue;
        }

        if (!CliConfigStore.TryEncodeValue(key.Kind, raw, out var encoded, out var error))
            return Fail(stdout, stderr, 2, $"Invalid value for '{key.Name}': {error}", key.Name);

        try
        {
            CliConfigStore.Set(path, key, encoded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or JsonException)
        {
            return Fail(stdout, stderr, 1, ex.Message, key.Name, path);
        }

        return Write(stdout, 0, new JsonObject
        {
            ["ok"] = true,
            ["key"] = key.Name,
            ["path"] = path,
        });
    }

    private static int Unset(CliOptions options, string path, TextWriter stdout, TextWriter stderr)
    {
        if (!CliConfigStore.TryGetKey(options.ConfigKey, out var key))
            return Fail(stdout, stderr, 2, $"Unknown config key '{options.ConfigKey}'. Supported keys: {CliConfigStore.KeyNames}.");

        bool removed;
        try
        {
            removed = CliConfigStore.Unset(path, key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or JsonException)
        {
            return Fail(stdout, stderr, 1, ex.Message, key.Name, path);
        }

        return Write(stdout, 0, new JsonObject
        {
            ["ok"] = true,
            ["key"] = key.Name,
            ["path"] = path,
            ["removed"] = removed,
        });
    }

    private static int Show(string path, bool usedExplicitSettingsPath, TextWriter stdout, TextWriter stderr, Func<string, string?> getEnv)
    {
        Dictionary<string, string> values;
        try
        {
            values = CliConfigStore.Read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return Fail(stdout, stderr, 1, $"Could not read '{path}': {ex.Message}", path: path);
        }

        var settings = new JsonObject();
        var secrets = new JsonObject();
        foreach (var key in CliConfigStore.Keys)
        {
            values.TryGetValue(key.SettingKey, out var raw);
            if (key.IsSecret)
            {
                secrets[key.Name] = raw is not null && !string.IsNullOrWhiteSpace(CliSettingsService.DecodeSetting<string>(raw));
                continue;
            }

            settings[key.Name] = raw is null
                ? null
                : key.Kind == CliConfigValueKind.Boolean
                    ? JsonValue.Create(CliSettingsService.DecodeSetting<bool?>(raw))
                    : JsonValue.Create(CliSettingsService.DecodeSetting<string>(raw));
        }

        var environment = new JsonArray();
        if (!usedExplicitSettingsPath && !string.IsNullOrWhiteSpace(getEnv(CliConfigStore.SettingsPathEnvironmentVariable)))
            environment.Add(CliConfigStore.SettingsPathEnvironmentVariable);
        foreach (var entry in CliConfigStore.EnvironmentOverrides)
        {
            if (!string.IsNullOrWhiteSpace(getEnv(entry.Variable)))
                environment.Add(entry.Variable);
        }

        return Write(stdout, 0, new JsonObject
        {
            ["ok"] = true,
            ["path"] = path,
            ["exists"] = File.Exists(path),
            ["settings"] = settings,
            ["secrets"] = secrets,
            ["environmentOverrides"] = environment,
        });
    }

    private static async Task<int> ListModelsAsync(
        CliOptions options,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, string?> getEnv,
        CancellationToken ct)
    {
        var loaded = CliSettingsService.Load(
            explicitSettingsPath: options.SettingsPath,
            diagnostics: stderr,
            getEnvironmentVariable: getEnv);

        var endpointKey = options.ConfigFallback ? SettingKeys.LlmMatchFallbackEndpoint : SettingKeys.LlmMatchEndpoint;
        var apiKeyKey = options.ConfigFallback ? SettingKeys.LlmMatchFallbackApiKey : SettingKeys.LlmMatchApiKey;
        var modelKey = options.ConfigFallback ? SettingKeys.LlmMatchFallbackModel : SettingKeys.LlmMatchModel;

        var endpoint = LlmMatchGuardrails.ResolvePresetOrEndpoint(await loaded.ReadSettingAsync<string>(endpointKey));
        var apiKey = (await loaded.ReadSettingAsync<string>(apiKeyKey))?.Trim() ?? string.Empty;
        var model = (await loaded.ReadSettingAsync<string>(modelKey))?.Trim() ?? string.Empty;

        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var httpClient = new HttpClient(handler);
        using var matcher = new OpenAiCompatibleLlmTrackMatcher(loaded, injectedHttpClient: httpClient);

        var result = await matcher.ListModelsAsync(new LlmProviderConfig(endpoint, apiKey, model), ct);
        if (!result.Succeeded)
            return Fail(stdout, stderr, 1, result.Message);

        var modelsArray = new JsonArray();
        foreach (var item in result.Models)
            modelsArray.Add(item);

        return Write(stdout, 0, new JsonObject
        {
            ["ok"] = true,
            ["role"] = options.ConfigFallback ? "fallback" : "primary",
            ["endpoint"] = endpoint,
            ["count"] = result.Models.Count,
            ["models"] = modelsArray,
        });
    }

    private static int Fail(TextWriter stdout, TextWriter stderr, int exitCode, string message, string? key = null, string? path = null)
    {
        stderr.WriteLine($"[fluentdl-cli] {message}");
        var json = new JsonObject { ["ok"] = false };
        if (key is not null)
            json["key"] = key;
        if (path is not null)
            json["path"] = path;
        json["error"] = message;
        return Write(stdout, exitCode, json);
    }

    private static int Write(TextWriter stdout, int exitCode, JsonObject json)
    {
        stdout.WriteLine(json.ToJsonString(PrettyJsonOptions));
        return exitCode;
    }
}

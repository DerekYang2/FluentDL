using System.Text.Json;
using System.Text.Json.Nodes;
using FluentDL.Cli.Output;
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
        CliOutputContext? output = null,
        CancellationToken ct = default)
    {
        var outputContext = output ?? CliOutputContext.Json;
        var getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        string path;
        try
        {
            path = CliConfigStore.ResolvePath(options.SettingsPath, getEnv);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail(stdout, stderr, outputContext, 2, $"Invalid settings path: {ex.Message}");
        }

        return options.Command switch
        {
            CliCommandKind.ConfigPath => WritePath(stdout, path, outputContext),
            CliCommandKind.ConfigSet => await SetAsync(options, path, stdout, stderr, openStdin, outputContext, ct),
            CliCommandKind.ConfigUnset => Unset(options, path, stdout, stderr, outputContext),
            CliCommandKind.ConfigShow => Show(path, !string.IsNullOrWhiteSpace(options.SettingsPath), stdout, stderr, getEnv, outputContext),
            CliCommandKind.ConfigModels => await ListModelsAsync(options, stdout, stderr, getEnv, outputContext, ct),
            _ => Fail(stdout, stderr, outputContext, 2, "Unknown config subcommand."),
        };
    }

    private static int WritePath(TextWriter stdout, string path, CliOutputContext output)
    {
        var exists = File.Exists(path);
        if (output.UsePretty)
        {
            PrettyFormatter.WriteConfigPath(stdout, path, exists, output);
            return 0;
        }

        return Write(stdout, 0, new JsonObject
        {
            ["ok"] = true,
            ["path"] = path,
            ["exists"] = exists,
        });
    }

    private static async Task<int> SetAsync(
        CliOptions options,
        string path,
        TextWriter stdout,
        TextWriter stderr,
        Func<TextReader>? openStdin,
        CliOutputContext output,
        CancellationToken ct)
    {
        if (!CliConfigStore.TryGetKey(options.ConfigKey, out var key))
            return Fail(stdout, stderr, output, 2, $"Unknown config key '{options.ConfigKey}'. Supported keys: {CliConfigStore.KeyNames}.");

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
            return Fail(stdout, stderr, output, 2, $"Invalid value for '{key.Name}': {error}", key.Name);

        try
        {
            CliConfigStore.Set(path, key, encoded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or JsonException)
        {
            return Fail(stdout, stderr, output, 1, ex.Message, key.Name, path);
        }

        if (output.UsePretty)
        {
            PrettyFormatter.WriteConfigSet(stdout, key.Name, path, output);
            return 0;
        }

        return Write(stdout, 0, new JsonObject
        {
            ["ok"] = true,
            ["key"] = key.Name,
            ["path"] = path,
        });
    }

    private static int Unset(CliOptions options, string path, TextWriter stdout, TextWriter stderr, CliOutputContext output)
    {
        if (!CliConfigStore.TryGetKey(options.ConfigKey, out var key))
            return Fail(stdout, stderr, output, 2, $"Unknown config key '{options.ConfigKey}'. Supported keys: {CliConfigStore.KeyNames}.");

        bool removed;
        try
        {
            removed = CliConfigStore.Unset(path, key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or JsonException)
        {
            return Fail(stdout, stderr, output, 1, ex.Message, key.Name, path);
        }

        if (output.UsePretty)
        {
            PrettyFormatter.WriteConfigUnset(stdout, key.Name, path, removed, output);
            return 0;
        }

        return Write(stdout, 0, new JsonObject
        {
            ["ok"] = true,
            ["key"] = key.Name,
            ["path"] = path,
            ["removed"] = removed,
        });
    }

    private static int Show(
        string path,
        bool usedExplicitSettingsPath,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, string?> getEnv,
        CliOutputContext output)
    {
        Dictionary<string, string> values;
        try
        {
            values = CliConfigStore.Read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return Fail(stdout, stderr, output, 1, $"Could not read '{path}': {ex.Message}", path: path);
        }

        var settings = new JsonObject();
        var secrets = new JsonObject();
        var prettySettings = new List<(string Name, string? DisplayValue)>();
        var prettySecrets = new List<(string Name, bool IsSet)>();
        foreach (var key in CliConfigStore.Keys)
        {
            values.TryGetValue(key.SettingKey, out var raw);
            if (key.IsSecret)
            {
                var isSet = raw is not null && !string.IsNullOrWhiteSpace(CliSettingsService.DecodeSetting<string>(raw));
                secrets[key.Name] = isSet;
                prettySecrets.Add((key.Name, isSet));
                continue;
            }

            if (raw is null)
            {
                settings[key.Name] = null;
                prettySettings.Add((key.Name, null));
            }
            else if (key.Kind == CliConfigValueKind.Boolean)
            {
                var decoded = CliSettingsService.DecodeSetting<bool?>(raw);
                settings[key.Name] = JsonValue.Create(decoded);
                prettySettings.Add((key.Name, decoded?.ToString().ToLowerInvariant()));
            }
            else
            {
                var decoded = CliSettingsService.DecodeSetting<string>(raw);
                settings[key.Name] = JsonValue.Create(decoded);
                prettySettings.Add((key.Name, decoded));
            }
        }

        var environment = new JsonArray();
        var prettyEnv = new List<string>();
        if (!usedExplicitSettingsPath && !string.IsNullOrWhiteSpace(getEnv(CliConfigStore.SettingsPathEnvironmentVariable)))
        {
            environment.Add(CliConfigStore.SettingsPathEnvironmentVariable);
            prettyEnv.Add(CliConfigStore.SettingsPathEnvironmentVariable);
        }
        foreach (var entry in CliConfigStore.EnvironmentOverrides)
        {
            if (!string.IsNullOrWhiteSpace(getEnv(entry.Variable)))
            {
                environment.Add(entry.Variable);
                prettyEnv.Add(entry.Variable);
            }
        }

        var exists = File.Exists(path);
        if (output.UsePretty)
        {
            PrettyFormatter.WriteConfigShow(stdout, path, exists, prettySettings, prettySecrets, prettyEnv, output);
            return 0;
        }

        return Write(stdout, 0, new JsonObject
        {
            ["ok"] = true,
            ["path"] = path,
            ["exists"] = exists,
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
        CliOutputContext output,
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
            return Fail(stdout, stderr, output, 1, result.Message);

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

    private static int Fail(
        TextWriter stdout,
        TextWriter stderr,
        CliOutputContext output,
        int exitCode,
        string message,
        string? key = null,
        string? path = null)
    {
        if (output.UsePretty)
        {
            PrettyFormatter.WriteError(stderr, message, output);
            return exitCode;
        }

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

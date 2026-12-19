using System.Globalization;
using System.Runtime.InteropServices;
using FluentDL.Cli.Settings;

namespace FluentDL.Cli.Output;

public enum CliOutputFormat
{
    Auto,
    Json,
    Pretty,
}

public sealed record CliOutputContext(
    bool UsePretty,
    bool UseColor,
    bool UseLiveProgress,
    int Width = 100)
{
    public static readonly CliOutputContext Json = new(UsePretty: false, UseColor: false, UseLiveProgress: false, Width: 100);
}

/// <summary>
/// Resolves whether a command emits structured JSON/JSONL or human-readable terminal output.
/// Precedence: machine-only protocol commands (stream, --jsonl) -> CLI flag (--json/--pretty) ->
/// FLUENTDL_OUTPUT -> saved 'output' setting -> built-in default (auto: pretty on TTY, JSON when redirected).
/// </summary>
internal static class CliOutputResolver
{
    public const string OutputEnvironmentVariable = "FLUENTDL_OUTPUT";
    public const int DefaultWidth = 100;
    public const int MinWidth = 60;
    public const int MaxWidth = 140;

    public static bool TryParseFormat(string? raw, out CliOutputFormat format, out string? error)
    {
        format = CliOutputFormat.Auto;
        error = null;

        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            error = "Expected 'auto', 'json', or 'pretty'.";
            return false;
        }

        switch (trimmed.ToLowerInvariant())
        {
            case "auto":
                format = CliOutputFormat.Auto;
                return true;
            case "json":
                format = CliOutputFormat.Json;
                return true;
            case "pretty":
                format = CliOutputFormat.Pretty;
                return true;
            default:
                error = $"Expected 'auto', 'json', or 'pretty', not '{trimmed}'.";
                return false;
        }
    }

    public static string FormatName(CliOutputFormat format) => format switch
    {
        CliOutputFormat.Json => "json",
        CliOutputFormat.Pretty => "pretty",
        _ => "auto",
    };

    public static CliOutputContext Resolve(
        CliOptions options,
        bool isStdoutRedirected,
        bool supportsAnsi,
        int? detectedWidth = null,
        Func<string, string?>? getEnvironmentVariable = null,
        string? configuredFormatOverride = null,
        bool hasConfiguredFormatOverride = false,
        TextWriter? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Stream and JSONL modes are strict machine protocols and never render pretty output.
        if (options.Command == CliCommandKind.Stream || options.JsonLines)
            return CliOutputContext.Json;

        var getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var resolvedMode = ResolveEffectiveMode(
            options,
            getEnv,
            configuredFormatOverride,
            hasConfiguredFormatOverride,
            diagnostics);

        var usePretty = resolvedMode switch
        {
            CliOutputFormat.Json => false,
            CliOutputFormat.Pretty => true,
            _ => !isStdoutRedirected,
        };

        if (!usePretty)
            return CliOutputContext.Json;

        var noColor = !string.IsNullOrEmpty(getEnv("NO_COLOR"));
        var isDumbTerm = string.Equals(getEnv("TERM")?.Trim(), "dumb", StringComparison.OrdinalIgnoreCase);
        var forceColor = IsTruthyForceColor(getEnv("FORCE_COLOR")) || IsTruthyForceColor(getEnv("CLICOLOR_FORCE"));
        var cliColorDisabled = string.Equals(getEnv("CLICOLOR")?.Trim(), "0", StringComparison.Ordinal);

        var useColor = !noColor && !isDumbTerm && (forceColor || (!isStdoutRedirected && supportsAnsi && !cliColorDisabled));
        var useLiveProgress = !isStdoutRedirected && supportsAnsi && !isDumbTerm;
        var width = ResolveWidth(isStdoutRedirected, detectedWidth, getEnv);

        return new CliOutputContext(
            UsePretty: true,
            UseColor: useColor,
            UseLiveProgress: useLiveProgress,
            Width: width);
    }

    private static CliOutputFormat ResolveEffectiveMode(
        CliOptions options,
        Func<string, string?> getEnv,
        string? configuredFormatOverride,
        bool hasConfiguredFormatOverride,
        TextWriter? diagnostics)
    {
        if (options.OutputFormat != CliOutputFormat.Auto)
            return options.OutputFormat;

        var rawEnv = getEnv(OutputEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(rawEnv))
        {
            if (TryParseFormat(rawEnv, out var envFormat, out var envError))
                return envFormat;

            try { (diagnostics ?? TextWriter.Null).WriteLine($"[fluentdl-cli] Ignoring {OutputEnvironmentVariable}: {envError}"); } catch { }
        }

        var rawConfigured = hasConfiguredFormatOverride
            ? configuredFormatOverride
            : TryReadConfiguredFormat(options.SettingsPath, getEnv);
        if (!string.IsNullOrWhiteSpace(rawConfigured) && TryParseFormat(rawConfigured, out var configuredFormat, out _))
            return configuredFormat;

        return CliOutputFormat.Auto;
    }

    internal static string? TryReadConfiguredFormat(string? explicitSettingsPath, Func<string, string?> getEnv)
    {
        try
        {
            var path = CliConfigStore.ResolvePath(explicitSettingsPath, getEnv);
            if (!File.Exists(path))
                return null;

            var values = CliConfigStore.Read(path);
            if (values.TryGetValue(CliSettingKeys.OutputFormat, out var encoded))
                return CliSettingsService.DecodeSetting<string>(encoded);
        }
        catch
        {
            // Fall back to Auto; the command itself reports any settings-file error cleanly.
        }

        return null;
    }

    private static int ResolveWidth(bool isStdoutRedirected, int? detectedWidth, Func<string, string?> getEnv)
    {
        if (!isStdoutRedirected && detectedWidth is > 0)
            return Math.Clamp(detectedWidth.Value, MinWidth, MaxWidth);

        var rawCols = getEnv("COLUMNS");
        if (!string.IsNullOrWhiteSpace(rawCols)
            && int.TryParse(rawCols.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCols)
            && parsedCols > 0)
        {
            return Math.Clamp(parsedCols, MinWidth, MaxWidth);
        }

        return DefaultWidth;
    }

    private static bool IsTruthyForceColor(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        return !string.Equals(trimmed, "0", StringComparison.Ordinal)
            && !string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase);
    }

    public static int? TryGetConsoleWidth()
    {
        try
        {
            var width = Console.WindowWidth;
            return width > 0 ? width : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Enables Virtual Terminal Processing (ANSI escape sequences) on an interactive Windows console handle
/// and restores the original console mode when disposed.
/// </summary>
internal sealed class ConsoleAnsiScope : IDisposable
{
    private const int StdOutputHandle = -11;
    private const uint EnableVirtualTerminalProcessing = 0x0004;

    private readonly nint _handle;
    private readonly uint _originalMode;
    private readonly bool _restoreMode;

    public bool SupportsAnsi { get; }

    private ConsoleAnsiScope(bool supportsAnsi, nint handle = 0, uint originalMode = 0, bool restoreMode = false)
    {
        SupportsAnsi = supportsAnsi;
        _handle = handle;
        _originalMode = originalMode;
        _restoreMode = restoreMode;
    }

    public static ConsoleAnsiScope EnableIfInteractive(bool isStdoutRedirected)
    {
        if (isStdoutRedirected)
            return new ConsoleAnsiScope(supportsAnsi: false);

        if (!OperatingSystem.IsWindows())
            return new ConsoleAnsiScope(supportsAnsi: true);

        try
        {
            var handle = GetStdHandle(StdOutputHandle);
            if (handle == 0 || handle == -1)
                return new ConsoleAnsiScope(supportsAnsi: false);

            if (!GetConsoleMode(handle, out var mode))
                return new ConsoleAnsiScope(supportsAnsi: false);

            if ((mode & EnableVirtualTerminalProcessing) != 0)
                return new ConsoleAnsiScope(supportsAnsi: true);

            if (SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing))
                return new ConsoleAnsiScope(supportsAnsi: true, handle, mode, restoreMode: true);
        }
        catch
        {
            // Fall back cleanly to plain non-ANSI output.
        }

        return new ConsoleAnsiScope(supportsAnsi: false);
    }

    public void Dispose()
    {
        if (!_restoreMode)
            return;

        try
        {
            SetConsoleMode(_handle, _originalMode);
        }
        catch
        {
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleMode(nint hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleMode(nint hConsoleHandle, uint dwMode);
}

using FFMpegCore;
using FFMpegCore.Enums;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.Helpers;
using FluentDL.Core.Sources;
using FluentDL.Cli.Settings;

namespace FluentDL.Cli.Audio;

/// <summary>
/// Headless <see cref="IAudioConverter"/> backed by <c>FFMpegCore</c>. Discovers <c>ffmpeg</c> (<c>ffmpeg.exe</c> on
/// Windows) from the saved <c>ffmpeg_path</c> setting, the bundled <c>Assets/ffmpeg/bin</c> directory, the executable
/// directory, or PATH.
/// </summary>
public sealed class CliAudioConverter : IAudioConverter
{
    public static string FfmpegExecutableName => OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    public bool IsInitialized { get; private set; }
    public string? FfmpegDirectory { get; private set; }

    public async Task InitializeAsync(ILocalSettingsService settings)
    {
        var configuredPath = await settings.ReadSettingAsync<string>(CliSettingKeys.FFmpegPath);
        var resolvedDir = LocateFfmpegDirectory(configuredPath);
        if (resolvedDir is null)
        {
            IsInitialized = false;
            FfmpegDirectory = null;
            return;
        }

        GlobalFFOptions.Configure(options => options.BinaryFolder = resolvedDir);
        FfmpegDirectory = resolvedDir;
        IsInitialized = true;
    }

    public static string? LocateFfmpegDirectory(string? configuredPath = null) =>
        LocateFfmpegDirectory(configuredPath, Environment.GetEnvironmentVariable("PATH"));

    internal static string? LocateFfmpegDirectory(
        string? configuredPath,
        string? pathEnv,
        string? baseDirectory = null,
        string? executableName = null)
    {
        var exe = executableName ?? FfmpegExecutableName;
        var nameComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var candidate in EnumerateCandidateDirectories(configuredPath, pathEnv, baseDirectory ?? AppContext.BaseDirectory))
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            var dir = candidate.Trim();
            if (IsExecutableFile(dir) && string.Equals(Path.GetFileName(dir), exe, nameComparison))
                return Path.GetDirectoryName(Path.GetFullPath(dir));

            if (Directory.Exists(dir) && IsExecutableFile(Path.Combine(dir, exe)))
                return Path.GetFullPath(dir);
        }

        return null;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "access", SetLastError = true)]
    private static extern int UnixAccess([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string pathname, int mode);

    private const int UnixXOk = 1;

    internal static bool IsExecutableFile(string path)
    {
        if (!File.Exists(path))
            return false;

        if (OperatingSystem.IsWindows())
            return true;

        try
        {
            return UnixAccess(path, UnixXOk) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            try
            {
                var mode = File.GetUnixFileMode(path);
                return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
            }
            catch (Exception modeEx) when (modeEx is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static IEnumerable<string?> EnumerateCandidateDirectories(string? configuredPath, string? pathEnv, string baseDirectory)
    {
        yield return configuredPath;
        yield return Path.Combine(baseDirectory, "Assets", "ffmpeg", "bin");
        yield return baseDirectory;

        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var unquoted = entry.Trim('"').Trim();
                if (string.IsNullOrEmpty(unquoted) || !Path.IsPathFullyQualified(unquoted))
                    continue;
                yield return unquoted;
            }
        }
    }

    public Task RemuxAudioAsync(string inputPath, string outputPath) =>
        RunAudioTransformAsync(inputPath, outputPath, "-c copy -map 0:a:0", deleteOriginal: true);

    public async Task ConvertToFlacAsync(string initialPath, int samplingRate = 48000)
    {
        if (initialPath.EndsWith(".flac", StringComparison.OrdinalIgnoreCase))
            return;

        var outputPath = AudioFiles.RemoveExtension(initialPath) + ".flac";
        await FFMpegArguments.FromFileInput(initialPath)
            .OutputToFile(outputPath, overwrite: true, options => options
                .WithCustomArgument("-sample_fmt s16")
                .WithAudioSamplingRate(samplingRate))
            .ProcessAsynchronously();

        if (File.Exists(outputPath) && File.Exists(initialPath))
            File.Delete(initialPath);
    }

    public async Task ConvertToFlacAsync(string inputPath, string outputPath)
    {
        await RunAudioTransformAsync(inputPath, outputPath, "-c:a flac -sample_fmt s16 -map 0:a:0", deleteOriginal: true);
    }

    public Task ConvertMp4ToM4aAsync(string inputPath, string outputPath) =>
        RunAudioTransformAsync(inputPath, outputPath, "-c copy -map 0:a:0", deleteOriginal: true);

    public Task ConvertToAacAsync(string inputPath, string outputPath) =>
        RunAudioTransformAsync(inputPath, outputPath, "-c:a aac -b:a 192k -map 0:a:0", deleteOriginal: true);

    public Task RemuxOpusAsync(string inputPath, string outputPath) =>
        RunAudioTransformAsync(inputPath, outputPath, "-map 0:a:0 -c copy", deleteOriginal: true);

    public Task ConvertToOpusAsync(string inputPath, string outputPath) =>
        RunAudioTransformAsync(inputPath, outputPath, "-map 0:a:0 -c:a libopus -b:a 160k", deleteOriginal: true);

    public async Task<string?> CreateMp3Async(string initialPath, string? outputDirectory = null)
    {
        if (Path.GetExtension(initialPath).Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            return initialPath;

        var dir = outputDirectory ?? Path.GetDirectoryName(initialPath) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(initialPath);
        var outputPath = string.IsNullOrEmpty(dir) ? stem + ".mp3" : Path.Combine(dir, stem + ".mp3");

        try
        {
            await FFMpegArguments.FromFileInput(initialPath)
                .OutputToFile(outputPath, overwrite: true, options => options
                    .WithAudioCodec(AudioCodec.LibMp3Lame)
                    .WithCustomArgument("-q:a 0")
                    .WithCustomArgument("-c:v copy")
                    .WithCustomArgument("-map_metadata 0")
                    .WithCustomArgument("-id3v2_version 3"))
                .ProcessAsynchronously();
            return outputPath;
        }
        catch
        {
            try
            {
                await FFMpegArguments.FromFileInput(initialPath)
                    .OutputToFile(outputPath, overwrite: true, options => options
                        .WithAudioCodec(AudioCodec.LibMp3Lame)
                        .WithCustomArgument("-q:a 0")
                        .WithCustomArgument("-map_metadata 0")
                        .WithCustomArgument("-id3v2_version 3"))
                    .ProcessAsynchronously();
                return outputPath;
            }
            catch
            {
                return null;
            }
        }
    }

    private static async Task RunAudioTransformAsync(string inputPath, string outputPath, string customArguments, bool deleteOriginal)
    {
        if (string.IsNullOrWhiteSpace(inputPath)) throw new ArgumentException("Input path required.", nameof(inputPath));
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("Output path required.", nameof(outputPath));
        if (!File.Exists(inputPath)) throw new FileNotFoundException("Input file not found.", inputPath);

        var fullInput = Path.GetFullPath(inputPath);
        var fullOutput = Path.GetFullPath(outputPath);
        if (string.Equals(fullInput, fullOutput, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Input and output paths cannot be the same file.");

        var outputDir = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(outputDir))
            Directory.CreateDirectory(outputDir);

        try
        {
            await FFMpegArguments.FromFileInput(fullInput)
                .OutputToFile(fullOutput, overwrite: true, options => options.WithCustomArgument(customArguments))
                .ProcessAsynchronously();

            if (!File.Exists(fullOutput) || new FileInfo(fullOutput).Length == 0)
                throw new InvalidOperationException("FFmpeg did not produce a valid output file.");

            if (deleteOriginal && File.Exists(fullInput))
                File.Delete(fullInput);
        }
        catch
        {
            if (File.Exists(fullOutput))
            {
                try { File.Delete(fullOutput); } catch { }
            }
            throw;
        }
    }
}

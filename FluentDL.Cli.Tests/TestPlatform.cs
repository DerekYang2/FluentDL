using Xunit;

namespace FluentDL.Cli.Tests;

/// <summary>A test that only runs on Windows (for example one that starts cmd.exe or uses Windows paths).</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Windows-only test.";
    }
}

/// <summary>A test that only runs on Linux and macOS.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "Linux and macOS only test.";
    }
}

internal static class TestPlatform
{
    public static string CliExecutableName => OperatingSystem.IsWindows() ? "fluentdl-cli.exe" : "fluentdl-cli";

    public static string FfmpegName => OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    public static string YtDlpName => OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp";

    public static string ResolveCliExecutable()
    {
        var candidate = Path.Combine(AppContext.BaseDirectory, CliExecutableName);
        Assert.True(File.Exists(candidate), $"Expected compiled {CliExecutableName} at '{candidate}'.");
        return candidate;
    }

    /// <summary>Writes an executable shell script on Linux and macOS (mode 0700).</summary>
    public static void WriteUnixScript(string path, string body)
    {
        File.WriteAllText(path, "#!/bin/sh\n" + body.Replace("\r\n", "\n"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Writes a stub file and marks it executable on Linux and macOS so discovery accepts it.</summary>
    public static void WriteStubExecutable(string path, string content = "stub")
    {
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}

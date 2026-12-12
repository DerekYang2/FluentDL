using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace FluentDL.Cli.Settings;

/// <summary>
/// Manages private temporary directories under <c>%LOCALAPPDATA%\FluentDL\CliTemp</c> (Windows) or
/// <c>~/.local/share/FluentDL/CliTemp</c> / <c>~/Library/Application Support/FluentDL/CliTemp</c> (Linux / macOS) for
/// per-run download staging (<c>stage-*</c>) and WinRT settings hive copies (<c>hive-*</c>), including best-effort
/// startup cleanup of stale directories left behind by killed runs.
/// </summary>
public static class CliTempStorage
{
    public const string StagePrefix = "stage-";
    public const string HivePrefix = "hive-";

    private const UnixFileMode OwnerOnlyDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static readonly TimeSpan DefaultStaleAge = TimeSpan.FromMinutes(10);

    public static string DefaultRoot
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
                return Path.Combine(local, "FluentDL", "CliTemp");

            if (OperatingSystem.IsWindows())
                return Path.Combine(Path.GetTempPath(), "FluentDL", "CliTemp");

            var user = SanitizePathSegment(Environment.UserName);
            return Path.Combine(Path.GetTempPath(), $"FluentDL-{user}-CliTemp");
        }
    }

    private static string SanitizePathSegment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "user";

        var chars = raw.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray();
        return new string(chars);
    }

    public static string CreateRunStagingDirectory(string? tempRoot = null) =>
        CreatePrivateSubdirectory(tempRoot, StagePrefix);

    public static string CreateHiveWorkDirectory(string? tempRoot = null) =>
        CreatePrivateSubdirectory(tempRoot, HivePrefix);

    public static string CreatePrivateSubdirectory(string? tempRoot, string prefix)
    {
        var fullRoot = Path.GetFullPath(tempRoot ?? DefaultRoot);
        EnsurePrivateRoot(fullRoot);
        var dir = Path.Combine(fullRoot, prefix + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(dir);
        else
            Directory.CreateDirectory(dir, OwnerOnlyDirectoryMode);
        return dir;
    }

    public static void EnsurePrivateRoot(string root)
    {
        if (OperatingSystem.IsWindows())
            EnsurePrivateRootWindows(root);
        else
            EnsurePrivateRootUnix(root);
    }

    [SupportedOSPlatform("windows")]
    private static void EnsurePrivateRootWindows(string root)
    {
        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var user = WindowsIdentity.GetCurrent().User;
            if (user is not null)
            {
                security.SetOwner(user);
                security.AddAccessRule(new FileSystemAccessRule(
                    user,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            var info = new DirectoryInfo(root);
            if (!info.Exists)
            {
                info.Parent?.Create();
                info.Create(security);
            }
            else if (user is not null)
            {
                info.SetAccessControl(security);
            }
        }
        catch
        {
            Directory.CreateDirectory(root);
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void EnsurePrivateRootUnix(string root)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var parent = Path.GetDirectoryName(normalized);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        if (Directory.Exists(normalized) || File.Exists(normalized))
        {
            if ((File.GetAttributes(normalized) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Refusing to use symlinked temporary directory '{normalized}'.");
        }
        else
        {
            Directory.CreateDirectory(normalized, OwnerOnlyDirectoryMode);
        }

        // Enforce 0700 and fail loudly if the directory is owned by another user (e.g., pre-created in shared /tmp).
        File.SetUnixFileMode(normalized, OwnerOnlyDirectoryMode);
    }

    /// <summary>
    /// Best-effort sweep of stale <c>stage-*</c> and <c>hive-*</c> folders older than <paramref name="maxAge"/>.
    /// Active directories whose folder or nested files were written recently are left untouched.
    /// </summary>
    public static void SweepStaleDirectories(
        string? tempRoot = null,
        TimeSpan? maxAge = null,
        DateTime? utcNow = null)
    {
        var root = tempRoot ?? DefaultRoot;
        if (!Directory.Exists(root))
            return;

        var cutoff = (utcNow ?? DateTime.UtcNow) - (maxAge ?? DefaultStaleAge);

        IEnumerable<string> subdirs;
        try
        {
            subdirs = Directory.EnumerateDirectories(root);
        }
        catch
        {
            return;
        }

        foreach (var dir in subdirs)
        {
            try
            {
                var name = Path.GetFileName(dir);
                if (!name.StartsWith(StagePrefix, StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith(HivePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (GetLatestActivityUtc(dir) < cutoff)
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup: ignore locked directories or permission errors.
            }
        }
    }

    public static void TryDeleteDirectory(string folder, int maxAttempts = 10)
    {
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt + 1 < maxAttempts)
                    Thread.Sleep(50);
            }
        }
    }

    private static DateTime GetLatestActivityUtc(string directoryPath)
    {
        var info = new DirectoryInfo(directoryPath);
        var latest = info.LastWriteTimeUtc;
        if (info.CreationTimeUtc > latest)
            latest = info.CreationTimeUtc;

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directoryPath, "*", SearchOption.AllDirectories))
            {
                var writeUtc = File.GetLastWriteTimeUtc(entry);
                if (writeUtc > latest)
                    latest = writeUtc;
            }
        }
        catch
        {
            // Fall back to the directory's own timestamp.
        }

        return latest;
    }
}

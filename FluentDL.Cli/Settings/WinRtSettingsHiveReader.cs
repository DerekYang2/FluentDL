using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FluentDL.Cli.Settings;

/// <summary>FluentDL holds its packaged settings.dat hive open while running.</summary>
public sealed class SettingsHiveLockedException(string hivePath, Exception inner)
    : IOException(
        $"FluentDL's packaged settings hive ('{hivePath}') is locked by a running FluentDL process. " +
        "Close FluentDL, or export settings in FluentDL (Settings -> Export) and pass --settings <path>.",
        inner);

/// <summary>FluentDL's packaged settings.dat kept changing while being copied.</summary>
public sealed class SettingsHiveChangingException(string hivePath)
    : IOException(
        $"FluentDL's packaged settings hive ('{hivePath}') changed while being copied. " +
        "Close FluentDL and try again, or pass --settings <path>.");

/// <summary>
/// Reads WinRT string settings from a packaged MSIX app's <c>Settings\settings.dat</c> hive without modifying the
/// original files. Copies the hive and its <c>.LOG1</c>/<c>.LOG2</c> transaction logs into a current-user-only
/// temporary directory, loads the copy read-only via <c>RegLoadAppKeyW</c>, enumerates string values under
/// <c>LocalState</c> (and the hive root), unloads, and deletes the temporary copy. Loading the hive is Windows-only;
/// decoding and copying helpers work everywhere.
/// </summary>
public static class WinRtSettingsHiveReader
{
    public const int WinRtStringType = 0x5F5E10C;
    public const int MaxCopyAttempts = 3;

    private const int KeyRead = 0x20019;
    private const int RegProcessAppKey = 0x1;
    private const int RegSz = 1;
    private const int ErrorSuccess = 0;
    private const int ErrorMoreData = 234;
    private const int ErrorNoMoreItems = 259;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int MaxValueNameChars = 16384;
    private const int MaxValueBytes = 1024 * 1024;

    private static readonly string?[] Containers = ["LocalState", null];

    [SupportedOSPlatform("windows")]
    public static Dictionary<string, string> ReadAllStrings(string hivePath, string? tempRoot = null)
    {
        var workDir = CliTempStorage.CreateHiveWorkDirectory(tempRoot);
        try
        {
            var copyPath = CopyConsistently(hivePath, workDir);
            return ReadLoaded(copyPath);
        }
        finally
        {
            CliTempStorage.TryDeleteDirectory(workDir);
        }
    }

    public static string CopyConsistently(string hivePath, string folder, Action<int>? afterCopy = null)
    {
        string[] sources = [hivePath, hivePath + ".LOG1", hivePath + ".LOG2"];
        var copy = Path.Combine(folder, "settings.dat");
        string[] targets = [copy, copy + ".LOG1", copy + ".LOG2"];

        for (var attempt = 1; attempt <= MaxCopyAttempts; attempt++)
        {
            var before = sources.Select(Stamp).ToArray();
            foreach (var target in targets)
            {
                if (File.Exists(target))
                    File.Delete(target);
            }

            for (var i = 0; i < sources.Length; i++)
            {
                if (before[i].Exists)
                    CopyShared(sources[i], targets[i], hivePath);
            }

            afterCopy?.Invoke(attempt);
            if (sources.Select(Stamp).SequenceEqual(before))
                return copy;

            Thread.Sleep(100 * attempt);
        }

        throw new SettingsHiveChangingException(hivePath);
    }

    /// <summary>Decodes a REG_SZ or WinRT string value (dropping WinRT's trailing 8-byte timestamp).</summary>
    public static string? DecodeString(int type, ReadOnlySpan<byte> data)
    {
        if (type == RegSz)
            return Encoding.Unicode.GetString(data).TrimEnd('\0');
        if (type != WinRtStringType || data.Length < 8)
            return null;
        return Encoding.Unicode.GetString(data[..^8]).TrimEnd('\0');
    }

    /// <summary>Encodes a WinRT string value (UTF-16 + NUL terminator + 8-byte FILETIME timestamp) for tests.</summary>
    internal static byte[] EncodeWinRtString(string value, DateTime utc)
    {
        var text = Encoding.Unicode.GetBytes(value + "\0");
        var data = new byte[text.Length + 8];
        text.CopyTo(data, 0);
        BitConverter.GetBytes(utc.ToFileTimeUtc()).CopyTo(data, text.Length);
        return data;
    }

    [SupportedOSPlatform("windows")]
    private static Dictionary<string, string> ReadLoaded(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var status = RegLoadAppKeyW(path, out var root, KeyRead, RegProcessAppKey, 0);
        if (status != ErrorSuccess)
            throw new IOException($"Could not load packaged settings hive (Win32 error {status}).");

        using (root)
        {
            foreach (var container in Containers)
            {
                SafeRegistryHandle? key = null;
                try
                {
                    if (container is null)
                    {
                        EnumerateStrings(root, result);
                        continue;
                    }

                    if (RegOpenKeyExW(root, container, 0, KeyRead, out key) != ErrorSuccess)
                        continue;

                    EnumerateStrings(key, result);
                }
                finally
                {
                    key?.Dispose();
                }
            }
        }

        return result;
    }

    [SupportedOSPlatform("windows")]
    private static void EnumerateStrings(SafeRegistryHandle key, Dictionary<string, string> into)
    {
        var nameBuffer = new char[1024];
        var dataBuffer = new byte[4096];

        for (uint index = 0; ; index++)
        {
            int status;
            int nameLen;
            int dataLen;
            int type;
            var skipped = false;

            while (true)
            {
                nameLen = nameBuffer.Length;
                dataLen = dataBuffer.Length;
                status = RegEnumValueW(key, index, nameBuffer, ref nameLen, IntPtr.Zero, out type, dataBuffer, ref dataLen);

                if (status != ErrorMoreData)
                    break;

                if (dataLen > MaxValueBytes)
                {
                    skipped = true;
                    break;
                }

                var grew = false;
                if (dataLen > dataBuffer.Length)
                {
                    dataBuffer = new byte[dataLen];
                    grew = true;
                }

                if (!grew || nameLen >= nameBuffer.Length - 1)
                {
                    if (nameBuffer.Length < MaxValueNameChars)
                    {
                        var nextNameLen = Math.Min(MaxValueNameChars, Math.Max(nameBuffer.Length * 2, nameLen + 1));
                        nameBuffer = new char[nextNameLen];
                        grew = true;
                    }
                }

                if (!grew)
                {
                    skipped = true;
                    break;
                }
            }

            if (skipped)
                continue;
            if (status == ErrorNoMoreItems)
                break;
            if (status != ErrorSuccess)
                break;

            var name = new string(nameBuffer, 0, nameLen);
            if (into.ContainsKey(name))
                continue;

            var decoded = DecodeString(type, dataBuffer.AsSpan(0, dataLen));
            if (decoded is not null)
                into[name] = decoded;
        }
    }

    private readonly record struct FileStamp(bool Exists, long Length, DateTime WriteUtc);

    private static FileStamp Stamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new FileStamp(true, info.Length, info.LastWriteTimeUtc) : new FileStamp(false, 0, default);
    }

    private static void CopyShared(string source, string destination, string originalHivePath)
    {
        FileStream input;
        try
        {
            input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation)
        {
            throw new SettingsHiveLockedException(originalHivePath, ex);
        }

        using (input)
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
        }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegLoadAppKeyW(string lpFile, out SafeRegistryHandle phkResult, int samDesired, int dwOptions, int reserved);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(SafeRegistryHandle hKey, string lpSubKey, int ulOptions, int samDesired, out SafeRegistryHandle phkResult);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegEnumValueW(
        SafeRegistryHandle hKey,
        uint dwIndex,
        [Out] char[] lpValueName,
        ref int lpcchValueName,
        IntPtr lpReserved,
        out int lpType,
        [Out] byte[]? lpData,
        ref int lpcbData);
}

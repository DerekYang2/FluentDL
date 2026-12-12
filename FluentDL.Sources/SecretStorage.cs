using System.Security.Cryptography;
using System.Text;

namespace FluentDL.Services;

// Saved sign-in tokens. Windows encrypts them for the current user with DPAPI, the same format FluentDL has always
// saved. Linux and macOS have no DPAPI, so they save "plain:" + base64 and rely on the settings file being readable
// only by its owner (fluentdl-cli writes its settings.json with mode 0600).
internal static class SecretStorage
{
    public const string PlainPrefix = "plain:";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool UsesDpapi => OperatingSystem.IsWindows();

    /// <summary>
    /// Whether <paramref name="saved"/> has a format this OS can attempt to decrypt (rejecting Windows DPAPI blobs
    /// on Linux/macOS so status checks do not report unreadable sessions as configured).
    /// </summary>
    public static bool CanReadOnCurrentPlatform(string? saved)
    {
        if (string.IsNullOrWhiteSpace(saved))
            return false;

        if (saved.StartsWith(PlainPrefix, StringComparison.Ordinal))
        {
            var payload = saved.AsSpan(PlainPrefix.Length);
            return !payload.IsWhiteSpace() && System.Buffers.Text.Base64.IsValid(payload);
        }

        if (!OperatingSystem.IsWindows())
            return false;

        var trimmed = saved.AsSpan().Trim();
        return !trimmed.IsEmpty && System.Buffers.Text.Base64.IsValid(trimmed);
    }

    public static string Protect(ReadOnlySpan<byte> plaintext, byte[]? entropy = null)
    {
        if (OperatingSystem.IsWindows())
        {
            var buffer = plaintext.ToArray();
            try
            {
                return Convert.ToBase64String(ProtectedData.Protect(buffer, entropy, DataProtectionScope.CurrentUser));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
            }
        }

        return PlainPrefix + Convert.ToBase64String(plaintext);
    }

    public static string ProtectString(string value, byte[]? entropy = null)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try { return Protect(bytes, entropy); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // Throws CryptographicException for values this platform can't read (a DPAPI blob on Linux or macOS, or one saved
    // by another Windows user) and FormatException for damaged base64. The caller owns the returned buffer and should
    // zero it after use.
    public static byte[] Unprotect(string saved, byte[]? entropy = null)
    {
        ArgumentNullException.ThrowIfNull(saved);

        // Base64 never contains ':', so the prefix can't be confused with a DPAPI value.
        if (saved.StartsWith(PlainPrefix, StringComparison.Ordinal))
            return Convert.FromBase64String(saved[PlainPrefix.Length..]);

        if (!OperatingSystem.IsWindows())
            throw new CryptographicException("This value was encrypted with Windows DPAPI and can only be read on Windows by the user who saved it.");

        var encrypted = Convert.FromBase64String(saved);
        return ProtectedData.Unprotect(encrypted, entropy, DataProtectionScope.CurrentUser);
    }

    public static string UnprotectString(string saved, byte[]? entropy = null)
    {
        var bytes = Unprotect(saved, entropy);
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException ex) { throw new FormatException("Saved secret contained invalid UTF-8 bytes.", ex); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

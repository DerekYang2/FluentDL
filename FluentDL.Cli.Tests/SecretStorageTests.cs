using System.Security.Cryptography;
using System.Text;
using FluentDL.Services;
using Xunit;

namespace FluentDL.Cli.Tests;

public sealed class SecretStorageTests
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("FluentDL.SpotifyUserSession.v1");

    [Fact]
    public void ProtectAndUnprotect_RoundTripWithAndWithoutEntropy()
    {
        var saved = SecretStorage.ProtectString("refresh-token-ü-音");
        Assert.Equal("refresh-token-ü-音", SecretStorage.UnprotectString(saved));

        var withEntropy = SecretStorage.Protect(Encoding.UTF8.GetBytes("{\"RefreshToken\":\"abc\"}"), Entropy);
        var bytes = SecretStorage.Unprotect(withEntropy, Entropy);
        Assert.Equal("{\"RefreshToken\":\"abc\"}", Encoding.UTF8.GetString(bytes));
    }

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Windows_UsesTheExistingDpapiFormat()
    {
        Assert.True(SecretStorage.UsesDpapi);

        var saved = SecretStorage.ProtectString("tidal-refresh");
        Assert.False(saved.StartsWith(SecretStorage.PlainPrefix, StringComparison.Ordinal));

        // Values saved by FluentDL Desktop (plain DPAPI + base64) still read back.
        var desktopValue = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes("desktop-token"), null, DataProtectionScope.CurrentUser));
        Assert.Equal("desktop-token", SecretStorage.UnprotectString(desktopValue));

        // And the CLI's values read back through DPAPI directly, as FluentDL Desktop does.
        var direct = ProtectedData.Unprotect(Convert.FromBase64String(saved), null, DataProtectionScope.CurrentUser);
        Assert.Equal("tidal-refresh", Encoding.UTF8.GetString(direct));

        // The Spotify session entropy has to match too.
        var withEntropy = SecretStorage.ProtectString("spotify", Entropy);
        Assert.Throws<CryptographicException>(() => SecretStorage.Unprotect(withEntropy));
        Assert.Equal("spotify", SecretStorage.UnprotectString(withEntropy, Entropy));
    }

    [UnixFact]
    public void Unix_UsesPlainPrefixAndRejectsDpapiValues()
    {
        Assert.False(SecretStorage.UsesDpapi);

        var saved = SecretStorage.ProtectString("tidal-refresh");
        Assert.Equal(SecretStorage.PlainPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes("tidal-refresh")), saved);

        // A DPAPI value copied from Windows can't be decrypted here; callers treat this like a signed-out session.
        var dpapiLooking = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0xD0, 0x8C, 0x9D, 0xDF });
        Assert.Throws<CryptographicException>(() => SecretStorage.Unprotect(dpapiLooking));
    }

    [Fact]
    public void PlainValues_ReadOnEveryPlatform()
    {
        var plain = SecretStorage.PlainPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes("from-linux"));
        Assert.Equal("from-linux", SecretStorage.UnprotectString(plain));
    }

    [Fact]
    public void DamagedValues_ThrowFormatException()
    {
        Assert.Throws<FormatException>(() => SecretStorage.Unprotect(SecretStorage.PlainPrefix + "not base64!"));
        // Invalid UTF-8 byte sequence (0xFF, 0xFE) must fail instead of silently producing replacement characters.
        Assert.Throws<FormatException>(() => SecretStorage.UnprotectString(SecretStorage.PlainPrefix + Convert.ToBase64String([0xFF, 0xFE])));
        if (OperatingSystem.IsWindows())
            Assert.Throws<FormatException>(() => SecretStorage.Unprotect("not base64!"));
    }

    [Fact]
    public void CanReadOnCurrentPlatform_MatchesOsCapabilities()
    {
        Assert.False(SecretStorage.CanReadOnCurrentPlatform(null));
        Assert.False(SecretStorage.CanReadOnCurrentPlatform("   "));
        Assert.False(SecretStorage.CanReadOnCurrentPlatform("bad data"));
        Assert.False(SecretStorage.CanReadOnCurrentPlatform(SecretStorage.PlainPrefix));
        Assert.False(SecretStorage.CanReadOnCurrentPlatform(SecretStorage.PlainPrefix + "   "));
        Assert.False(SecretStorage.CanReadOnCurrentPlatform(SecretStorage.PlainPrefix + "not-valid-base64!"));
        Assert.True(SecretStorage.CanReadOnCurrentPlatform(SecretStorage.PlainPrefix + Convert.ToBase64String("ok"u8)));

        var dpapiLooking = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0xD0, 0x8C, 0x9D, 0xDF });
        Assert.Equal(OperatingSystem.IsWindows(), SecretStorage.CanReadOnCurrentPlatform(dpapiLooking));
    }
}

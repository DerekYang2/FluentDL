using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using FluentDL.Core.Sources;
using Serilog;

namespace FluentDL.Core.Helpers;

/// <summary>HTTP helpers the sources use: following redirects, and downloading a file with progress. Moved from ApiHelper.</summary>
public static class WebDownloads
{
    private const long MaxCoverBytes = 10L * 1024 * 1024;
    private const int MaxCoverRedirects = 5;
    private static readonly TimeSpan CoverTimeout = TimeSpan.FromSeconds(10);
    private static HttpClient client = new HttpClient();
    private static HttpClient clientNoRedir = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, true);
    private static readonly HttpClient safeCoverClient = CreateSafeCoverClient();

    /// <summary>Downloads a small file, such as a cover image, into memory through the shared client.</summary>
    public static Task<byte[]> GetBytesAsync(string url) => client.GetByteArrayAsync(url);

    /// <summary>
    /// Safely downloads a remote cover image with a 10s timeout, 10 MB size cap, manual redirect validation,
    /// DNS-level private/loopback/ULA IP rejection on every hop, and JPEG/PNG magic-byte verification.
    /// Returns null on any failure so tag writes are never aborted.
    /// </summary>
    public static async Task<byte[]?> TryGetCoverBytesAsync(string? url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var currentUri)
            || (currentUri.Scheme != Uri.UriSchemeHttps && currentUri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(CoverTimeout);

            for (var hop = 0; hop <= MaxCoverRedirects; hop++)
            {
                if (IsDisallowedRemoteHost(currentUri.Host))
                    return null;

                using var response = await safeCoverClient.GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                var status = (int)response.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308)
                {
                    if (hop == MaxCoverRedirects || response.Headers.Location is null)
                        return null;

                    var nextUri = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(currentUri, response.Headers.Location);
                    if (nextUri.Scheme != Uri.UriSchemeHttps && nextUri.Scheme != Uri.UriSchemeHttp)
                        return null;

                    currentUri = nextUri;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    return null;

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrWhiteSpace(mediaType))
                {
                    if (string.Equals(mediaType, "image/svg+xml", StringComparison.OrdinalIgnoreCase))
                        return null;
                    if (!mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }
                }

                if (response.Content.Headers.ContentLength is > MaxCoverBytes)
                    return null;

                await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
                using var ms = new MemoryStream();
                var buffer = new byte[16 * 1024];
                long total = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, cts.Token)) > 0)
                {
                    total += read;
                    if (total > MaxCoverBytes)
                        return null;
                    ms.Write(buffer, 0, read);
                }

                var bytes = ms.ToArray();
                return IsSupportedCoverImageBytes(bytes) ? bytes : null;
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Cover download skipped: " + ex.Message);
            return null;
        }
    }

    private static HttpClient CreateSafeCoverClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                if (IsDisallowedRemoteHost(context.DnsEndPoint.Host))
                    throw new HttpRequestException($"Blocked cover download host '{context.DnsEndPoint.Host}'.");

                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
                if (addresses.Length == 0)
                    throw new HttpRequestException($"Could not resolve cover host '{context.DnsEndPoint.Host}'.");

                foreach (var addr in addresses)
                {
                    if (IsDisallowedIpAddress(addr))
                        throw new HttpRequestException($"Blocked cover download IP '{addr}'.");
                }

                Exception? lastError = null;
                foreach (var addr in addresses)
                {
                    var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(addr, context.DnsEndPoint.Port), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        lastError = ex;
                    }
                }

                throw lastError ?? new HttpRequestException($"Failed to connect to '{context.DnsEndPoint.Host}'.");
            },
        };
        return new HttpClient(handler, disposeHandler: true);
    }

    public static bool IsSupportedCoverImageBytes(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return true; // JPEG
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return true; // PNG
        return false;
    }

    public static bool IsDisallowedRemoteHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return true;

        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (normalized is "localhost" or "ip6-localhost" || normalized.EndsWith(".localhost", StringComparison.Ordinal))
            return true;

        if (IPAddress.TryParse(normalized.Trim('[', ']'), out var ip))
            return IsDisallowedIpAddress(ip);

        return false;
    }

    public static bool IsDisallowedIpAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return true;

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
        {
            if (bytes[0] == 0                                      // 0.0.0.0/8
                || bytes[0] == 10                                  // 10.0.0.0/8
                || (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) // 100.64.0.0/10 CGNAT
                || bytes[0] == 127                                 // 127.0.0.0/8
                || (bytes[0] == 169 && bytes[1] == 254)            // 169.254.0.0/16 link-local
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)  // 172.16.0.0/12
                || (bytes[0] == 192 && bytes[1] == 168)            // 192.168.0.0/16
                || bytes[0] >= 224)                                // multicast & reserved
            {
                return true;
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
        {
            if (ip.IsIPv6LinkLocal
                || ip.IsIPv6SiteLocal
                || ip.IsIPv6Multicast
                || (bytes[0] & 0xFE) == 0xFC) // fc00::/7 Unique Local Address (ULA)
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<Uri?> GetRedirectedUrlAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        try
        {
            Uri prevUri;
            Uri curUri = uri;

            do
            {
                using var response = await clientNoRedir.GetAsync(curUri, cancellationToken);

                if (!response.Headers.Contains("Location"))
                {
                    if (response.StatusCode == System.Net.HttpStatusCode.OK && response.ReasonPhrase == "OK")
                    {
                        return curUri;  // No redirection, return the current URI
                    } 
                    else
                    {
                        return null;
                    }
                }

                prevUri = curUri;
                curUri = new Uri(response.Headers.GetValues("Location").First());
            } while (curUri.AbsoluteUri != prevUri.AbsoluteUri);

            return curUri;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Could not resolve a redirected provider link");
            return null;
        }
    }


    public static async Task DownloadFileAsync(string filePath, string downloadUrl, IProgress<ProgressData> progress)
    {
        using var response = await client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead); 
        response.EnsureSuccessStatusCode(); 
        var contentLength = response.Content.Headers.ContentLength ?? 0;

        using Stream streamRead = await response.Content.ReadAsStreamAsync();
        await using FileStream streamWrite = System.IO.File.Create(filePath);
        long totalBytesRead = 0;
        var buffer = new byte[32768]; // 32KB buffer size
        var firstBufferRead = false;

        Stopwatch stopwatch = Stopwatch.StartNew();
        var lastElapsed = stopwatch.Elapsed;
        int bytesRead;

        // Progress identifier
        var uniqueId = DateTime.Now.Ticks;

        try
        {
            while ((bytesRead = await streamRead.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                await streamWrite.WriteAsync(buffer.AsMemory(0, Math.Min(buffer.Length, bytesRead)));
                totalBytesRead += bytesRead;
                double? percent = contentLength > 0 ? (double)totalBytesRead / contentLength : null;

                var loopElapsed = stopwatch.Elapsed - lastElapsed;
                progress.Report(new ProgressData() { uniqueId = uniqueId, currentBytes = totalBytesRead, totalBytes = contentLength, bps = bytesRead / loopElapsed.TotalSeconds });
                lastElapsed = stopwatch.Elapsed;
            }
        } catch
        {
            throw;
        } finally
        {
            progress.Report(new ProgressData() { uniqueId = uniqueId, currentBytes = contentLength, totalBytes = contentLength, bps = 0 });
        }
    }
}

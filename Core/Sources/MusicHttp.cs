using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DJstudio.Core.Sources;

public sealed class MusicHttp : IDisposable
{
    private enum Resource { Text, Audio, Cover }
    private const int TextLimit = 2 * 1024 * 1024;
    internal const int CoverLimit = 4 * 1024 * 1024;
    internal const int AudioLimit = 128 * 1024 * 1024;
    private static readonly Queue<long> SharedGdRequests = new();
    private readonly Queue<long> gdRequests;
    private readonly HttpClient client;
    private readonly HttpClient? directClient;
    private readonly bool production;
    private volatile bool directNeteaseFallback;

    public bool DirectNeteaseFallback
    {
        get => directNeteaseFallback;
        set => directNeteaseFallback = value;
    }

    public MusicHttp(HttpMessageHandler? handler = null)
    {
        production = handler is null;
        gdRequests = production ? SharedGdRequests : new();
        client = CreateClient(handler, true);
        if (production) directClient = CreateClient(null, false);
    }

    private static HttpClient CreateClient(HttpMessageHandler? handler, bool useProxy)
    {
        var result = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = useProxy,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        }) { Timeout = Timeout.InfiniteTimeSpan };
        result.DefaultRequestHeaders.UserAgent.ParseAdd($"DJstudio/{typeof(MusicHttp).Assembly.GetName().Version}");
        return result;
    }

    public void Dispose()
    {
        client.Dispose();
        directClient?.Dispose();
    }

    public static void Validate(Uri uri)
    {
        if (uri is not { IsAbsoluteUri: true, Scheme: "http" or "https" } || uri.GetLeftPart(UriPartial.Authority).Contains('@') ||
            uri.Port == 0 || uri.IsLoopback || uri.HostNameType is UriHostNameType.Basic or UriHostNameType.Unknown)
            throw new MusicError(I18n.T("http.err_url_scheme"));

        var host = uri.IdnHost.TrimEnd('.');
        if (IPAddress.TryParse(host, out var address) ? !IsPublic(address) :
            !host.Contains('.') || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            throw new MusicError(I18n.T("http.err_private_host"));
    }

    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] Reserved = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
        "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15",
        "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3", "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20",
    }.Select(IPNetwork.Parse).ToArray();

    private static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return (address.AddressFamily == AddressFamily.InterNetwork || GlobalV6.Contains(address)) &&
            !Reserved.Any(network => network.Contains(address));
    }

    public async Task<string> GetTextAsync(Uri uri, CancellationToken token, bool neteaseFallback = false)
    {
        using var data = await DownloadAsync(uri, Resource.Text, token, neteaseFallback).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(data.GetBuffer(), 0, (int)data.Length).TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(text) || text.AsSpan().TrimStart().StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
            text.AsSpan().TrimStart().StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase))
            throw new MusicError(I18n.T("http.err_empty_or_html"));
        return text;
    }

    public async Task<byte[]?> GetCoverAsync(Uri uri, CancellationToken token, bool neteaseFallback = false)
    {
        using var data = await DownloadAsync(uri, Resource.Cover, token, neteaseFallback).ConfigureAwait(false);
        var bytes = data.ToArray();
        return CoverArt.IsSupported(bytes) ? bytes : null;
    }

    public async Task<Stream> OpenAudioAsync(Uri uri, CancellationToken token, bool neteaseFallback = false)
        => await PrepareAudioAsync(await DownloadAsync(uri, Resource.Audio, token, neteaseFallback).ConfigureAwait(false), token).ConfigureAwait(false);

    internal static async Task<Stream> PrepareAudioAsync(MemoryStream data, CancellationToken token)
    {
        var bytes = data.GetBuffer().AsMemory(0, (int)data.Length);
        var extension = DetectAudio(bytes.Span);
        token.ThrowIfCancellationRequested();
        if (extension is ".wav" or ".aiff" or ".ogg" or ".mp3") return data;

        using (data)
        {
            var path = Path.Combine(Path.GetTempPath(), $"DJstudio-{Guid.NewGuid():N}{extension}");
            try
            {
                await File.WriteAllBytesAsync(path, bytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return new TemporaryAudio(path);
            }
            catch
            {
                File.Delete(path);
                token.ThrowIfCancellationRequested();
                throw new MusicError(I18n.T("http.err_temp_write"));
            }
        }
    }

    private async Task<MemoryStream> DownloadAsync(Uri uri, Resource resource, CancellationToken token, bool neteaseFallback)
    {
        var audio = resource == Resource.Audio;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(audio ? 120 : 20));
        var ct = timeout.Token;
        try
        {
            for (var hop = 0; ; hop++)
            {
                ct.ThrowIfCancellationRequested();
                Validate(uri);
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (production && uri.HostNameType == UriHostNameType.Dns)
                {
                    // Pin the destination, including proxy CONNECT, but keep the original HTTP Host and TLS SNI.
                    // The system proxy itself is trusted and may legitimately listen on loopback.
                    var addresses = await Dns.GetHostAddressesAsync(uri.IdnHost, ct).ConfigureAwait(false);
                    if (addresses.Length == 0 || !addresses.All(IsPublic))
                        throw new MusicError(I18n.T("http.err_dns_private"));
                    var ip = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
                    request.RequestUri = new UriBuilder(uri) { Host = ip.ToString() }.Uri;
                    request.Headers.Host = uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}";
                }

                if ((!audio || uri.AbsolutePath.Equals("/api.php", StringComparison.OrdinalIgnoreCase)) &&
                    uri.IdnHost.TrimEnd('.').Equals("music-api.gdstudio.xyz", StringComparison.OrdinalIgnoreCase))
                    CheckGdLimit();
                // Recheck each redirect. A third-party destination must not inherit the proxy exception.
                var direct = neteaseFallback && DirectNeteaseFallback && uri.Scheme == "https" && uri.IsDefaultPort &&
                    (uri.IdnHost == "music.163.com" || uri.IdnHost.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase));
                var transport = direct ? directClient ?? client : client;
                using var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (hop >= 5) throw new MusicError(I18n.T("http.err_too_many_redirects"));
                    if (response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var next))
                        throw new MusicError(I18n.T("http.err_bad_redirect"));
                    uri = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode) throw ResponseError(response);
                var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                if (resource != Resource.Text && (type is "text/html" or "application/xhtml+xml" || type?.Contains("json") == true))
                    throw new MusicError(I18n.T("http.err_html_error"));
                return await ReadLimitedAsync(response.Content, resource, ct).ConfigureAwait(false);
            }
        }
        catch (MusicError) { throw; }
        catch (Exception ex)
        {
            // Transport errors can contain signed URLs, including in nested exceptions.
            token.ThrowIfCancellationRequested();
            if (ct.IsCancellationRequested || ex is OperationCanceledException)
                throw new TimeoutException(I18n.T("http.err_timeout"));
            throw new MusicError(ex switch
            {
                SocketException or HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => I18n.T("http.err_dns"),
                HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => I18n.T("http.err_tls"),
                _ => I18n.T("http.err_generic"),
            });
        }
    }

    private void CheckGdLimit()
    {
        lock (gdRequests)
        {
            var now = Environment.TickCount64;
            while (gdRequests.TryPeek(out var first) && now - first >= 60_000) gdRequests.Dequeue();
            var wait = gdRequests.Count < 5 ? 0 : gdRequests.ElementAt(gdRequests.Count - 5) + 10_000 - now;
            if (gdRequests.Count >= 10) wait = Math.Max(wait, gdRequests.Peek() + 60_000 - now);
            if (wait > 0) throw new MusicError(I18n.T("http.err_gd_ratelimit", (wait + 999) / 1000));
            gdRequests.Enqueue(now);
        }
    }

    private static MusicError ResponseError(HttpResponseMessage response)
    {
        var code = (int)response.StatusCode;
        var reason = I18n.T(code switch
        {
            401 or 403 => "http.status_403",
            404 or 410 => "http.status_404",
            429 => "http.status_429",
            503 => "http.status_503",
            521 => "http.status_521",
            522 or 523 or 524 => "http.status_522",
            _ => "http.status_other",
        });
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
        var hint = delay > TimeSpan.Zero ? I18n.T("http.retry_wait", Math.Ceiling(delay.Value.TotalSeconds)) : I18n.T("http.retry_later");
        return new MusicError(I18n.T("http.response_error", reason, code, hint), code, delay);
    }

    private static async Task<MemoryStream> ReadLimitedAsync(HttpContent content, Resource resource, CancellationToken token)
    {
        var (limit, error) = resource switch
        {
            Resource.Audio => (AudioLimit, I18n.T("http.limit_audio")),
            Resource.Cover => (CoverLimit, I18n.T("http.limit_cover")),
            _ => (TextLimit, I18n.T("http.limit_text")),
        };
        var length = content.Headers.ContentLength;
        if (length > limit) throw new MusicError(error);
        using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var data = new MemoryStream((int)(length ?? 0));
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var count = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (count == 0) break;
            if (data.Length + count > limit) throw new MusicError(error);
            data.Write(buffer, 0, count);
        }
        if (length.HasValue && data.Length != length) throw new MusicError(I18n.T("http.err_incomplete"));
        data.Position = 0;
        return data;
    }

    // Only PrepareAudioAsync assigns a TemporaryAudio suffix, after inspecting the bytes.
    internal static string AudioExtension(Stream audio) => audio switch
    {
        TemporaryAudio file => Path.GetExtension(file.Name),
        MemoryStream data when data.TryGetBuffer(out var bytes) => DetectAudio(bytes.AsSpan()),
        _ => throw new MusicError(I18n.T("http.err_unknown_fmt")),
    };

    private static string DetectAudio(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 44 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WAVE"u8) &&
            bytes[12..].IndexOf("fmt "u8) >= 0 && bytes[12..^5].IndexOf("data"u8) >= 0) return ".wav";
        if (bytes.Length >= 54 && bytes.StartsWith("FORM"u8) && (bytes[8..].StartsWith("AIFF"u8) || bytes[8..].StartsWith("AIFC"u8)) &&
            bytes[12..].IndexOf("COMM"u8) >= 0 && bytes[12..].IndexOf("SSND"u8) >= 0) return ".aiff";
        if (bytes.Length >= 58 && bytes.StartsWith("OggS\0"u8) && bytes[26] > 0 && bytes.Length >= 27 + bytes[26] + 30 &&
            bytes[(27 + bytes[26])..].StartsWith("\x01vorbis"u8)) return ".ogg";
        if (bytes.Length > 48 && bytes.StartsWith("fLaC"u8) && (BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]) & 0x7fffffff) == 34 &&
            BinaryPrimitives.ReadUInt16BigEndian(bytes[8..]) >= 16 && (BinaryPrimitives.ReadUInt32BigEndian(bytes[18..]) >> 12) != 0)
            return ".flac";
        if (bytes.Length >= 32 && bytes[4..].StartsWith("ftyp"u8) && bytes.IndexOf("soun"u8) >= 0 && bytes.IndexOf("mdat"u8) >= 0)
            return ".m4a";
        if (bytes.Length >= 64 && bytes.StartsWith(new byte[] { 0x30, 0x26, 0xb2, 0x75, 0x8e, 0x66, 0xcf, 0x11, 0xa6, 0xd9, 0, 0xaa, 0, 0x62, 0xce, 0x6c }))
            return ".wma";

        if (bytes.Length >= 10 && bytes.StartsWith("ID3"u8))
        {
            var size = 0;
            foreach (var b in bytes[6..10]) size = (size << 7) | b;
            bytes = bytes[Math.Min(bytes.Length, 10 + size)..];
        }
        if (bytes.Length >= 24 && bytes[0] == 0xff && (bytes[1] & 0xe6) == 0xe2 && (bytes[1] & 0x18) != 8 &&
            (bytes[2] >> 4) is > 0 and < 15 && (bytes[2] & 12) != 12)
        {
            // Check for a complete Layer III frame after any ID3 tag.
            var version = (bytes[1] >> 3) & 3;
            ReadOnlySpan<int> rates = [44100, 48000, 32000];
            ReadOnlySpan<int> bitrates = version == 3
                ? [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320]
                : [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
            var rate = rates[(bytes[2] >> 2) & 3] >> (version == 3 ? 0 : version == 2 ? 1 : 2);
            var size = (version == 3 ? 144000 : 72000) * bitrates[bytes[2] >> 4] / rate + ((bytes[2] >> 1) & 1);
            if (bytes.Length >= size) return ".mp3";
        }
        throw new MusicError(I18n.T("http.err_invalid_audio"));
    }

    // Media Foundation must reopen the path on Windows, which may fail with DeleteOnClose.
    private sealed class TemporaryAudio(string path) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) File.Delete(Name);
        }
    }

    internal sealed class MusicError(string message, int? statusCode = null, TimeSpan? retryAfter = null)
        : InvalidOperationException(message)
    {
        public int? StatusCode { get; } = statusCode;
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }
}

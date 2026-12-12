using System.Net;
using DJstudio.Core.Sources;

public static class MusicHttpTests
{
    private static readonly Uri Source = new("https://source.example/track.mp3?key=never-log-this");
    internal static readonly byte[] Cover = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    public static async Task Check()
    {
        foreach (var url in new[]
        {
            "file:///C:/test", "ftp://source.example/file", "https://user:never-log-this@source.example/", "https://@source.example/",
            "http://localhost./", "http://a.localhost/", "http://router.local/", "http://intranet/", "http://127.1/",
            "http://0x7f000001/", "http://0.0.0.0/", "http://10.0.0.1/", "http://100.64.1.1/", "http://169.254.169.254/",
            "http://172.31.255.255/", "http://192.168.1.1/", "http://224.0.0.1/", "http://[::1]/", "http://[::]/",
            "http://[::ffff:10.2.3.4]/", "http://[fd00::123]/", "http://[fe80::1]/", "http://[2002:7f00:1::]/",
        })
            await Reject(() => { MusicHttp.Validate(new Uri(url)); return Task.CompletedTask; });
        MusicHttp.Validate(new Uri("https://8.8.8.8/"));
        MusicHttp.Validate(new Uri("https://[2606:4700:4700::1111]/"));

        var calls = 0;
        using (var http = new MusicHttp(new Fake(request =>
        {
            calls++;
            Require(request.Headers.UserAgent.ToString() == $"DJstudio/{typeof(MusicHttp).Assembly.GetName().Version}", "User-Agent");
            return request.RequestUri == Source ? Redirect("../music") : new HttpResponseMessage
            {
                Content = new StringContent(request.RequestUri!.AbsoluteUri),
            };
        })))
        {
            Require(await http.GetTextAsync(Source, default) == "https://source.example/music" && calls == 2, "relative redirect");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Cancelled(http, cancelled.Token);
            Require(calls == 2, "cancel before send");
        }

        calls = 0;
        using (var http = new MusicHttp(new Fake(_ => { calls++; return Redirect("//127.0.0.1/secret"); })))
        {
            await Reject(() => http.GetTextAsync(Source, default));
            Require(calls == 1, "redirect to loopback");
        }
        using (var http = new MusicHttp(new Fake(_ => Redirect("/loop"))))
            await Reject(() => http.OpenAudioAsync(Source, default), "重定向");
        using (var http = new MusicHttp(new Fake(_ => throw new HttpRequestException(Source.ToString(), new IOException(Source.ToString())))))
            await Reject(() => http.GetTextAsync(Source, default), "网络");
        using (var http = new MusicHttp(new Fake(_ => throw new TaskCanceledException(Source.ToString()))))
            await Reject(() => http.GetTextAsync(Source, default), "超时");
        using (var cancellation = new CancellationTokenSource())
        using (var http = new MusicHttp(new Fake(_ => { cancellation.Cancel(); throw new OperationCanceledException(Source.ToString()); })))
            await Cancelled(http, cancellation.Token);

        foreach (var status in new[] { 429, 503, 521, 522, 523, 524 })
        {
            using var http = new MusicHttp(new Fake(_ => new HttpResponseMessage((HttpStatusCode)status)
            {
                ReasonPhrase = "never-log-this", Headers = { RetryAfter = new(TimeSpan.FromSeconds(12)) },
            }));
            await Reject(() => http.GetTextAsync(Source, default), $"HTTP {status}", "12 秒");
        }

        calls = 0;
        using (var http = new MusicHttp(new Fake(_ => { calls++; return Bytes("[]"u8.ToArray()); })))
        {
            var api = new Uri("https://music-api.gdstudio.xyz/api.php?types=search");
            for (var i = 0; i < 5; i++) await http.GetTextAsync(api, default);
            await Reject(() => http.GetTextAsync(api, default), "等待", "秒");
            await Reject(() => http.GetCoverAsync(new Uri(api, "?types=pic"), default), "等待", "秒");
            for (var i = 0; i < 12; i++) await http.GetTextAsync(Source, default);
            Require(calls == 17, "GD limit must not throttle CDN");
        }

        foreach (var bytes in new[] { Array.Empty<byte>(), "<html>no</html>"u8.ToArray(), "{\"error\":1}"u8.ToArray(),
                     "ID3 not a valid MP3 audio response"u8.ToArray(), "OggS"u8.ToArray(), new byte[256] })
        {
            using var http = new MusicHttp(new Fake(_ => Bytes(bytes)));
            await Reject(() => http.OpenAudioAsync(Source, default), "音频");
        }
        using (var http = new MusicHttp(new Fake(_ => new HttpResponseMessage
        {
            Content = new StreamContent(new MemoryStream(new byte[2 * 1024 * 1024 + 1])) { Headers = { ContentLength = null } },
        })))
            await Reject(() => http.GetTextAsync(Source, default), "2 MiB");
        using (var http = new MusicHttp(new Fake(_ => new HttpResponseMessage
        {
            Content = new ByteArrayContent([]) { Headers = { ContentLength = 128 * 1024 * 1024 + 1 } },
        })))
            await Reject(() => http.OpenAudioAsync(Source, default), "128 MiB");

        const int coverLimit = 4 * 1024 * 1024;
        using (var http = new MusicHttp(new Fake(_ => Bytes(Cover))))
            Require((await http.GetCoverAsync(Source, default)).AsSpan().SequenceEqual(Cover), "image by bytes, not suffix");
        using (var http = new MusicHttp(new Fake(_ => Bytes(Cover[..^12]))))
            Require(await http.GetCoverAsync(Source, default) == null, "truncated cover rejected");
        using (var http = new MusicHttp(new Fake(_ => Redirect("http://192.168.0.1/art"))))
            await Reject(() => http.GetCoverAsync(Source, default), "内网");
        using (var http = new MusicHttp(new Fake(_ => new HttpResponseMessage
        {
            Content = new ByteArrayContent([]) { Headers = { ContentLength = coverLimit + 1 } },
        })))
            await Reject(() => http.GetCoverAsync(Source, default), "4 MiB");
        using (var http = new MusicHttp(new Fake(_ => new HttpResponseMessage
        {
            Content = new StreamContent(new MemoryStream(new byte[coverLimit + 1])) { Headers = { ContentLength = null } },
        })))
            await Reject(() => http.GetCoverAsync(Source, default), "4 MiB");

        var wave = Convert.FromHexString("524946462600000057415645666D74201000000001000100401F0000803E00000200100064617461020000000000");
        using (var http = new MusicHttp(new Fake(_ => Bytes(wave))))
        using (var audio = await http.OpenAudioAsync(Source, default))
            Require(audio is MemoryStream && audio.Position == 0 && audio.Length == wave.Length, "in-memory WAV");
        using (var http = new MusicHttp(new Fake(_ => new HttpResponseMessage
        {
            Content = new ByteArrayContent(wave) { Headers = { ContentType = new("application/json") } },
        })))
            await Reject(() => http.OpenAudioAsync(Source, default));

        var mp3 = new byte[417];
        Convert.FromHexString("FFFB9000").CopyTo(mp3, 0);
        using (var http = new MusicHttp(new Fake(_ => Bytes(mp3[..32]))))
            await Reject(() => http.OpenAudioAsync(Source, default), "音频");
        using (var http = new MusicHttp(new Fake(_ => Bytes(mp3))))
        using (var audio = await http.OpenAudioAsync(Source, default))
            Require(audio is MemoryStream && audio.Position == 0, "in-memory MP3");

        var flac = new byte[64];
        Convert.FromHexString("664C614380000022100010000000000000000AC442F0").CopyTo(flac, 0);
        using (var http = new MusicHttp(new Fake(_ => Bytes(flac))))
        {
            string path;
            await using (var audio = await http.OpenAudioAsync(Source, default))
            {
                path = ((FileStream)audio).Name;
                Require(path.EndsWith(".flac") && audio.Position == 0 && File.ReadAllBytes(path).SequenceEqual(flac), "MF reopen");
            }
            Require(!File.Exists(path), "async temporary cleanup");
            using (var audio = await http.OpenAudioAsync(Source, default)) path = ((FileStream)audio).Name;
            Require(!File.Exists(path), "temporary cleanup");
        }
        Console.WriteLine("PASS: MusicHttp URL guards, redirects, cancellation, rate limit, errors, audio and cleanup");
    }

    private static HttpResponseMessage Redirect(string target) => new(HttpStatusCode.Redirect)
    {
        Headers = { Location = new Uri(target, UriKind.RelativeOrAbsolute) },
    };

    private static HttpResponseMessage Bytes(byte[] data) => new() { Content = new ByteArrayContent(data) };

    private static async Task Reject(Func<Task> action, params string[] expected)
    {
        try { await action(); }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            Require(!ex.ToString().Contains("never-log-this") && expected.All(ex.Message.Contains), "unsafe or unexpected error");
            return;
        }
        throw new Exception("Expected MusicHttp rejection");
    }

    private static async Task Cancelled(MusicHttp http, CancellationToken token)
    {
        try { await http.GetTextAsync(Source, token); }
        catch (OperationCanceledException ex) when (ex.CancellationToken == token && !ex.ToString().Contains("never-log-this")) { return; }
        throw new Exception("Expected caller cancellation");
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

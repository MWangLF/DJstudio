using System.Net;
using DJstudio.Core.Sources;

internal static class NeteaseFallbackTests
{
    public static async Task Check()
    {
        var calls = new List<Uri>();
        var failedStatus = 521;
        var blocked = false;
        using var http = new MusicHttp(new Handler(uri =>
        {
            calls.Add(uri);
            if (uri.Host != "music.163.com") return new HttpResponseMessage((HttpStatusCode)failedStatus);
            var json = uri.AbsolutePath switch
            {
                "/api/cloudsearch/pc" when uri.Query.Contains("offset=20") => """{"code":200,"result":{"songCount":0}}""",
                "/api/cloudsearch/pc" => """
                    {"code":200,"result":{"songCount":21,"songs":[
                      {"id":42,"name":"晴天","ar":[{"name":"A"},{"name":"B"}],"al":{"name":"C","picUrl":"https://p2.music.126.net/pic.jpg?token=secret"}},
                      {"id":42,"name":"duplicate"},{"id":"bad","name":"bad id"}]}}
                    """,
                "/api/song/lyric" => """{"code":200,"lrc":{"lyric":"[00:01]A"}}""",
                "/api/song/enhance/player/url" when blocked => """{"code":200,"data":[{"id":42,"code":200,"url":"https://m10.music.126.net/preview","freeTrialInfo":{"end":20}}]}""",
                "/api/song/enhance/player/url" => """{"code":200,"data":[{"id":42,"code":200,"url":"http://m10.music.126.net/song.mp3","freeTrialInfo":null}]}""",
                _ => throw new Exception("Unexpected request"),
            };
            return new HttpResponseMessage { Content = new StringContent(json) };
        }));
        var source = new OnlineProvider(OnlineSource.BuiltIn, http);
        var page = await source.SearchPageAsync("晴天 &+", "netease", 320, 2, default);
        var track = page.Tracks.Single();
        Require(page.UsedNeteaseFallback && page.HasNext && source.NeteaseFallbackActive && calls.Count == 2 &&
            calls[0].Host == "music-api.gdstudio.xyz" && calls[1].Query.Contains("s=%E6%99%B4%E5%A4%A9%20%26%2B") &&
            calls[1].Query.Contains("offset=10&limit=10"), "fallback route, encoding and page");
        Require(track.Title == "晴天" && track.Detail == "A / B · C" && track.Online?.Bitrate == 320 &&
            track.LyricKey == new Track("gd", "42", "", "", new OnlineSong("netease", 128, "42")).LyricKey && track.ForStorage() != track,
            "retain original cache and lyric identity, remove temporary cover URL");
        var audio = await source.ResolveAudioAsync(track, default);
        Require(audio.Scheme == "https" && calls[^1].Query.Contains("ids=%5B42%5D&br=320000"), "track and bitrate");
        Require(await source.GetLyricsAsync(track, default) == "[00:01]A", "lyrics");
        var empty = await source.SearchPageAsync("test", "netease", 320, 3, default);
        Require(!empty.HasNext && empty.Tracks.Count == 0 && calls.Skip(1).All(c => c.Host == "music.163.com"), "cooldown and empty results");
        blocked = true;
        try { await source.ResolveAudioAsync(track, default); throw new Exception("trial stream accepted"); }
        catch (InvalidDataException ex) when (ex.Message.Contains("完整播放地址")) { }
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var before = calls.Count;
        try { await source.SearchAsync("test", cancel.Token); throw new Exception("cancelled search accepted"); }
        catch (OperationCanceledException) { }
        Require(calls.Count == before, "cancel before fallback");

        async Task CheckNoForward(OnlineProvider provider, string platform)
        {
            var count = calls.Count;
            try { await provider.SearchPageAsync("test", platform, 128, 1, default); throw new Exception("expected failure"); }
            catch (InvalidOperationException ex) when (ex.Message.Contains($"HTTP {failedStatus}")) { }
            Require(calls.Count == count + 1 && calls[^1].Host != "music.163.com", "no unexpected fallback");
        }
        await CheckNoForward(source, "joox");
        await CheckNoForward(source, "bilibili");
        await CheckNoForward(new OnlineProvider(new OnlineSource { Name = "custom", Endpoint = "https://example.org/api.php" }, http), "netease");
        foreach (var status in new[] { 403, 429, 503 })
        {
            failedStatus = status;
            using var other = new MusicHttp(new Handler(uri => { calls.Add(uri); return new HttpResponseMessage((HttpStatusCode)status); }));
            await CheckNoForward(new OnlineProvider(OnlineSource.BuiltIn, other), "netease");
        }
        Console.WriteLine("PASS: GD 521 fallback, paging, playback URL, lyrics, cache identity, cancellation and source isolation");
    }

    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new Exception($"NetEase fallback failed: {detail}");
    }

    private sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request.RequestUri!));
    }
}

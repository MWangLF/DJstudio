using DJstudio.Core.Audio;
using DJstudio.Core.Sources;
using DJstudio.Core.Playback;

internal static class OnlineSourceTests
{
    public static async Task Live(bool direct = false)
    {
        // Explicit opt-in only. Resolve the address but never request the recording.
        using var http = new MusicHttp { DirectNeteaseFallback = direct };
        var source = new OnlineProvider(OnlineSource.BuiltIn, http);
        var result = await source.SearchPageAsync("Canon", "netease", 128, 1, default);
        Require(result.Tracks.Count > 0, "GD search");
        var first = result.Tracks[0];
        await source.ResolveAudioAsync(first, default);
        var lrc = await source.GetLyricsAsync(first, default);
        var route = result.UsedNeteaseFallback ? "NetEase fallback" : "GD";
        Console.WriteLine($"PASS: {route} live search {result.Tracks.Count} results, playback URL resolved, LRC length {lrc?.Length ?? 0}");
    }

    public static async Task Check(string folder)
    {
        var requests = new List<Uri>();
        var sample = await File.ReadAllBytesAsync(Path.Combine(folder, "B.mp3"));
        using var http = new MusicHttp(new Handler(uri =>
        {
            requests.Add(uri);
            if (uri.Host == "music-api.gdstudio.xyz")
            {
                if (uri.Query.Contains("types=url")) return Json("""{"url":"https://cdn.example/test.mp3"}""");
                if (uri.Query.Contains("types=lyric")) return Json("""{"lyric":"[00:02]Line"}""");
                return Json("""
                    [{"id":7,"source":"joox","lyric_id":"a+b","name":"Canon","artist":["A","B"],"album":"C"},
                     {"id":"7","source":"joox","name":"duplicate"}, {"name":"missing ID"}]
                    """);
            }
            return uri.AbsolutePath switch
            {
                "/find" => Json("""{"data":{"rows":[{"id":7,"title":"Other","singers":[{"label":"Z"}],"url":"https://cdn.example/test.mp3?token=secret"}]}}"""),
                "/resolve/7" => Json("""{"files":[{"link":"https://cdn.example/test.mp3"}]}"""),
                "/words" => Json("[00:01.20]Original"),
                "/bad" => Json("not json"),
                "/test.mp3" => new ByteArrayContent(sample),
                _ => throw new Exception("unexpected request"),
            };
        }));
        var source = new OnlineSource
        {
            Name = "custom", GdCompatible = false, Platform = "joox", SearchUrl = "https://songs.example/find?q={query}",
            ItemsPath = "data.rows", TitlePath = "title", ArtistPath = "singers.0.label",
            LyricsUrl = "https://songs.example/words?id={lyricId}", LyricsPath = "",
        };
        var local = new LocalTrackSource();
        var registry = new TrackSources([local]);
        registry.ConfigureOnline(http, [source]);
        var gd = registry.Online(OnlineSource.BuiltInId);
        Require(OnlineSource.BuiltIn.Endpoint == "https://music.gdstudio.xyz/", "international GD site");
        foreach (var endpoint in new[] { "https://music.gdstudio.xyz", "https://music.gdstudio.xyz/", "https://music.gdstudio.xyz/api.php" })
        {
            Uri? target = null;
            using var site = new MusicHttp(new Handler(uri => { target = uri; return Json("[]"); }));
            var international = new OnlineProvider(new OnlineSource { Name = "international", Endpoint = endpoint }, site);
            await international.SearchAsync("Canon", default);
            Require(target?.GetLeftPart(UriPartial.Path) == "https://music-api.gdstudio.xyz/api.php", "public API for GD international");
        }
        var result = await gd.SearchPageAsync("歌 &+/#", "netease", 320, 3, default);
        var song = result.Tracks.Single();
        Require(song.Id == "7" && song.Detail == "A / B · C" && song.Online?.Platform == "joox", "GD result and de-duplication");
        Require(requests[0].Query.Contains("name=%E6%AD%8C%20%26%2B%2F%23") && requests[0].Query.Contains("pages=3"), "query encoding and paging");
        var custom = registry.Online(source.Id);
        var other = (await custom.SearchAsync("Canon", default)).Single();
        Require(other.Title == "Other" && other.Detail == "Z" && other.LyricKey != song.LyricKey, "custom mappings and source isolation");
        Require(other.ForStorage().Online?.DirectUrl == null && other.ForStorage().LyricKey == other.LyricKey, "signed URL excluded");
        Require(await registry.GetLyricsAsync(song, default) == "[00:02]Line" && requests[^1].Query.Contains("id=a%2Bb"), "distinct lyric ID");
        Require(await registry.GetLyricsAsync(other, default) == "[00:01.20]Original" && requests[^1].Query == "?id=7", "raw lyrics");
        await using (var audio = await registry.OpenAudioAsync(song, default))
        {
            Require(requests[^2].Query.Contains("source=joox&id=7&br=320"), "queued platform and bitrate");
            var ogg = await new AudioTranscoder().EncodeVorbisAsync(audio, 2, 48000, default);
            Require(ScdTiming.Read(ScdFile.CreateVorbis(ogg), 0)?.Duration is > 2.9 and < 3.1, "remote MP3 to SCD");
        }
        await using (var audio = await registry.OpenAudioAsync(other, default))
        {
            var target = Path.Combine(folder, "online-preview.wav");
            await new AudioTranscoder().DecodePcmAsync(audio, target, default);
            Require(new FileInfo(target).Length > 1000 && requests[^1].Query == "?token=secret", "direct audio to preview");
        }
        var resolver = new OnlineProvider(source with { AudioUrl = "https://songs.example/resolve/{id}", AudioPath = "files.0.link" }, http);
        Require((await resolver.ResolveAudioAsync(other, default)).Host == "cdn.example", "custom playback lookup");
        var alias = new OnlineProvider(new OnlineSource { Name = "alias", Endpoint = "https://songs.example/bad" }, http);
        try { await alias.SearchAsync("test", default); throw new Exception("bad JSON accepted"); }
        catch (InvalidDataException) { }
        Require(requests[^1].Host == "songs.example" && requests[^1].Query.Contains("types=search"), "GD-compatible endpoint");
        foreach (var bad in new[] { "https://{query}.example/find", "https://songs.example/find?q={typo}", "file:///test?q={query}" })
        {
            try { (source with { SearchUrl = bad }).Validate(); throw new Exception("invalid template accepted"); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
        }
        var localTrack = local.ImportFile(Path.Combine(folder, "B.mp3"));
        registry.ConfigureOnline(http, [source with { Enabled = false }]);
        try { await registry.OpenAudioAsync(other, default); throw new Exception("disabled source contacted"); }
        catch (InvalidOperationException) { }
        var count = requests.Count;
        await using var input = await registry.OpenAudioAsync(localTrack, default);
        Require(localTrack.LyricKey == localTrack.Id && input is FileStream && requests.Count == count, "local files stay offline");
        await CheckCovers(localTrack, folder, sample);
        await CheckSwitch(local, localTrack, song);
        Console.WriteLine("PASS: GD and custom GET providers, platform and quality, lyric IDs, mixed queue cancellation, preview and SCD");
    }

    private static async Task CheckCovers(Track local, string folder, byte[] sample)
    {
        var calls = new List<Uri>();
        using var http = new MusicHttp(new Handler(uri =>
        {
            calls.Add(uri);
            if (uri.Query.Contains("types=search"))
                return Json("""[{"id":7,"name":"Song","pic_id":"a+b&c","source":"joox"},{"id":8,"name":"No picture"}]""");
            if (uri.Query.Contains("types=pic")) return Json("""{"url":"https://cdn.example/photo?token=gd"}""");
            if (uri.AbsolutePath == "/photo") return new ByteArrayContent(MusicHttpTests.Cover);
            if (uri.AbsolutePath == "/audio") return new ByteArrayContent(sample);
            return Json("""
                [{"id":7,"name":"Song","url":"https://cdn.example/audio?token=audio","art":[{"link":"https://cdn.example/photo?token=custom"}]},
                 {"id":8,"name":"Private","art":[{"link":"http://127.0.0.1/art"}]}]
                """);
        }));
        var alias = new OnlineSource { Name = "alias", Endpoint = "https://alias.example/api?v=1" };
        var custom = new OnlineSource { Name = "custom", GdCompatible = false, SearchUrl = "https://songs.example/find?q={query}", CoverPath = "art.0.link" };
        var registry = new TrackSources([]);
        registry.ConfigureOnline(http, [alias, custom]);
        foreach (var id in new[] { OnlineSource.BuiltInId, alias.Id })
        {
            var before = calls.Count;
            var tracks = await registry.Online(id).SearchAsync("q", default);
            Require(await registry.GetOnlineCoverAsync(tracks[1], default) == null && calls.Count == before + 1, "no prefetch or song ID fallback");
            var image = await registry.GetOnlineCoverAsync(tracks[0].ForStorage(), default);
            Require(image.AsSpan().SequenceEqual(MusicHttpTests.Cover) && calls.Count == before + 3 &&
                calls[^2].Host == calls[before].Host && calls[^2].Query.Contains("types=pic&source=joox&id=a%2Bb%26c&size=500") &&
                calls[^1].Query == "?token=gd", "GD picture lookup uses the song platform and escaped picture ID");
        }
        var results = await registry.Online(custom.Id).SearchAsync("q", default);
        var direct = results[0];
        var count = calls.Count;
        Require(await registry.GetOnlineCoverAsync(local, default) == null && await registry.GetOnlineCoverAsync(results[1], default) == null &&
            await registry.GetOnlineCoverAsync(direct.ForStorage(), default) == null && calls.Count == count, "local, private and stripped links stay offline");
        using var cache = registry.Cache;
        var cacheFolder = Path.Combine(folder, "custom-cache");
        await cache.ConfigureAsync(cacheFolder, 1);
        await registry.DecodeAsync(direct, s => Task.FromResult(s.Length), default);
        count++;
        Require(calls.Count == count && calls[^1].AbsolutePath == "/audio", "decode does not fetch cover");
        Require((await registry.GetOnlineCoverAsync(direct, default)).AsSpan().SequenceEqual(MusicHttpTests.Cover) &&
            calls.Count == count + 1 && calls[^1].Query == "?token=custom", "nested custom cover field");
        registry.ConfigureOnline(http, [custom with { CoverPath = "art.1.link" }]);
        await cache.ConfigureAsync(cacheFolder, 1);
        var stored = cache.Recent.Single().Track;
        var info = Directory.GetFiles(cacheFolder, "*.djmeta", SearchOption.AllDirectories).Single();
        Require(!File.ReadAllText(info).Contains("token=") &&
            await registry.DecodeAsync(stored, s => Task.FromResult(s.Length), default) == sample.Length &&
            (await registry.GetOnlineCoverAsync(stored, default)).AsSpan().SequenceEqual(MusicHttpTests.Cover) && calls.Count == count + 1,
            "custom cover mapping changes preserve cache without storing either signed link");
        await cache.ConfigureAsync("", 0);
        registry.ConfigureOnline(http, []);
        Require(await registry.GetOnlineCoverAsync(direct, default) == null && calls.Count == count + 1, "disabled cover source");

        var slow = new SlowHandler();
        using var delayed = new MusicHttp(slow);
        registry.ConfigureOnline(delayed, [custom]);
        using var cancel = new CancellationTokenSource();
        var pending = registry.GetOnlineCoverAsync(direct, cancel.Token);
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        try { await pending; throw new Exception("cover cancellation ignored"); }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token && slow.Cancelled) { }
    }

    private static async Task CheckSwitch(LocalTrackSource local, Track file, Track online)
    {
        var slow = new SlowHandler();
        using var http = new MusicHttp(slow);
        var registry = new TrackSources([local]);
        registry.ConfigureOnline(http, []);
        var opened = new TaskCompletionSource<Track>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var queue = new PlaybackQueue(async (track, token) =>
        {
            await using var audio = await registry.OpenAudioAsync(track, token);
            opened.TrySetResult(track);
            return new TestSession();
        });
        queue.PlayNow(online);
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        queue.Enqueue(file);
        queue.Next();
        Require(await opened.Task.WaitAsync(TimeSpan.FromSeconds(5)) == file && slow.Cancelled && queue.Snapshot().Error == null,
            "skip interrupts a pending network request and starts local audio");
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            finally { Cancelled = cancellationToken.IsCancellationRequested; }
            throw new Exception("unreachable");
        }
    }

    private static StringContent Json(string text) => new(text);
    private static void Require(bool ok, string test)
    {
        if (!ok) throw new Exception($"Online source check failed: {test}");
    }

    private sealed class Handler(Func<Uri, HttpContent> serve) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage { Content = serve(request.RequestUri!) });
    }
}

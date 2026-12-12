using System.Text.Json;
using DJstudio.Core.Sources;

internal static class NeteaseCollectionTests
{
    public static async Task Check()
    {
        await AlbumAndLinks();
        await Playlist();
        await Rejections();
        await Cancellation();
        Console.WriteLine("PASS: NetEase public collections, safe share links, ordered batches, missing tracks and cancellation");
    }

    private static async Task AlbumAndLinks()
    {
        const string album = """
            {"code":200,"album":{"id":42,"name":"专辑","size":3,"picId_str":"109951167778492613",
              "picUrl":"https://p1.music.126.net/cover.jpg?token=secret","songs":[
              {"id":222,"name":"第二首","artists":[{"name":"甲"},{"name":"乙"}],"mp3Url":"https://example.org/private"},
              {"id":"111","name":"第一首","album":{"name":"另一张","picId":"https://example.org","picUrl":"https://example.org/pic.jpg"}}]}}
            """;
        var handler = new Handler(_ => album);
        using var http = new MusicHttp(handler);
        foreach (var input in new[]
        {
            " 00042 ", "https://music.163.com/album?id=42", "http://music.163.com/#/album?userid=1&id=42",
            "分享专辑《测试》https://y.music.163.com/m/album?id=42&uct2=abc%2Fdef（来自网易云音乐）",
            "分享链接：music.163.com/album/42/123/?userid=123", "https://music.163.com/m/album/42/",
        })
        {
            var kind = input.Trim() == "00042" ? NeteaseKind.Album : NeteaseKind.Playlist;
            var result = await NeteaseCollection.LoadAsync(http, kind, input, 320, default);
            Require(result is { Kind: NeteaseKind.Album, Id: "42", Name: "专辑", Missing: 1, Tracks.Length: 2 }, input);
            var track = result.Tracks[0];
            Require(track.Title == "第二首" && track.Detail == "甲 / 乙 · 专辑" && result.Tracks[1].Detail == "另一张", "album order and artists");
            var stored = new Track(OnlineSource.BuiltInId, "222", "第二首", "甲 / 乙 · 专辑",
                new OnlineSong("netease", 320, "222") { PicId = "109951167778492613" });
            Require(track != stored && track.ForStorage() == stored && track.Online?.DirectUrl == null &&
                track.LyricKey == stored.LyricKey && result.Tracks[1].Online?.PicId == stored.Online!.PicId,
                "temporary artwork, no media URL and reusable cache identity");
        }
        Require(handler.Calls.Count == 6 && handler.Calls.All(x => x == "/api/album/42"), "only canonical album metadata");
    }

    private static async Task Playlist()
    {
        var order = Enumerable.Range(1, 205).Reverse().Concat([0, 42]).ToArray();
        var playlist = JsonSerializer.Serialize(new
        {
            code = 200,
            playlist = new
            {
                id = 12, name = "测试歌单", privacy = 0, trackCount = order.Length + 3,
                trackIds = order.Select(id => new { id }),
                tracks = new object[]
                {
                    new { id = 999, name = "未列出" }, new { id = 42, name = "  " },
                    new { id = 205, name = "首曲", ar = new[] { new { name = "甲" } }, al = new { name = "乙", pic_str = "567" } },
                },
            },
        });
        var requests = new List<int>();
        var handler = new Handler(uri =>
        {
            if (uri.AbsolutePath == "/api/v6/playlist/detail") return playlist;
            Require(uri.AbsolutePath == "/api/song/detail" && uri.Query.StartsWith("?ids="), "only metadata");
            var ids = JsonSerializer.Deserialize<int[]>(Uri.UnescapeDataString(uri.Query[5..]))!;
            Require(ids.Length is > 0 and <= 100, "bounded batches");
            requests.AddRange(ids);
            return JsonSerializer.Serialize(new { code = 200, songs = ids.Reverse().Where(id => id != 77).Select(id => new { id, name = "歌" + id }) });
        });
        using var http = new MusicHttp(handler);
        var result = await NeteaseCollection.LoadAsync(http, NeteaseKind.Album,
            "分享歌单 https://music.163.com/#/playlist?id=12&userid=345 (来自网易云音乐)", 128, default);
        Require(handler.Calls.Count == 4 && handler.Calls[0] == "/api/v6/playlist/detail?id=12&n=100&s=0" &&
            requests.Order().SequenceEqual(Enumerable.Range(1, 204)), "public IDs only, one request per missing ID");
        Require(result is { Kind: NeteaseKind.Playlist, Id: "12", Name: "测试歌单", Missing: 5 } &&
            result.Tracks.Select(t => t.Id).SequenceEqual(order.Where(id => id is not (0 or 77)).Select(id => id.ToString())),
            "reordered responses, repeated entries and absent IDs");
        Require(result.Tracks[0].Detail == "甲 · 乙" && result.Tracks[0].Online is { PicId: "567", Bitrate: 128 } &&
            result.Tracks[^1].Title == "歌42", "both metadata formats");

        var partial = new Handler(_ => """{"code":200,"playlist":{"name":"少量公开","trackCount":8,"tracks":[{"id":1,"name":"歌"}]}}""");
        using var limited = new MusicHttp(partial);
        foreach (var input in new[] { "12", "https://music.163.com/playlist/12/?userid=1", "https://y.music.163.com/m/playlist?id=12" })
        {
            var item = await NeteaseCollection.LoadAsync(limited, NeteaseKind.Playlist, input, 128, default);
            Require(item.Missing == 7 && item.Tracks.Single().Id == "1", "no guessing undisclosed IDs");
        }
        Require(partial.Calls.Count == 3, "no extra requests for missing IDs without metadata");
    }

    private static async Task Rejections()
    {
        var handler = new Handler(_ => "{}");
        using var http = new MusicHttp(handler);
        foreach (var input in new[]
        {
            "", "0", "-1", "１２", "9223372036854775808", "歌单 42", "https://163cn.tv/abc",
            "https://evil.music.163.com/album?id=42", "https://music.163.com.example.org/album?id=42",
            "https://evil.example@music.163.com/playlist?id=42", "https://music.163.com@evil.example/album?id=42",
            "https://evil.example/?url=https://music.163.com/album?id=42", "https://music.163.com:8443/album?id=42",
            "file://music.163.com/album?id=42", "https://music.163.com/song?id=42", "https://music.163.com/album?id=1&id=2",
            "https://music.163.com/album?id=42%26user", "https://music.163.com/album?id=42x", "https://music.163.com/playlist/12/../33",
            "https://music.163.com/playlist?id=12 https://music.163.com/album?id=42",
        })
            await Throws<ArgumentException>(() => NeteaseCollection.LoadAsync(http, NeteaseKind.Playlist, input, 128, default));
        Require(handler.Calls.Count == 0, "invalid input must not reach the network");

        foreach (var body in new[]
        {
            "not JSON", """{"code":403,"message":"secret"}""", """{"code":200,"playlist":{"trackIds":[]}}""",
            """{"code":200,"playlist":{"id":13,"trackIds":[42]}}""", """{"code":200,"playlist":{"privacy":10,"trackIds":[42]}}""",
            """{"code":200,"playlist":{"trackCount":5001,"trackIds":[42]}}""",
        })
        {
            var invalid = new Handler(_ => body);
            using var client = new MusicHttp(invalid);
            await Throws<InvalidDataException>(() => NeteaseCollection.LoadAsync(client, NeteaseKind.Playlist, "12", 128, default));
            Require(invalid.Calls.Count == 1, "no follow-up for unavailable or oversized lists");
        }
    }

    private static async Task Cancellation()
    {
        using var cancel = new CancellationTokenSource();
        var handler = new Handler(uri =>
        {
            if (uri.AbsolutePath == "/api/v6/playlist/detail")
                return JsonSerializer.Serialize(new { code = 200, playlist = new { trackIds = Enumerable.Range(1, 201) } });
            cancel.Cancel();
            return """{"code":200,"songs":[]}""";
        });
        using var http = new MusicHttp(handler);
        Task Load() => NeteaseCollection.LoadAsync(http, NeteaseKind.Playlist, "12", 128, cancel.Token);
        await Throws<OperationCanceledException>(Load);
        await Throws<OperationCanceledException>(Load);
        Require(handler.Calls.Count == 2, "stop on cancellation and skip pre-cancelled requests");
    }

    private static async Task Throws<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new Exception($"NetEase collection failed: {detail}");
    }

    private sealed class Handler(Func<Uri, string> respond) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Calls.Add(uri.PathAndQuery);
            Require(request.Method == HttpMethod.Get && uri.GetLeftPart(UriPartial.Authority) == "https://music.163.com" &&
                uri.Fragment.Length == 0 && cancellationToken.CanBeCanceled, "GET to fixed HTTPS API with cancellation");
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(respond(uri)) });
        }
    }
}

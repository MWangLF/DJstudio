using System.Net;
using DJstudio.Core.Audio;
using DJstudio.Core.Sources;

internal static class MusicCacheTests
{
    public static async Task Check(string temp)
    {
        var folder = Path.Combine(temp, "cache");
        var audio = await File.ReadAllBytesAsync(Path.Combine(temp, "B.mp3"));
        var handler = new Server(audio);
        using var http = new MusicHttp(handler);
        var source = new OnlineSource { Name = "mock", Endpoint = "https://music.example/api" };
        var registry = new TrackSources([]);
        registry.ConfigureOnline(http, [source]);
        using var cache = registry.Cache;
        Track Song(string id, int quality = 128) => new(source.Id, id, "Song " + id, "", new OnlineSong("test", quality, id));
        async Task Play(Track track)
        {
            var length = await registry.DecodeAsync(track, stream =>
            {
                using var decoded = AudioDecoder.Open(stream, 2, 48000, default);
                return Task.FromResult(decoded.Read(new float[2048], 0, 2048));
            }, default);
            Require(length > 0, "cached MP3 decodes");
        }
        async Task PlayWithLyrics(string id)
        {
            await Play(Song(id));
            Require(await registry.GetLyricsAsync(Song(id), default) == "[00:01]" + id, "lyrics match recording");
        }

        await cache.ConfigureAsync(folder, 2);
        var root = Directory.GetDirectories(folder).Single();
        var personal = Path.Combine(root, "unrelated.lrc");
        await File.WriteAllTextAsync(personal, "untouched");
        await PlayWithLyrics("A");
        Require(handler.Audio == 1 && handler.Lyrics == 1, "one request per file including prefetch");
        await PlayWithLyrics("B");
        await PlayWithLyrics("A");
        Require(handler.Audio == 2 && handler.Resolves == 2 && handler.Lyrics == 2, "hit before resolve and lyrics API");
        await PlayWithLyrics("C");
        Require(cache.Recent.Select(x => x.Track.Id).SequenceEqual(["C", "A"]), "LRU order A B A C");
        Require(Directory.GetFiles(root, "*.dja").Length == 2 && Directory.GetFiles(root, "*.djmeta").Length == 2, "evict complete pair");
        await cache.ConfigureAsync(folder, 1);
        Require(cache.Recent.Single() is { Track.Id: "C", HasLyrics: true }, "reduce limit and restore index");
        var restarted = new TrackSources([]);
        restarted.ConfigureOnline(http, [source]);
        using (restarted.Cache)
        {
            var init = restarted.Cache.ConfigureAsync(folder, 1);
            var count = await restarted.DecodeAsync(Song("C"), stream => Task.FromResult(stream.Length), default);
            await init;
            Require(count == audio.Length && await restarted.GetLyricsAsync(Song("C"), default) == "[00:01]C" &&
                handler.Audio == 3 && handler.Resolves == 3 && handler.Lyrics == 3, "restart with no network");
        }
        var file = Directory.GetFiles(root, "*.dja").Single();
        var broken = audio.ToArray();
        broken[^1] ^= 0x55;
        await File.WriteAllBytesAsync(file, broken);
        await PlayWithLyrics("C");
        Require(handler.Audio == 4 && File.ReadAllBytes(file).SequenceEqual(audio), "checksum recovery");
        await Play(Song("C", 320));
        Require(handler.Audio == 5 && handler.Lyrics == 3 && cache.Recent.Single().Track.Online!.Bitrate == 320, "quality switch uses one slot");
        await Play(Song("C", 320));
        Require(handler.Audio == 5, "quality cache hit");
        try
        {
            await registry.DecodeAsync<int>(Song("bad"), _ => throw new InvalidDataException("bad decode"), default);
            throw new Exception("invalid decode accepted");
        }
        catch (InvalidDataException) { }
        Require(cache.Recent.Single().Track.Id == "C", "failed playback cannot evict good audio");
        cache.SetManualLyrics([Song("manual").LyricKey]);
        await Play(Song("manual"));
        Require(handler.Lyrics == 3 && !cache.Recent.Single().HasLyrics, "manual binding stays local");
        await Play(Song("slow"));
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await PlayWithLyrics("new");
        handler.Resume.SetResult();
        await handler.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(cache.Recent.Single().Track.Id == "new" && await registry.GetLyricsAsync(Song("new"), default) == "[00:01]new", "late lyric cannot resurrect old song");
        Require(await File.ReadAllTextAsync(personal) == "untouched" && !Directory.EnumerateFiles(root, "*.tmp").Any(), "preserve user files and remove temp files");
        var previous = handler.Audio;
        await cache.ConfigureAsync(folder, 0);
        await Play(Song("new"));
        Require(handler.Audio == previous + 1 && cache.Recent.Count == 0 && File.Exists(personal), "disable without deleting");
        await cache.ConfigureAsync(personal, 5);
        await Play(Song("new"));
        Require(handler.Audio == previous + 2 && File.ReadAllText(personal) == "untouched", "unwritable cache falls back to network");
        Console.WriteLine("PASS: paired music cache, LRU, offline restart, quality, corruption, lyrics and fallback");
    }

    private sealed class Server(byte[] audio) : HttpMessageHandler
    {
        public int Resolves, Audio, Lyrics;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "cdn.example")
            {
                Interlocked.Increment(ref Audio);
                return new() { Content = new ByteArrayContent(audio) };
            }
            if (uri.Query.Contains("types=url"))
            {
                Interlocked.Increment(ref Resolves);
                return new() { Content = new StringContent("{\"url\":\"https://cdn.example/music.mp3\"}") };
            }
            Interlocked.Increment(ref Lyrics);
            var id = uri.Query.Split("&id=")[1];
            if (id == "slow")
            {
                Started.TrySetResult();
                await Resume.Task.WaitAsync(token);
                Completed.TrySetResult();
            }
            return new(HttpStatusCode.OK) { Content = new StringContent($"{{\"lyric\":\"[00:01]{id}\"}}") };
        }
    }

    private static void Require(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException("Music cache: " + reason);
    }
}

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
        Track Song(string id, int quality = 128) => new(source.Id, id, "Song " + id, "", new OnlineSong("test", quality, id) { PicId = "cover-" + id });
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

        var provider = registry.Online(source.Id);
        var storage = Path.Combine(folder, "DJstudio");
        var root = Path.Combine(storage, "Cache");
        var gd = Path.Combine(storage, "Downloads", "GD音乐台");
        var other = Path.Combine(storage, "Downloads", "其他音源");
        Require(MusicStorage.Root("") == "" && MusicStorage.CacheDirectory(" ") == "" &&
            MusicStorage.DownloadDirectory("", true) == "" && MusicStorage.DownloadDirectory(" ", false) == "", "no selection");
        Require(MusicStorage.Root(folder) == storage && MusicStorage.Root(storage + Path.DirectorySeparatorChar) == storage &&
            MusicStorage.CacheDirectory(storage) == root && MusicStorage.DownloadDirectory(folder, true) == gd &&
            MusicStorage.DownloadDirectory(storage, false) == other, "storage layout and explicit DJstudio folder");
        await cache.ConfigureAsync(folder, 0);
        MusicStorage.EnsureDirectory(folder, true);
        MusicStorage.EnsureDirectory(storage, false);
        Require(Directory.Exists(gd) && Directory.Exists(other) && !Directory.Exists(root), "download without cache");
        var download = Path.Combine(gd, "B.mp3");
        await File.WriteAllBytesAsync(download, audio);
        RejectDownload(Path.GetRelativePath(temp, folder));
        await cache.ConfigureAsync(folder, 2);
        Require(Directory.Exists(root) && !Directory.Exists(Path.Combine(folder, "DJstudio-cache-v1")), "new cache path");
        var personal = Path.Combine(root, "unrelated.lrc");
        await File.WriteAllTextAsync(personal, "untouched");
        await PlayWithLyrics("A");
        Require(handler.Audio == 1 && handler.Lyrics == 1, "one request per file including prefetch");
        await PlayWithLyrics("B");
        await PlayWithLyrics("A");
        Require(handler.Audio == 2 && handler.Resolves == 2 && handler.Lyrics == 2, "hit before resolve and lyrics API");
        Require(handler.Pictures == 0, "decoding and lyrics do not fetch artwork");
        var covers = await Task.WhenAll(registry.GetOnlineCoverAsync(Song("B"), default), registry.GetOnlineCoverAsync(Song("B"), default));
        Require(covers.All(c => c.AsSpan().SequenceEqual(MusicHttpTests.Cover)) && handler.Pictures == 1 && handler.Images == 1,
            "concurrent cover requests share a download");
        var changed = new OnlineProvider(source with { Endpoint = "https://other.example/api" }, http);
        Require(await cache.TryOpenCachedAsync(provider, Song("B", 320), default) == null &&
            await cache.TryOpenCachedAsync(changed, Song("B"), default) == null &&
            await cache.TryOpenCachedAsync(provider, Song("missing"), default) == null &&
            await cache.TryOpenCachedAsync(provider, new Track("local", "B", "", ""), default) == null,
            "cache-only lookup checks provider fingerprint, bitrate and track");
        await using (var hit = await cache.TryOpenCachedAsync(provider, Song("B"), default))
        {
            using var copy = new MemoryStream();
            await hit!.CopyToAsync(copy);
            Require(copy.ToArray().SequenceEqual(audio) && handler.Audio == 2 && handler.Resolves == 2, "verified audio without network");
        }
        await PlayWithLyrics("C");
        Require(!Directory.EnumerateFiles(root, "*.djcover").Any() && (await File.ReadAllBytesAsync(download)).SequenceEqual(audio),
            "cache-only lookup preserves LRU and eviction keeps downloads");
        Require((await registry.GetOnlineCoverAsync(Song("C"), default)).AsSpan().SequenceEqual(MusicHttpTests.Cover), "new cover cached");
        Require(cache.Recent.Select(x => x.Track.Id).SequenceEqual(["C", "A"]), "LRU order A B A C");
        var audioBeforeTouch = handler.Audio;
        var resolvesBeforeTouch = handler.Resolves;
        await registry.TouchCachedAsync(Song("A"), default);
        Require(cache.Recent.Select(x => x.Track.Id).SequenceEqual(["A", "C"]) &&
            handler.Audio == audioBeforeTouch && handler.Resolves == resolvesBeforeTouch,
            "TouchCachedAsync promotes cached song without network");
        await registry.TouchCachedAsync(Song("A", 320), default);
        await registry.TouchCachedAsync(Song("missing"), default);
        await registry.TouchCachedAsync(new Track("local", "A", "", ""), default);
        Require(cache.Recent.Select(x => x.Track.Id).SequenceEqual(["A", "C"]) &&
            handler.Audio == audioBeforeTouch && handler.Resolves == resolvesBeforeTouch,
            "TouchCachedAsync ignores bitrate mismatch, missing and local tracks");
        await registry.TouchCachedAsync(Song("C"), default);
        Require(cache.Recent.Select(x => x.Track.Id).SequenceEqual(["C", "A"]), "TouchCachedAsync restores C to front");
        Require(Directory.GetFiles(root, "*.dja").Length == 2 && Directory.GetFiles(root, "*.djmeta").Length == 2, "evict complete pair");
        await cache.ConfigureAsync(storage, 1);
        Require(cache.Recent.Single() is { Track.Id: "C", HasLyrics: true }, "reduce limit and restore index from DJstudio folder");
        var restarted = new TrackSources([]);
        restarted.ConfigureOnline(http, [source]);
        using (restarted.Cache)
        {
            var init = restarted.Cache.ConfigureAsync(folder, 1);
            var count = await restarted.DecodeAsync(Song("C"), stream => Task.FromResult(stream.Length), default);
            await init;
            var restored = await restarted.GetOnlineCoverAsync(restarted.Cache.Recent.Single().Track, default);
            Require(restored.AsSpan().SequenceEqual(MusicHttpTests.Cover) && handler.Pictures == 2 && handler.Images == 2 &&
                !File.ReadAllText(Directory.GetFiles(root, "*.djmeta").Single()).Contains("signed"), "offline cover restart, no signed URL");
            Require(count == audio.Length && await restarted.GetLyricsAsync(Song("C"), default) == "[00:01]C" &&
                handler.Audio == 3 && handler.Resolves == 3 && handler.Lyrics == 3, "restart with no network");
        }
        var file = Directory.GetFiles(root, "*.dja").Single();
        var broken = audio.ToArray();
        broken[^1] ^= 0x55;
        await File.WriteAllBytesAsync(file, broken);
        Require(await cache.TryOpenCachedAsync(provider, Song("C"), default) == null && handler.Audio == 3 &&
            (await File.ReadAllBytesAsync(file)).SequenceEqual(broken), "cache-only read rejects corruption without repair");
        await PlayWithLyrics("C");
        Require(handler.Audio == 4 && File.ReadAllBytes(file).SequenceEqual(audio), "checksum recovery");
        await Play(Song("C", 320));
        Require(handler.Audio == 5 && handler.Lyrics == 3 && cache.Recent.Single().Track.Online!.Bitrate == 320, "quality switch uses one slot");
        await Play(Song("C", 320));
        Require(handler.Audio == 5, "quality cache hit");
        Require((await registry.GetOnlineCoverAsync(Song("C", 320), default)).AsSpan().SequenceEqual(MusicHttpTests.Cover) &&
            handler.Images == 2, "cover survives quality changes");
        await File.WriteAllBytesAsync(Directory.GetFiles(root, "*.djcover").Single(), [0]);
        Require((await registry.GetOnlineCoverAsync(Song("C", 320), default)).AsSpan().SequenceEqual(MusicHttpTests.Cover) &&
            handler.Images == 3 && handler.Audio == 5, "invalid cover repaired without reloading audio");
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
        Require(await cache.TryOpenCachedAsync(provider, Song("new"), default) == null, "disabled cache cannot be reused");
        await Play(Song("new"));
        Require(handler.Audio == previous + 1 && cache.Recent.Count == 0 && File.Exists(personal) && File.Exists(download) &&
            Directory.GetFiles(root, "*.dja").Length == 1, "disable without deleting");
        await cache.ConfigureAsync(personal, 5);
        await Play(Song("new"));
        Require(handler.Audio == previous + 2 && File.ReadAllText(personal) == "untouched", "unwritable cache falls back to network");
        await LegacyCache(temp);
        await LinkedDirectories(temp);
        Console.WriteLine("PASS: music storage, download isolation, verified reads, LRU, v1 migration, lyrics, covers and fallback");
    }

    private static void RejectDownload(string folder)
    {
        try { MusicStorage.EnsureDirectory(folder, true); }
        catch (IOException) { return; }
        throw new InvalidOperationException("Unsafe download folder accepted");
    }

    private static async Task LinkedDirectories(string temp)
    {
        var folder = Directory.CreateDirectory(Path.Combine(temp, "linked")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(folder, "outside")).FullName;
        var root = MusicStorage.Root(folder);
        var cachePath = MusicStorage.CacheDirectory(folder);
        var legacy = Path.Combine(folder, "DJstudio-cache-v1");
        using var cache = new MusicCache();
        foreach (var path in new[] { root, Path.Combine(root, "Downloads"), MusicStorage.DownloadDirectory(folder, true), cachePath, legacy })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (OperatingSystem.IsWindows())
            {
                // Junctions exercise reparse-point checks without the Create Symbolic Links privilege.
                using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c mklink /J link outside")
                    { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true })!;
                await junction.WaitForExitAsync();
                Require(junction.ExitCode == 0, "create test junction");
                Directory.Move(Path.Combine(folder, "link"), path);
            }
            else Directory.CreateSymbolicLink(path, outside);
            try
            {
                if (path != cachePath && path != legacy) RejectDownload(folder);
                if (path == root || path == cachePath || path == legacy)
                {
                    await cache.ConfigureAsync(folder, 1);
                    Require(path == legacy ? Directory.Exists(cachePath) : cache.Status.Contains("失败"),
                        "cache rejects linked directories and skips linked legacy roots");
                }
                Require(!Directory.EnumerateFileSystemEntries(outside).Any() && new DirectoryInfo(path).LinkTarget != null,
                    "never create through or move a linked directory");
            }
            finally { Directory.Delete(path); }
        }
    }

    private static async Task LegacyCache(string temp)
    {
        var folder = Path.Combine(temp, "legacy");
        var root = Directory.CreateDirectory(Path.Combine(folder, "DJstudio-cache-v1")).FullName;
        var song = new Track("gd", "7", "Legacy", "", new OnlineSong("netease", 128, "7"));
        var path = Path.Combine(root, song.LyricKey["online:".Length..]);
        byte[] picture = [0, .. "image/png"u8, 0, 3, 0, .. MusicHttpTests.Cover];
        byte[] tag = [.. "APIC"u8, 0, 0, 0, (byte)picture.Length, 0, 0, .. picture];
        byte[] mp3 = [.. "ID3"u8, 3, 0, 0, 0, 0, 0, (byte)tag.Length, .. tag, 0xff, 0xfb, 0x90, 0, .. new byte[413]];
        await File.WriteAllBytesAsync(path + ".dja", mp3);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(mp3));
        // Literal pre-cover metadata, including the old built-in provider's SHA-256 fingerprint.
        await File.WriteAllTextAsync(path + ".djmeta", $$"""
            {"Format":"DJstudio-cache-v1","Track":{"SourceId":"gd","Id":"7","Title":"Legacy","Detail":"",
             "Online":{"Platform":"netease","Bitrate":128,"LyricId":"7","DirectUrl":null} },
             "Provider":"911E2A410F0D1CBDA07B35075C22F3600DB9068386A8BC4D764A630C84E81B65",
             "Hash":"{{hash}}","Played":1,"Lyrics":"[00:01]Legacy"}
            """);
        var handler = new Server(mp3);
        using var http = new MusicHttp(handler);
        var registry = new TrackSources([]);
        registry.ConfigureOnline(http, []);
        using var cache = registry.Cache;
        var metadata = await File.ReadAllBytesAsync(path + ".djmeta");
        await cache.ConfigureAsync(folder, 0);
        Require(Directory.Exists(root) && !Directory.Exists(MusicStorage.CacheDirectory(folder)), "disabled cache skips migration");
        MusicStorage.EnsureDirectory(folder, true);
        var init = cache.ConfigureAsync(folder, 1);
        await using (var hit = await cache.TryOpenCachedAsync(registry.Online("gd"), song, default))
            Require(hit?.Length == mp3.Length, "cache-only lookup waits for migration");
        await init;
        var migrated = Path.Combine(MusicStorage.CacheDirectory(folder), Path.GetFileName(path));
        Require(!Directory.Exists(root) && (await File.ReadAllBytesAsync(migrated + ".djmeta")).SequenceEqual(metadata) &&
            Directory.Exists(MusicStorage.DownloadDirectory(folder, true)), "move intact v1 index without rewriting fingerprint or LRU");
        var fromSearch = song with { Online = song.Online! with { PicId = "fresh" } };
        Require((await registry.GetOnlineCoverAsync(fromSearch, default)).AsSpan().SequenceEqual(MusicHttpTests.Cover), "embedded before online lookup");
        Require(await registry.DecodeAsync(song, s => Task.FromResult(s.Length), default) == mp3.Length &&
            await registry.GetLyricsAsync(song, default) == "[00:01]Legacy" && handler.Pictures + handler.Resolves + handler.Lyrics + handler.Audio == 0,
            "v1 audio, lyrics and embedded cover work with no network");

        foreach (var scenario in new[] { "mixed", "orphan", "corrupt", "existing" })
        {
            var parent = Path.Combine(temp, scenario);
            var old = Directory.CreateDirectory(Path.Combine(parent, "DJstudio-cache-v1")).FullName;
            var pair = Path.Combine(old, Path.GetFileName(path));
            var target = MusicStorage.CacheDirectory(parent);
            var targetAudio = Path.Combine(target, Path.GetFileName(pair) + ".dja");
            await File.WriteAllBytesAsync(pair + ".djmeta", metadata);
            await File.WriteAllBytesAsync(pair + ".dja", scenario == "corrupt" ? [1] : mp3);
            if (scenario == "mixed") await File.WriteAllTextAsync(Path.Combine(old, "personal.txt"), "keep");
            if (scenario == "orphan") await File.WriteAllBytesAsync(pair + ".djcover", MusicHttpTests.Cover);
            if (scenario == "existing")
            {
                Directory.CreateDirectory(target);
                await File.WriteAllTextAsync(targetAudio, "keep");
            }
            await cache.ConfigureAsync(parent, 1);
            Require(cache.Recent.Count == 0 && File.Exists(pair + ".djmeta") && File.Exists(pair + ".dja") &&
                (scenario == "existing" ? File.ReadAllText(targetAudio) == "keep" : !Directory.EnumerateFileSystemEntries(target).Any()),
                "leave unverified or conflicting v1 cache intact: " + scenario);
            if (scenario == "mixed")
            {
                var personal = Path.Combine(old, "personal.txt");
                Require(File.ReadAllText(personal) == "keep", "unrelated legacy file preserved");
                File.Move(personal, Path.Combine(parent, "personal.txt"));
                await cache.ConfigureAsync(parent, 1);
                Require(cache.Recent.Count == 0 && File.Exists(pair + ".dja"), "empty cache cannot resurrect older entries");
            }
        }
    }

    private sealed class Server(byte[] audio) : HttpMessageHandler
    {
        public int Resolves, Audio, Lyrics, Pictures, Images;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Query.Contains("types=pic"))
            {
                Interlocked.Increment(ref Pictures);
                return new() { Content = new StringContent("""{"url":"https://cdn.example/art?signed=secret"}""") };
            }
            if (uri.AbsolutePath == "/art")
            {
                Interlocked.Increment(ref Images);
                return new() { Content = new ByteArrayContent(MusicHttpTests.Cover) };
            }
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

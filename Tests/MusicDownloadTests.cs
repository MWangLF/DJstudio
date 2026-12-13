using System.Net;
using System.Text;
using DJstudio.Core.Sources;

internal static class MusicDownloadTests
{
    private static readonly byte[] Mp3 = [0xff, 0xfb, 0x90, 0, .. new byte[413]];
    private const string Lyrics = "[00:01.23]测试歌词";

    public static async Task Check(string temp)
    {
        var folder = Path.Combine(temp, "downloads");
        var server = new Server();
        using var http = new MusicHttp(server);
        var source = new OnlineSource
        {
            Name = "mock", GdCompatible = false, SearchUrl = "https://mock.example/search?q={query}",
            LyricsUrl = "https://mock.example/lyrics/{id}", LyricsPath = "", CoverPath = "picture",
        };
        var sources = new TrackSources([]);
        sources.ConfigureOnline(http, [source]);
        using var cache = sources.Cache;
        await cache.ConfigureAsync(folder, 1);
        var song = (await sources.Online(source.Id).SearchAsync("demo", default)).Single();
        Task<string> Save(Track track, CancellationToken token = default) => MusicDownload.SaveAsync(sources, track, folder, token);
        var path = await Save(song);
        var lrc = Path.ChangeExtension(path, ".lrc");
        var png = Path.ChangeExtension(path, ".png");
        Require(Path.IsPathFullyQualified(path) && Path.GetDirectoryName(path) == MusicStorage.DownloadDirectory(folder, false) &&
            Path.GetFileName(path).StartsWith("歌手 - 曲名 [128-") && path.EndsWith(".mp3") && File.ReadAllBytes(path).SequenceEqual(Mp3),
            "absolute custom-source path and original bytes despite misleading URL");
        Require(File.ReadAllText(lrc) == Lyrics && File.ReadAllBytes(png).SequenceEqual(MusicHttpTests.Cover) &&
            cache.Recent.Count == 0, "matching sidecars without creating a playback cache entry");
        var local = new LocalTrackSource();
        Require(local.ImportFile(path).Title == "歌手 - 曲名", "hide generated suffix only in the library");
        var personal = Path.Combine(folder, "My song [128-ABCDEF].mp3");
        File.WriteAllBytes(personal, Mp3);
        Require(local.ImportFile(personal).Title == "My song [128-ABCDEF]", "keep ordinary brackets");

        var calls = server.Calls;
        await CheckReuse(folder, song, path);
        Require(server.Calls == calls && cache.Recent.Count == 0, "offline download lookup has no provider or cache effects");
        await Expect<IOException>(() => Save(song));
        Require(server.Calls == calls, "repeat refused before requesting audio");
        File.Delete(path);
        File.WriteAllText(lrc, "personal lyrics");
        File.WriteAllText(png, "personal art");
        server.OnRequest = _ => File.WriteAllText(path, "personal audio");
        await Expect<IOException>(() => Save(song));
        Require(File.ReadAllText(path) == "personal audio" && !Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp").Any(),
            "late destination conflict preserves the user's file and cleans staging");
        server.OnRequest = null;
        File.Delete(path);
        Require(await Save(song) == path && File.ReadAllText(lrc) == "personal lyrics" && File.ReadAllText(png) == "personal art",
            "stable naming and existing sidecars preserved");

        await sources.DecodeAsync(song, s => Task.FromResult(s.Length), default);
        await sources.GetLyricsAsync(song, default);
        await sources.GetOnlineCoverAsync(song, default);
        calls = server.Calls;
        var cached = await MusicDownload.SaveAsync(sources, song.ForStorage(), Path.Combine(folder, "offline"), default);
        Require(server.Calls == calls && File.ReadAllBytes(cached).SequenceEqual(Mp3) &&
            File.ReadAllText(Path.ChangeExtension(cached, ".lrc")) == Lyrics && File.Exists(Path.ChangeExtension(cached, ".png")),
            "cache hit works after temporary links are removed");
        var requests = server.AudioCalls;
        var high = song with { Online = song.Online! with { Bitrate = 320 } };
        var another = song with { Id = "another" };
        var quality = await Save(high);
        var other = await Save(another);
        Require(MusicDownload.FindExisting(high, folder) == quality && MusicDownload.FindExisting(another, folder) == other &&
            MusicDownload.FindExisting(song, folder) == path, "same display title resolves by quality and recording");
        Require(quality != path && other != path && quality != other && server.AudioCalls == requests + 2 &&
            cache.Recent.Single().Track == song.ForStorage(), "quality and ID separation without eviction");

        var unsafeSong = song with { Id = "../never-log-this", Detail = "CON.txt · 专辑", Title = "../\\:*?\"<>|\r\n" + new string('歌', 500) };
        var safe = await Save(unsafeSong);
        Require(Path.GetDirectoryName(safe) == Path.GetDirectoryName(path) && Path.GetFileName(safe).StartsWith("_CON.txt - ") &&
            Path.GetFileName(safe).IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && Encoding.UTF8.GetByteCount(Path.GetFileName(safe)) < 256,
            "reserved device, traversal, control characters and length");

        var gd = new Track(OnlineSource.BuiltInId, "7", "Demo", "", new OnlineSong("mock", 128, "7"));
        var builtIn = await Save(gd);
        Require(Path.GetDirectoryName(builtIn) == MusicStorage.DownloadDirectory(folder, true) &&
            MusicDownload.FindExisting(gd, folder) == builtIn, "built-in download and reuse directory");
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests })
        {
            server.Refusal = status;
            calls = server.Calls;
            var denied = gd with { Id = "8", Online = new OnlineSong("netease", 128, "8") };
            await Expect<InvalidOperationException>(() => Save(denied));
            Require(server.Calls == calls + 1 && Directory.GetFiles(Path.GetDirectoryName(builtIn)!).Single() == builtIn,
                "no retry, fallback or output on HTTP " + (int)status);
        }
        server.Refusal = null;
        await Expect<InvalidOperationException>(() => Save(song with { Online = null }));
        await Expect<InvalidOperationException>(() => Save(song with { SourceId = "removed" }));

        server.Lrc = "not timed";
        server.Image = Convert.FromHexString("FFD8FFC0000B080001000101011100FFDA0008010100003F000000FFD9");
        var jpeg = await Save(song with { Id = "jpeg" });
        Require(File.ReadAllBytes(Path.ChangeExtension(jpeg, ".jpg")).SequenceEqual(server.Image) &&
            !File.Exists(Path.ChangeExtension(jpeg, ".lrc")), "JPEG independent of malformed lyrics");
        byte[] picture = [0, .. "image/png"u8, 0, 3, 0, .. MusicHttpTests.Cover];
        byte[] tag = [.. "APIC"u8, 0, 0, 0, (byte)picture.Length, 0, 0, .. picture];
        server.Audio = [.. "ID3"u8, 3, 0, 0, 0, 0, 0, (byte)tag.Length, .. tag, .. Mp3];
        var images = server.ImageCalls;
        var embedded = await Save(song with { Id = "embedded" });
        Require(server.ImageCalls == images && !File.Exists(Path.ChangeExtension(embedded, ".png")) &&
            !File.Exists(Path.ChangeExtension(embedded, ".jpg")), "no duplicate artwork for ID3");

        server.Image = [];
        server.Lrc = Lyrics;
        foreach (var (extension, data) in Formats())
        {
            server.Audio = data;
            var recording = song with { Id = extension };
            var file = await Save(recording);
            Require(MusicDownload.FindExisting(recording, folder) == file &&
                file.EndsWith(extension) && File.ReadAllBytes(file).SequenceEqual(data) &&
                File.ReadAllText(Path.ChangeExtension(file, ".lrc")) == Lyrics, "original format and optional image failure " + extension);
        }
        server.Audio = "error page"u8.ToArray();
        await Expect<InvalidOperationException>(() => Save(song with { Id = "bad" }));
        server.Audio = Mp3;
        var current = song with { Id = "cancel", Title = "取消" };
        using (var before = new CancellationTokenSource())
        {
            server.Pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = Save(current, before.Token);
            await server.Pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Expect<InvalidOperationException>(() => Save(current).WaitAsync(TimeSpan.FromSeconds(5)));
            before.Cancel();
            await Expect<OperationCanceledException>(() => pending);
            server.Pending = null;
            Require(!Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*取消*").Any(), "cancel before commit");
        }
        using (var after = new CancellationTokenSource())
        {
            server.OnRequest = uri => { if (uri.AbsolutePath.StartsWith("/lyrics/")) after.Cancel(); };
            var committed = await Save(current, after.Token);
            Require(after.IsCancellationRequested && File.ReadAllBytes(committed).SequenceEqual(Mp3) &&
                !File.Exists(Path.ChangeExtension(committed, ".lrc")), "cancel after commit returns audio path");
        }
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            Require(!file.EndsWith(".tmp") && !file.Contains("never-log-this") && !Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains("never-log-this"),
                "no staging residue or signed URLs");
        Console.WriteLine("PASS: single-song download, offline reuse, link and format checks, sidecars, cache, conflicts and cancellation");
    }

    private static async Task CheckReuse(string folder, Track song, string path)
    {
        var stored = song.ForStorage() with { Title = "新版曲名", Detail = "新版歌手" };
        Require(MusicDownload.FindExisting(stored, MusicStorage.Root(folder)) == path,
            "renamed metadata, stripped temporary URLs and directly selected DJstudio root");
        foreach (var wrong in new[]
        {
            song with { Online = null }, song with { Id = "" }, song with { Id = "different" },
            song with { SourceId = "other" }, song with { Online = song.Online! with { Platform = "other" } },
            song with { Online = song.Online! with { Bitrate = 320 } },
        }) Require(MusicDownload.FindExisting(wrong, folder) == null, "no cross-recording or quality fallback");
        await Expect<OperationCanceledException>(() => Task.FromResult(MusicDownload.FindExisting(song, folder, new(true))));
        foreach (var invalid in new[] { "relative", @"\\server\share", @"\\?\C:\music" })
            await Expect<IOException>(() => Task.FromResult(MusicDownload.FindExisting(song, invalid)));

        var probe = Path.Combine(folder, "probe");
        string? Find() => MusicDownload.FindExisting(song, probe);
        Require(Find() == null && !Directory.Exists(probe), "a lookup creates no storage before confirmation");
        MusicStorage.EnsureDirectory(probe, false);
        MusicStorage.EnsureDirectory(probe, true);
        var directory = MusicStorage.DownloadDirectory(probe, false);
        var name = Path.GetFileName(path);
        var candidate = Path.Combine(directory, name);
        File.Copy(path, Path.Combine(MusicStorage.DownloadDirectory(probe, true), name));
        File.Copy(path, Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "nested")).FullName, name));
        File.Copy(path, Path.ChangeExtension(candidate, ".txt"));
        File.Copy(path, Path.ChangeExtension(candidate, ".wav"));
        File.Copy(path, Path.Combine(directory, name.Replace("]", "] extra")));
        Require(Find() == null, "only direct files in the source directory with exact suffix and matching audio format");
        foreach (var invalid in new byte[][] { [], "<html>not audio</html>"u8.ToArray(), Mp3[..40], "ID3\x03\0\0\0\0\0\x7f"u8.ToArray() })
        {
            File.WriteAllBytes(candidate, invalid);
            Require(Find() == null, "reject empty, disguised and truncated audio");
        }
        File.Delete(candidate);
        var largeM4a = Path.ChangeExtension(candidate, ".m4a");
        File.WriteAllBytes(largeM4a, [0, 0, 0, 12, .. "ftypM4A "u8, .. "mdat"u8, .. new byte[160000], .. "soun"u8]);
        Require(Find() == largeM4a, "M4A handler in trailing metadata");
        File.Delete(largeM4a);
        if (OperatingSystem.IsWindows())
        {
            File.Copy(path, Path.Combine(probe, "target"));
            await MakeLink(probe, "/H link target");
            File.Move(Path.Combine(probe, "link"), candidate);
        }
        else File.CreateSymbolicLink(candidate, path);
        try { Require(Find() == null, "reject linked audio"); }
        finally { File.Delete(candidate); }

        File.WriteAllBytes(candidate, [.. "ID3"u8, 3, 0, 0, 0, 4, 0, 0, .. new byte[65536], .. Mp3]);
        Require(Find() == candidate, "skip large ID3 tags and ignore other invalid candidates");
        var alias = Path.Combine(folder, "alias");
        if (OperatingSystem.IsWindows()) await MakeLink(folder, "/J alias probe");
        else Directory.CreateSymbolicLink(alias, probe);
        try { await Expect<IOException>(() => Task.FromResult(MusicDownload.FindExisting(song, alias))); }
        finally { Directory.Delete(alias); }
    }

    private static async Task MakeLink(string directory, string arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c mklink " + arguments)
            { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        Require(process.ExitCode == 0, "create linked test fixture");
    }

    private static (string, byte[])[] Formats() =>
    [
        (".wav", Convert.FromHexString("524946462600000057415645666D74201000000001000100401F0000803E00000200100064617461020000000000")),
        (".aiff", [.. "FORM"u8, 0, 0, 0, 46, .. "AIFFCOMM"u8, .. new byte[22], .. "SSND"u8, .. new byte[12]]),
        (".ogg", [.. "OggS"u8, .. new byte[22], 1, 30, .. "\x01vorbis"u8, .. new byte[23]]),
        (".flac", [.. Convert.FromHexString("664C614380000022100010000000000000000AC442F0"), .. new byte[42]]),
        (".m4a", [0, 0, 0, 12, .. "ftypM4A "u8, 0, 0, 0, 12, .. "mdatsoun"u8, .. new byte[8]]),
        (".wma", [.. Convert.FromHexString("3026B2758E66CF11A6D900AA0062CE6C"), .. new byte[48]]),
    ];

    private sealed class Server : HttpMessageHandler
    {
        public int Calls, AudioCalls, ImageCalls;
        public byte[] Audio = Mp3, Image = MusicHttpTests.Cover;
        public string Lrc = Lyrics;
        public Action<Uri>? OnRequest;
        public HttpStatusCode? Refusal;
        public TaskCompletionSource? Pending;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Interlocked.Increment(ref Calls);
            OnRequest?.Invoke(uri);
            if (Refusal is { } status) return new(status);
            if (uri.AbsolutePath == "/search") return new() { Content = new StringContent("""
                [{"id":"original","name":"曲名","artist":"歌手","album":"专辑","url":"https://mock.example/music.wav?never-log-this","picture":"https://mock.example/cover?never-log-this"}]
                """) };
            if (uri.Query.Contains("types=url")) return new() { Content = new StringContent("""{"url":"https://mock.example/music.wav"}""") };
            if (uri.AbsolutePath == "/music.wav")
            {
                Interlocked.Increment(ref AudioCalls);
                if (Pending != null)
                {
                    Pending.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                return new() { Content = new ByteArrayContent(Audio) };
            }
            if (uri.AbsolutePath == "/cover")
            {
                Interlocked.Increment(ref ImageCalls);
                return new() { Content = new ByteArrayContent(Image) };
            }
            if (uri.AbsolutePath.StartsWith("/lyrics/")) return new() { Content = new StringContent(Lrc) };
            return new(HttpStatusCode.Forbidden);
        }
    }

    private static async Task Expect<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new Exception("Music download: " + message);
    }
}

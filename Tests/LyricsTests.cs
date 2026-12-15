using System.Text;
using System.Text.Json.Nodes;
using DJstudio.Core.Lyrics;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;

internal static class LyricsTests
{
    public static async Task Check(string folder)
    {
        var lyrics = TimedLyrics.Parse("""
            [ar:DJstudio]
            [00:01.20][00:10.200]第一句
            [00:03.5]第<00:03.70>二句
            [00:03.50]译文
            [00:06.00]
            [00:99]invalid
            [offset:+200]
            """);
        var caption = new SongCaption("Artist - Song", CaptionMode.Lyrics);
        Require(caption.Render(lyrics, .999, 0) == "♪ Song", "intro");
        Require(caption.Render(lyrics, 1, 0) == "第一句", "file offset");
        Require(caption.Render(lyrics, 1, -1) == "♪ Song", "negative user offset");
        Require(caption.Render(lyrics, 3.2, 100) == "第二句", "positive offset, duplicate and word timestamps");
        Require(caption.Render(lyrics, 5.8, 0) == "♪ Song", "empty interlude");
        Require(caption.Render(lyrics, 10, 0) == "第一句", "multiple timestamps");
        Require(caption.Render(lyrics, 18.5, 0) == "♪ Song", "outro");
        Require(caption.Render(lyrics, 3.3, 0) == "第二句", "backward seek");
        Require(caption.Render(lyrics, null, 0) == "♪ Song" && caption.Render(null, 4, 0) == "♪ Song", "unavailable lyrics or clock");
        var wrap = MusicTimeline.PositionAt(21, new(20, 0, 20, 0));
        Require(caption.Render(lyrics, wrap, 0) == "第一句", "song loop");
        Require(new SongCaption("Song", CaptionMode.Song).Render(lyrics, 1, 0) == "♪ Song", "song only");
        Require(new SongCaption("Song", CaptionMode.Both).Render(lyrics, 1, 0) == "Song · 第一句", "combined");
        var text = new string('A', 31) + "🎵e\u0301" + new string('B', 22);
        var paged = TimedLyrics.Parse($"[00:00]{text}\n[00:10]");
        var left = caption.Render(paged, 0, 0);
        var right = caption.Render(paged, 5, 0);
        Require(left.Length == 31 && right.StartsWith("🎵e\u0301", StringComparison.Ordinal) && left + right == text,
            "paging respects graphemes and cue time");
        var both = new SongCaption("very long song name with tabs\tand more", CaptionMode.Both);
        for (var i = 0; i < 10; i++)
        {
            var title = both.Render(paged, i, 0);
            Require(title.Length <= 32 && !title.Any(char.IsControl), "Honorific title constraints");
        }

        var audio = Path.Combine(folder, "sample.mp3");
        var file = Path.ChangeExtension(audio, ".lrc");
        var manual = Path.Combine(folder, "manual.lrc");
        await File.WriteAllTextAsync(file, "[00:00]自动", Encoding.UTF8);
        await File.WriteAllTextAsync(manual, "[00:00]手动", Encoding.Unicode);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var source = new LyricSource((track, token) =>
        {
            Interlocked.Increment(ref requests);
            if (track.Id == "slow")
            {
                started.SetResult(token);
                return delayed.Task;
            }
            return track.Id switch
            {
                "missing" => Task.FromResult<string?>(null),
                "disabled" => throw new InvalidOperationException("source disabled"),
                _ => Task.FromResult<string?>("[00:01]在线\n[00:02]第二句"),
            };
        });
        source.Select(audio, null);
        await Wait(source);
        Require(source.Lyrics?.At(1, 0).Line?.Text == "自动", "sidecar");
        source.Select(Path.Combine(folder, "missing.mp3"), null);
        source.Select(audio, manual);
        await Wait(source);
        Require(source.Lyrics?.At(1, 0).Line?.Text == "手动", "manual binding and stale completion");
        source.Select(audio, Path.Combine(folder, "missing.lrc"));
        await Wait(source);
        Require(source.Lyrics == null && source.Status.Contains("未找到"), "no stale lyrics when missing");
        source.Select(null, null);
        Require(source.Status == "", "stop resets source");

        var local = new Track("local", audio, "sample", "");
        source.Select(null, null, local);
        await Wait(source);
        Require(source.Lyrics?.At(1, 0).Line?.Text == "自动" && requests == 0, "local preview stays offline");
        // The opaque ID deliberately collides with a real audio path that has a sidecar.
        var online = new Track("fake", audio, "A - B", "", new OnlineSong("test", 320, "lyrics"));
        var frame = new MusicFrame();
        frame.Observe("mod", 6, null, null, null, 0, false, "mod.scd");
        Require(frame.Current is { Track: null, SourceFile: "mod.scd" }, "third-party SCD keeps its path");
        frame.Observe(online.Title, 1, null, null, null, 0, true, track: online);
        Require(frame.Current is { SourceFile: null, Track: { } selected } && selected == online, "published track identity");
        source.Select(null, manual, online);
        await Wait(source);
        Require(source.Lyrics?.At(1, 0).Line?.Text == "手动" && requests == 0, "online manual binding takes priority");
        source.Select(null, Path.Combine(folder, "missing.lrc"), online);
        await Wait(source);
        Require(source.Lyrics == null && requests == 0, "missing manual file does not trigger a request");

        source.Select(null, null, online with { Id = "slow" });
        var oldToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        source.Select(null, null, online);
        Require(oldToken.IsCancellationRequested && source.Lyrics == null, "switch cancels old lyrics");
        delayed.SetResult("[00:00]过期");
        await Wait(source);
        var onlineCaption = new SongCaption(online.Title, CaptionMode.Lyrics, stripArtist: false);
        Require(onlineCaption.Render(source.Lyrics, frame.Current?.Position, 0) == "在线" && requests == 2,
            "automatic LRC follows game time and ignores stale replies and local sidecars");
        foreach (var id in new[] { "missing", "disabled" })
        {
            source.Select(null, null, online with { Id = id });
            await Wait(source);
            Require(source.Lyrics == null && onlineCaption.Render(source.Lyrics, 1, 0) == "♪ A - B",
                $"{id} lyrics preserve the full song title");
        }
        await CheckCaptionSources(local, online);
        CheckTemporaryTitle();
        Console.WriteLine("PASS: LRC timing, offsets, sources, Unicode paging and Honorific ownership");
    }

    private static async Task CheckCaptionSources(Track local, Track online)
    {
        var frame = new MusicFrame();
        frame.Observe("other mod", 9, null, null, null, 0, false, "other.scd");
        var mod = frame.Current;
        Require(mod is { SourceFile: "other.scd" } && CaptionSource.Select(PlaybackMode.Anchored, true, mod, null, null) == null,
            "unrelated mod remains on the timeline without supplying a title");
        var wrongSlot = new MusicFrame();
        wrongSlot.Observe("other slot", 6, new(20, null, null, 1), null, null, 1, false, "ours.scd", online);
        Require(CaptionSource.Select(PlaybackMode.Anchored, false, wrongSlot.Current, null, null) == null,
            "unmatched Audio slot cannot supply a caption");
        Require(CaptionSource.Select(PlaybackMode.Anchored, true, null, null, null) == null,
            "publishing without a live voice does not change the title");
        frame.Observe(online.Title, 3, new(20, null, null, 0), null, null, 0, true, track: online);
        var game = frame.Current;
        Require(CaptionSource.Select(PlaybackMode.Anchored, false, game, null, null) == new CaptionSource(online, 3),
            "published voice supplies the selected track and actual game time");
        var player = new PlaybackClock(1, 0, local, 5, 120, true, true, null);
        Require(CaptionSource.Select(PlaybackMode.Local, false, mod, player, null) == null &&
            CaptionSource.Select(PlaybackMode.Local, true, mod, player, null) == new CaptionSource(local, 5) &&
            CaptionSource.Select(PlaybackMode.Local, true, game, player, null) == new CaptionSource(online, 3),
            "preview follows its own setting and only a matched game voice takes precedence");
        var external = new BeefwebSnapshot(local.Id, "External song", "Artist", true, 1, 100, 7, "");
        foreach (var preview in new[] { false, true })
        {
            Require(CaptionSource.Select(PlaybackMode.Pulsar, preview, game, player, null) == new CaptionSource(local, 5) &&
                CaptionSource.Select(PlaybackMode.Pulsar, preview, mod, player with { Playing = false }, null) == new CaptionSource(local, 5),
                "Pulsar queue and pause are independent of preview and game audio");
            var caption = CaptionSource.Select(PlaybackMode.Pulsar, preview, game, null, external);
            Require(caption is { Track.Title: "External song", Seconds: 1 } && caption.Value.Track.Id == local.Id,
                "Beefweb uses the local file and its own cursor");
            using var source = new LyricSource();
            source.Select(null, null, caption!.Value.Track);
            await Wait(source);
            Require(source.Lyrics?.At(1, 0).Line?.Text == "自动", "Beefweb local sidecar lyrics");
            Require(CaptionSource.Select(PlaybackMode.Pulsar, preview, game, null, external with { Playing = false }) == caption &&
                CaptionSource.Select(PlaybackMode.Pulsar, preview, game, null, external with { Path = null, Playing = false }) == null &&
                CaptionSource.Select(PlaybackMode.Pulsar, preview, mod, null, null) == null,
                "pause keeps position, stop and disconnect release the title without mod fallback");
        }
        Console.WriteLine("PASS: Honorific replacement-only SCD matching, local preview, Pulsar queue and Beefweb lyrics");
    }

    private static async Task Wait(LyricSource source)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (source.Loading)
        {
            await Task.Delay(5, timeout.Token);
            source.Poll();
        }
    }

    private static void CheckTemporaryTitle()
    {
        const string original = """{"Title":"custom","IsPrefix":true,"IsOriginal":false,"Color":[1,0,0]}""";
        const string other = """{"Title":"another plugin","IsOriginal":false}""";
        var actual = original;
        int reads = 0, writes = 0, clears = 0;
        var ipc = new TemporaryTitle(() => { reads++; return actual; },
            json => { actual = json; writes++; }, () => { actual = original; clears++; });
        string Current() => JsonNode.Parse(actual)!["Title"]!.GetValue<string>();

        ipc.Release(0);
        ipc.Show("song", 0);
        var data = JsonNode.Parse(actual)!;
        Require(data["IsPrefix"]!.GetValue<bool>() && !data["IsOriginal"]!.GetValue<bool>() &&
            data["Color"]![0]!.GetValue<int>() == 1, "keep prefix and color");
        var before = reads;
        for (var t = 50; t < 1000; t += 50)
            ipc.Show("song", t);
        Require(reads == before && writes == 1, "no per-frame IPC for one caption");
        actual = """{ "Color":[0,1,0], "IsOriginal":false, "Title":"song", "extra":42 }""";
        ipc.Show("song", 1000);
        Require(reads > before && writes == 1 && !ipc.Superseded, "heartbeat ignores JSON and color differences");
        ipc.Show("verse", 1050);
        Require(Current() == "verse" && JsonNode.Parse(actual)!["Color"]![1]!.GetValue<int>() == 1, "keep live color");
        actual = """{"Title":"verse"}""";
        ipc.Release(1100);
        ipc.Release(1150);
        Require(actual == original && writes == 2 && clears == 1, "semantic release once");

        ipc.Show("song", 1200);
        actual = """{"Title":"song","IsOriginal":true}""";
        ipc.Show("song", 2200);
        Require(writes == 4 && !ipc.Superseded, "same text, original flag requires reapplication");
        actual = """{"Title":"song","IsOriginal":true}""";
        ipc.Release(2250);
        Require(clears == 1, "never clear an original with the same text");

        actual = original;
        ipc.Show("intro", 2300);
        var intro = actual;
        actual = "";
        ipc.Show("line", 2350);
        before = reads;
        actual = intro;
        ipc.Show("second song", 2400);
        Require(reads == before && !ipc.Superseded, "song switch respects transient read backoff");
        ipc.Show("third song", 2850);
        ipc.Show("intro", 2900);
        Require(Current() == "intro" && writes == 7, "rapid switches and loop use latest text");
        actual = """{"Title":"custom"}""";
        ipc.Show("intro", 3900);
        Require(Current() == "intro" && writes == 8, "custom baseline restored during a long line");

        actual = other;
        ipc.Show("line", 4000);
        Require(!ipc.Superseded && actual == other, "one mismatch neither claims nor reports takeover");
        ipc.Show("new song", 4500);
        Require(ipc.Superseded && !ipc.Active && actual == other, "yield to sustained foreign title");
        before = reads;
        ipc.Release(4550);
        for (var t = 4600; t < 5500; t += 50)
            ipc.Show(t.ToString(), t);
        Require(reads == before && clears == 1, "paused across replay without polling every line");
        ipc.Show("intro", 5500);
        Require(reads > before && actual == other && writes == 8, "recheck without reclaiming");
        actual = "";
        ipc.Show("intro", 6500);
        actual = other;
        ipc.Show("intro", 7000);
        Require(ipc.Superseded && actual == other, "transient blank cannot steal a foreign title");
        actual = original;
        ipc.Show("intro", 8000);
        Require(!ipc.Superseded && Current() == "intro", "recover when initial custom title returns");
        actual = other;
        ipc.Show("line", 8100);
        ipc.Show("line", 8600);
        ipc.Show("current lyric", 8650, resume: true);
        Require(!ipc.Superseded && Current() == "current lyric", "manual resume bypasses pause");
        actual = other;
        ipc.Release(8700);
        ipc.Show("replay", 8750);
        Require(actual == other && clears == 1, "stop before detecting takeover cannot clear or reclaim");
        actual = """{"Title":"game","IsOriginal":true}""";
        ipc.Show("replay", 9250);
        Require(Current() == "replay", "game title restored between songs");
        ipc.Forget();
        ipc.Release(9300);
        Require(!ipc.Active && !ipc.Superseded && clears == 1, "no stale release after logout");

        actual = "";
        ipc.Show("song", 9400);
        actual = """{"Title":null}""";
        ipc.Show("song", 10400);
        ipc.Show("song", 10900);
        Require(Current() == "song" && !ipc.Superseded, "originally empty title can be restored and retried");
        var song = actual;
        actual = "";
        ipc.Release(11000);
        actual = song;
        ipc.Release(11500);
        Require(clears == 2 && !ipc.Active, "retry release after transient blank");

        ipc.Show("first", 12000);
        var first = actual;
        ipc.Show("second", 12050);
        actual = first;
        ipc.Show("second", 13050);
        Require(Current() == "second" && !ipc.Superseded, "retry when write still reads as prior lyric");
        actual = first;
        ipc.Release(13100);
        Require(actual == first && clears == 2, "never clear on a stale previous lyric");

        ipc.Forget();
        actual = original;
        ipc.Show("song", 14000);
        actual = other;
        ipc.Show("next", 14050);
        ipc.Show("next", 14550);
        actual = "";
        ipc.Show("next", 15550);
        Require(ipc.Superseded && actual == "", "one blank does not override a takeover");
        ipc.Show("replay", 16550);
        Require(Current() == "replay" && !ipc.Superseded && JsonNode.Parse(actual)!["IsPrefix"]!.GetValue<bool>(),
            "stable empty title after takeover restores playback with initial style");
    }

    private static void Require(bool result, string name)
    {
        if (!result)
            throw new InvalidOperationException($"Lyrics check failed: {name}");
    }
}

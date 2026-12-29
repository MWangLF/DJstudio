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
        await CheckLiveEditorAndStorage(folder);
        CheckLyricPreviewAndCoverColor();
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

    private static async Task CheckLiveEditorAndStorage(string folder)
    {
        Require(TimedLyrics.TryParse("[offset:150]\n[00:01.00]一\n[00:03.00]\n[00:05.00]二", out var parsed, out var parseErr) &&
            parsed != null && parseErr == null && parsed.Lines.Count == 3 && parsed.OffsetMs == 150,
            "TryParse valid LRC");
        Require(parsed!.IndexAt(0.5, 0) == -1 && parsed.IndexAt(1.0, 0) == 0 &&
            parsed.IndexAt(3.0, 0) == -1 && parsed.IndexAt(5.0, 0) == 2 && parsed.IndexAt(20.0, 0) == -1,
            "IndexAt intro, lines, interlude and outro");
        Require(!TimedLyrics.TryParse("纯文本没有时间戳", out var invalidParsed, out var invalidErr) &&
            invalidParsed == null && !string.IsNullOrWhiteSpace(invalidErr),
            "TryParse rejects lyric without timestamps");

        // LyricSource same-path force reload.
        var reloadFile = Path.Combine(folder, "reload.lrc");
        await File.WriteAllTextAsync(reloadFile, "[00:00.00]旧词\n", new UTF8Encoding(false));
        using (var source = new LyricSource())
        {
            source.Select(null, reloadFile);
            await Wait(source);
            Require(source.Lyrics?.At(1, 0).Line?.Text == "旧词" &&
                string.Equals(source.ActiveFilePath, reloadFile, StringComparison.OrdinalIgnoreCase),
                "initial lyric file load and ActiveFilePath");
            await File.WriteAllTextAsync(reloadFile, "[00:00.00]新词\n", new UTF8Encoding(false));
            source.Select(null, reloadFile, force: false);
            await Wait(source);
            Require(source.Lyrics?.At(1, 0).Line?.Text == "旧词", "same path without force keeps cache");
            source.Select(null, reloadFile, force: true);
            await Wait(source);
            Require(source.Lyrics?.At(1, 0).Line?.Text == "新词", "same path with force reloads updated file");
        }

        // LyricSource treats online track variants with identical LyricKey + LyricId as the same recording.
        var fetchCalls = 0;
        using (var source = new LyricSource((t, ct) =>
        {
            Interlocked.Increment(ref fetchCalls);
            return Task.FromResult<string?>("[00:01.00]在线歌词");
        }))
        {
            var onlineTrack = new Track("gd", "42", "Song", "Artist", new OnlineSong("netease", 320, "42") { CoverUrl = "https://example.com/a.jpg" });
            var storedTrack = onlineTrack.ForStorage(); // strips CoverUrl
            source.Select(null, null, onlineTrack);
            await Wait(source);
            source.Select(null, null, storedTrack);
            await Wait(source);
            Require(fetchCalls == 1 && source.Lyrics?.At(1.5, 0).Line?.Text == "在线歌词",
                "online lyric load ignores CoverUrl-only differences on same recording");
        }

        // LyricStorage filename sanitization, saving, reading and scanning.
        Require(LyricStorage.SanitizeFileName("Song:A/B?.lrc") == "Song_A_B_", "sanitize strips .lrc and invalid chars");
        Require(LyricStorage.SanitizeFileName("CON") == "_CON" && LyricStorage.SanitizeFileName("NUL.txt") == "_NUL.txt",
            "sanitize prefixes Windows device names");
        Require(LyricStorage.SanitizeFileName("   ...  ") == "未命名歌词", "sanitize blank fallback");

        var storageRoot = Path.Combine(folder, "lyric-storage");
        Directory.CreateDirectory(storageRoot);
        var savedPath = LyricStorage.Save(storageRoot, "My:Track?.lrc", "[00:00.00]保存后第一句\r\n[00:02.50]第二句\r\n");
        Require(File.Exists(savedPath) &&
            LyricStorage.IsInsideLyricsDirectory(storageRoot, savedPath) &&
            !LyricStorage.IsInsideLyricsDirectory(storageRoot, reloadFile),
            "Save writes inside DJstudio/Lyrics");
        Require(LyricStorage.LoadText(savedPath) == "[00:00.00]保存后第一句\n[00:02.50]第二句\n",
            "LoadText reads saved UTF-8 and normalizes line endings");

        var bomFile = Path.Combine(folder, "utf8bom.lrc");
        await File.WriteAllTextAsync(bomFile, "[00:00.00]带BOM", new UTF8Encoding(true));
        Require(LyricStorage.LoadText(bomFile) == "[00:00.00]带BOM", "LoadText strips UTF-8 BOM");
        var utf16File = Path.Combine(folder, "utf16.lrc");
        await File.WriteAllTextAsync(utf16File, "[00:00.00]UTF16歌词", Encoding.Unicode);
        Require(LyricStorage.LoadText(utf16File) == "[00:00.00]UTF16歌词", "LoadText supports UTF-16 BOM");

        RequireThrows<InvalidDataException>(() => LyricStorage.LoadText(Path.Combine(folder, "bad.txt")), "reject non-lrc");
        var invalidUtf8 = Path.Combine(folder, "badutf8.lrc");
        await File.WriteAllBytesAsync(invalidUtf8, [0xFF, 0xFE, 0x00]); // truncated / invalid sequence check below
        var badBytes = Path.Combine(folder, "invalid-bytes.lrc");
        await File.WriteAllBytesAsync(badBytes, [0x80, 0x81, 0x82]);
        RequireThrows<DecoderFallbackException>(() => LyricStorage.LoadText(badBytes), "reject invalid UTF-8 bytes");
        RequireThrows<InvalidDataException>(() => LyricStorage.Save(storageRoot, "empty", "没有时间戳"), "Save validates LRC");

        MusicStorage.EnsureDirectory(storageRoot, gd: true);
        MusicStorage.EnsureDirectory(storageRoot, gd: false);
        var gdLrc = Path.Combine(MusicStorage.DownloadDirectory(storageRoot, true), "Artist - Song [320-0123456789ABCDEF0123].lrc");
        var customLrc = Path.Combine(MusicStorage.DownloadDirectory(storageRoot, false), "Other [192-FEDCBA9876543210ABCD].lrc");
        await File.WriteAllTextAsync(gdLrc, "[00:00.00]GD歌词", new UTF8Encoding(false));
        await File.WriteAllTextAsync(customLrc, "[00:00.00]自定义歌词", new UTF8Encoding(false));
        var downloaded = LyricStorage.ListDownloadedLyrics(storageRoot);
        Require(downloaded.Count == 2 &&
            downloaded.Any(e => e.DisplayName == "Artist - Song" && e.Group == "GD音乐台") &&
            downloaded.Any(e => e.DisplayName == "Other" && e.Group == "其他音源"),
            "ListDownloadedLyrics scans both download folders and strips suffixes");
        var savedList = LyricStorage.ListSavedLyrics(storageRoot);
        Require(savedList.Count == 1 && savedList[0].DisplayName == "My_Track_" &&
            string.Equals(savedList[0].Path, savedPath, StringComparison.OrdinalIgnoreCase),
            "ListSavedLyrics scans DJstudio/Lyrics");

        // Editing helpers: format, insert, shift and sort.
        Require(LyricStorage.FormatTimestamp(65.432) == "[01:05.43]", "FormatTimestamp");
        Require(LyricStorage.InsertTimestamp("[00:00.00]A", 12.34) == "[00:00.00]A\n[00:12.34]", "InsertTimestamp appends newline");
        Require(LyricStorage.InsertTimestamp("[00:00.00]A\n", 12.34) == "[00:00.00]A\n[00:12.34]", "InsertTimestamp keeps trailing newline");
        var shifted = LyricStorage.ShiftTimestamps("[ar:Test]\n[00:00.20][00:02.00]双标签\n", -500);
        Require(shifted == "[ar:Test]\n[00:00.00][00:01.50]双标签\n", "ShiftTimestamps clamps at 0 and keeps headers/multi-tags");
        var sorted = LyricStorage.SortByTimestamp("[00:05.00]后\n[ti:Title]\n[00:01.00]前\n[00:01.00]同刻二\n");
        Require(sorted == "[ti:Title]\n[00:01.00]前\n[00:01.00]同刻二\n[00:05.00]后\n", "SortByTimestamp keeps headers and sorts stably");

        // LiveLyricsTracker matching and reload notifications.
        var tracker = new LiveLyricsTracker();
        var liveA = TimedLyrics.Parse("[00:00.00]实时预览");
        tracker.SetLive(savedPath, gdLrc, liveA);
        Require(tracker.TryGetLive(savedPath.ToUpperInvariant(), out var gotPrimary) && ReferenceEquals(gotPrimary, liveA),
            "tracker matches primary path case-insensitively");
        Require(tracker.TryGetLive(Path.Combine(MusicStorage.DownloadDirectory(storageRoot, true), ".", Path.GetFileName(gdLrc)), out var gotSecondary) &&
            ReferenceEquals(gotSecondary, liveA),
            "tracker matches normalized secondary path");
        Require(!tracker.TryGetLive(customLrc, out _), "tracker ignores unrelated path");
        tracker.ClearLive();
        Require(!tracker.TryGetLive(savedPath, out _), "ClearLive disables live override");

        var seen = 0;
        Require(!tracker.ConsumeReloadNeeded(savedPath, ref seen), "no reload before notification");
        tracker.NotifyFileChanged(savedPath);
        Require(tracker.ConsumeReloadNeeded(savedPath, ref seen) && !tracker.ConsumeReloadNeeded(savedPath, ref seen),
            "ConsumeReloadNeeded fires once for matching path");
        tracker.NotifyFileChanged(customLrc);
        Require(!tracker.ConsumeReloadNeeded(savedPath, ref seen), "ConsumeReloadNeeded skips non-matching path");
        tracker.NotifyFileChanged(null);
        Require(tracker.ConsumeReloadNeeded(savedPath, ref seen), "null notification reloads any active path");

        // LyricDocument structured row editing (sidebar timestamps + pure lyrics).
        var doc = LyricDocument.Parse("""
            [ti:测试曲目]
            [offset:100]
            [00:10.00][00:30.00]副歌
            [00:02.50]主歌
            [00:15.00]
            未设时间的草稿行
            """);
        Require(doc.HeaderTags.Count == 2 && doc.OffsetMs == 100, "LyricDocument preserves metadata and offset");
        Require(doc.Rows.Count == 5 &&
            doc.Rows[0].TimeMs == 2500 && doc.Rows[0].Text == "主歌" &&
            doc.Rows[1].TimeMs == 10000 && doc.Rows[1].Text == "副歌" &&
            doc.Rows[2].TimeMs == 15000 && doc.Rows[2].Text == "" &&
            doc.Rows[3].TimeMs == 30000 && doc.Rows[3].Text == "副歌" &&
            doc.Rows[4].TimeMs == null && doc.Rows[4].Text == "未设时间的草稿行",
            "LyricDocument expands multi-tag lines, preserves interludes and untimed drafts");
        Require(doc.TimedRowCount() == 4 && doc.MaxTimestampMs() == 30000, "LyricDocument timed count and max ms");
        Require(doc.FindActiveRowIndex(2.4, 0) == 0 && doc.FindActiveRowIndex(14.9, 0) == -1 && doc.FindActiveRowIndex(30.0, 0) == 3,
            "LyricDocument FindActiveRowIndex respects offset, interludes and rows");

        // Out-of-order edit still finds the exact singing row.
        doc.Rows.Add(new LyricRow(6000, "插播句"));
        Require(doc.FindActiveRowIndex(6.0, 0) == 5, "FindActiveRowIndex works before sorting");
        doc.SortByTimestamp();
        Require(doc.Rows[1].TimeMs == 6000 && doc.Rows[1].Text == "插播句" && doc.Rows[^1].TimeMs == null,
            "SortByTimestamp orders timed rows and keeps untimed rows at the end");
        doc.ShiftAll(-3000);
        Require(doc.Rows[0].TimeMs == 0 && doc.Rows[1].TimeMs == 3000 && doc.Rows[^1].TimeMs == null,
            "ShiftAll clamps timed rows at 0 and leaves untimed rows untouched");

        var roundTrip = doc.ToLrc();
        Require(TimedLyrics.TryParse(roundTrip, out var reparsed, out _) && reparsed != null &&
            reparsed.Lines.Count == 5 && reparsed.Lines[1].Text == "插播句",
            "LyricDocument ToLrc round-trips cleanly with TimedLyrics");
        var reopened = LyricDocument.Parse(roundTrip);
        Require(reopened.Rows.Count == 6 && reopened.Rows[^1].TimeMs == null && reopened.Rows[^1].Text == "未设时间的草稿行",
            "LyricDocument preserves untimed draft rows across save/reopen");

        var plain = LyricDocument.FromPlainText("第一行纯歌词\n\n  第二行纯歌词  \n");
        Require(plain.Rows.Count == 2 && plain.Rows[0].TimeMs == null && plain.Rows[1].Text == "第二行纯歌词",
            "FromPlainText imports clean untimed rows");
        Require(LyricDocument.FormatSidebarTime(83450) == "01:23.45" && LyricDocument.FormatSidebarTime(null) == "",
            "FormatSidebarTime without brackets");
        Require(LyricDocument.TryParseTimestampInput("01:23.45", out var t1) && t1 == 83450 &&
            LyricDocument.TryParseTimestampInput("1:23", out var t2) && t2 == 83000 &&
            LyricDocument.TryParseTimestampInput("83.5", out var t3) && t3 == 83500 &&
            LyricDocument.TryParseTimestampInput("", out var t4) && t4 == null &&
            LyricDocument.TryParseTimestampInput("--:--.--", out var t5) && t5 == null &&
            !LyricDocument.TryParseTimestampInput("01:99", out _) &&
            !LyricDocument.TryParseTimestampInput("-5", out _),
            "TryParseTimestampInput handles mm:ss.cc, m:ss, seconds, blank and invalid input");

        Console.WriteLine("PASS: LyricStorage, LyricDocument, live editor tracker and force reload");
    }

    private static void CheckLyricPreviewAndCoverColor()
    {
        Require((int)LyricPreviewLayout.Standard == 0 && (int)LyricPreviewLayout.Vinyl == 1 && (int)LyricPreviewLayout.Lyrics == 2,
            "LyricPreviewLayout enum values");
        Require((int)LyricPreviewStyle.AmbientVinyl == 0 && (int)LyricPreviewStyle.FullCover == 1,
            "LyricPreviewStyle enum values");

        Require(CoverColorSampler.SampleAmbientColor(null) == null &&
            CoverColorSampler.SampleAmbientColor([]) == null &&
            CoverColorSampler.SampleAmbientColor([1, 2, 3, 4, 5]) == null,
            "CoverColorSampler rejects null, empty and corrupt input");

        if (OperatingSystem.IsWindows())
        {
            static byte[] SolidBmp(byte r, byte g, byte b)
            {
                const int w = 4, h = 4;
                const int rowBytes = w * 3; // 12 bytes, already 4-byte aligned.
                const int pixelSize = rowBytes * h;
                const int fileSize = 54 + pixelSize;
                var data = new byte[fileSize];
                data[0] = (byte)'B';
                data[1] = (byte)'M';
                BitConverter.TryWriteBytes(data.AsSpan(2, 4), fileSize);
                BitConverter.TryWriteBytes(data.AsSpan(10, 4), 54);
                BitConverter.TryWriteBytes(data.AsSpan(14, 4), 40);
                BitConverter.TryWriteBytes(data.AsSpan(18, 4), w);
                BitConverter.TryWriteBytes(data.AsSpan(22, 4), h);
                BitConverter.TryWriteBytes(data.AsSpan(26, 2), (short)1);
                BitConverter.TryWriteBytes(data.AsSpan(28, 2), (short)24);
                BitConverter.TryWriteBytes(data.AsSpan(34, 4), pixelSize);
                for (var i = 54; i < fileSize; i += 3)
                {
                    data[i] = b;
                    data[i + 1] = g;
                    data[i + 2] = r;
                }
                return data;
            }

            var red = CoverColorSampler.SampleAmbientColor(SolidBmp(220, 40, 40));
            Require(red is { } rc && rc.X > rc.Y && rc.X > rc.Z && rc.W == 1f && rc.X <= 0.95f && rc.Y >= 0.05f,
                "CoverColorSampler extracts dominant red");

            var purple = CoverColorSampler.SampleAmbientColor(SolidBmp(105, 75, 225));
            Require(purple is { } pc && pc.Z > pc.X && pc.X > pc.Y && pc.W == 1f,
                "CoverColorSampler extracts dominant purple");

            var dark = CoverColorSampler.SampleAmbientColor(SolidBmp(20, 20, 26));
            Require(dark is { } dc && MathF.Max(dc.X, MathF.Max(dc.Y, dc.Z)) >= 0.41f,
                "CoverColorSampler lifts very dark covers for ambient readability");

            var (blurAmb, blurRgba, blurSize) = CoverColorSampler.SampleAndBlur(SolidBmp(220, 40, 40), blurSize: 32);
            Require(blurAmb != null && blurSize == 32 && blurRgba is { Length: 32 * 32 * 4 } &&
                blurRgba[3] == 255 && blurRgba[0] > blurRgba[1] && blurRgba[0] > blurRgba[2],
                "CoverColorSampler SampleAndBlur produces opaque red-tinted blurred RGBA backdrop");
        }

        var glow = VinylProceduralArt.GenerateSoftGlowRgba(32);
        var centerIdx = (16 * 32 + 16) * 4;
        Require(glow.Length == 32 * 32 * 4 && glow[3] == 0 && glow[centerIdx + 3] > 200,
            "VinylProceduralArt soft glow peaks at center and hits 0 at corners");

        var halo = VinylProceduralArt.GenerateVinylShadowHaloRgba(64);
        Require(halo.Length == 64 * 64 * 4 && halo[3] == 0 && halo[(32 * 64 + 32) * 4 + 3] > 0,
            "VinylProceduralArt shadow halo fades to 0 at corners and renders inside");

        var disc = VinylProceduralArt.GenerateVinylDiscRgba(64);
        Require(disc.Length == 64 * 64 * 4 && disc[3] == 0 && disc[(32 * 64 + 32) * 4 + 3] == 255,
            "VinylProceduralArt vinyl disc has transparent corners and solid matte-black center (zero hole)");

        // Floating lyrics presets, font size stepping and karaoke sync.
        var (defPlayed, defUnplayed) = FloatingLyricPalette.GetPresetColors(FloatingLyricColorPreset.StudioPurple);
        Require(defPlayed == FloatingLyricPalette.DefaultPlayedRgba && defUnplayed == FloatingLyricPalette.DefaultUnplayedRgba,
            "StudioPurple preset matches DJstudio default palette");
        var vPlayed = FloatingLyricPalette.ToVector4(defPlayed);
        Require(FloatingLyricPalette.FromVector4(vPlayed) == defPlayed && vPlayed.Z > vPlayed.X && vPlayed.W == 1f,
            "FloatingLyricPalette RGBA round-trip preserves DJstudio purple");
        Require(FloatingLyricPalette.ClampFontSize(5) == 16 && FloatingLyricPalette.ClampFontSize(99) == 48 &&
            FloatingLyricPalette.StepFontSize(24, 1) == 26 && FloatingLyricPalette.StepFontSize(16, -1) == 16,
            "FloatingLyricPalette font size clamping and stepping");

        var floatLyrics = TimedLyrics.Parse("[00:02.00]第一句歌词\n[00:06.00]第二句歌词\n[00:10.00]最后一句");
        var intro = FloatingLyricSync.ComputeDisplayLines(floatLyrics, 1.0, 0, "Song", dualLine: true);
        Require(intro.Primary == "第一句歌词" && intro.Secondary == "第二句歌词" && intro.PrimaryProgress == 0f && intro.ActiveIndex == -1,
            "FloatingLyricSync intro previews first two lines at 0 progress");
        var mid = FloatingLyricSync.ComputeDisplayLines(floatLyrics, 4.0, 0, "Song", dualLine: true);
        Require(mid.Primary == "第一句歌词" && mid.Secondary == "第二句歌词" &&
            MathF.Abs(mid.PrimaryProgress - 0.5f) < 1e-3f && mid.ActiveIndex == 0 && mid.HasSyncedLyrics,
            "FloatingLyricSync computes exact karaoke progress between timestamps");
        var single = FloatingLyricSync.ComputeDisplayLines(floatLyrics, 7.0, 0, "Song", dualLine: false);
        Require(single.Primary == "第二句歌词" && single.Secondary == "" && single.ActiveIndex == 1,
            "FloatingLyricSync single-line mode suppresses secondary line");
        var outroWithTitle = FloatingLyricSync.ComputeDisplayLines(floatLyrics, 20.0, 0, "Song", dualLine: true);
        Require(outroWithTitle.Primary == "Song" && outroWithTitle.Secondary == "" && outroWithTitle.PrimaryProgress == 1f && !outroWithTitle.HasSyncedLyrics,
            "FloatingLyricSync outro falls back to song title instead of jumping back to line 0");
        var outroNoTitle = FloatingLyricSync.ComputeDisplayLines(floatLyrics, 20.0, 0, "", dualLine: true);
        Require(outroNoTitle.Primary == "最后一句" && outroNoTitle.Secondary == "" && outroNoTitle.PrimaryProgress == 1f && outroNoTitle.ActiveIndex == 2,
            "FloatingLyricSync outro without title holds last lyric at full progress");

        var interludeLyrics = TimedLyrics.Parse("[00:00.00]\n[00:02.00]第一句\n[00:06.00]\n[00:15.00]第二句\n[00:20.00]第三句\n[00:24.00]");
        var leadingBlank = FloatingLyricSync.ComputeDisplayLines(interludeLyrics, 1.0, 0, "Song", dualLine: true);
        Require(leadingBlank.Primary == "第一句" && leadingBlank.Secondary == "第二句" && leadingBlank.PrimaryProgress == 0f,
            "FloatingLyricSync leading blank timestamp previews upcoming non-empty lines instead of empty placeholder");
        var interlude = FloatingLyricSync.ComputeDisplayLines(interludeLyrics, 10.0, 0, "Song", dualLine: true);
        Require(interlude.Primary == "第二句" && interlude.Secondary == "第三句" && interlude.PrimaryProgress == 0f && interlude.ActiveIndex == -1,
            "FloatingLyricSync interlude previews next verse instead of reverting to line 0");
        var trailingBlank = FloatingLyricSync.ComputeDisplayLines(interludeLyrics, 25.0, 0, "Song", dualLine: true);
        Require(trailingBlank.Primary == "Song" && trailingBlank.Secondary == "" && !trailingBlank.HasSyncedLyrics,
            "FloatingLyricSync trailing empty timestamp falls back to song title");
        var fallback = FloatingLyricSync.ComputeDisplayLines(null, 3.0, 0, "纯音乐曲目", dualLine: true);
        Require(fallback.Primary == "纯音乐曲目" && fallback.Secondary == "" && fallback.PrimaryProgress == 1f && !fallback.HasSyncedLyrics,
            "FloatingLyricSync falls back to track title when no lyrics exist");
        var idle = FloatingLyricSync.ComputeDisplayLines(null, null, 0, "", dualLine: true);
        Require(idle.Primary == "" && idle.Secondary == "", "FloatingLyricSync returns empty lines when idle");

        var idleDualUnlocked = FloatingLyricSync.ComputeIdlePreviewLines(dualLine: true, locked: false);
        var idleDualLocked = FloatingLyricSync.ComputeIdlePreviewLines(dualLine: true, locked: true);
        var idleSingleUnlocked = FloatingLyricSync.ComputeIdlePreviewLines(dualLine: false, locked: false);
        var idleSingleLocked = FloatingLyricSync.ComputeIdlePreviewLines(dualLine: false, locked: true);
        Require(!string.IsNullOrEmpty(idleDualUnlocked.Primary) && !string.IsNullOrEmpty(idleDualUnlocked.Secondary) &&
            !string.IsNullOrEmpty(idleDualLocked.Primary) && !string.IsNullOrEmpty(idleDualLocked.Secondary) &&
            idleSingleUnlocked.Secondary == "" && idleSingleLocked.Secondary == "",
            "FloatingLyricSync idle preview honors dual-line and single-line modes regardless of lock state");

        var vpPos = new System.Numerics.Vector2(0f, 0f);
        var vpSize = new System.Numerics.Vector2(1920f, 1080f);
        var winSize = new System.Numerics.Vector2(700f, 148f);
        var offLeftTop = new System.Numerics.Vector2(-240f, -30f);
        var offRightBottom = new System.Numerics.Vector2(1500f, 1000f);
        Require(FloatingLyricGeometry.ClampSavedPosition(offLeftTop, winSize, vpPos, vpSize, 1f) == offLeftTop &&
            FloatingLyricGeometry.ClampSavedPosition(offRightBottom, winSize, vpPos, vpSize, 1f) == offRightBottom,
            "FloatingLyricGeometry preserves partially off-screen saved positions on lock");
        var lostOffscreen = FloatingLyricGeometry.ClampSavedPosition(new(5000f, -500f), winSize, vpPos, vpSize, 1f);
        Require(lostOffscreen.X < vpSize.X && lostOffscreen.Y + winSize.Y > vpPos.Y,
            "FloatingLyricGeometry only pulls back windows completely outside viewport");
        var topOffUnlock = FloatingLyricGeometry.ComputeUnlockButtonRect(new(offLeftTop, offLeftTop + winSize), vpPos, vpSize, 1f);
        Require(topOffUnlock.Min.X >= 4f && topOffUnlock.Min.Y >= 4f &&
            topOffUnlock.Max.X <= vpSize.X - 4f && topOffUnlock.Max.Y <= vpSize.Y - 4f,
            "FloatingLyricGeometry keeps locked unlock button reachable inside viewport when lyrics extend off-screen");

        Console.WriteLine("PASS: LyricPreviewMode enums, CoverColorSampler blur, VinylProceduralArt and FloatingLyrics");
    }

    private static void RequireThrows<T>(Action action, string name) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Lyrics check failed (expected {typeof(T).Name}): {name}");
    }

    private static void Require(bool result, string name)
    {
        if (!result)
            throw new InvalidOperationException($"Lyrics check failed: {name}");
    }
}

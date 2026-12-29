using System.Buffers.Binary;
using System.Diagnostics;
using DJstudio.Core.Audio;
using DJstudio.Core.Mods;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;

if (args is ["--gd-live" or "--gd-live-direct"])
{
    await OnlineSourceTests.Live(args[0] == "--gd-live-direct");
    return 0;
}

if (args.Length is < 2 or > 3)
{
    Console.Error.WriteLine("Usage: DJstudio.SmokeTests <ffmpeg executable> <vgmstream-cli executable> [original single-entry ADPCM SCD]");
    return 2;
}

var temp = Directory.CreateTempSubdirectory("DJstudio-smoke-");
try
{
    await CheckAudio(args[0], args[1], temp.FullName);
    if (args.Length == 3)
        await CheckAdpcm(args[0], args[1], temp.FullName, args[2]);
    CoverArtTests.Run();
    I18nTests.Run();
    await MusicHttpTests.Check();
    await OnlineSourceTests.Check(temp.FullName);
    await NeteaseFallbackTests.Check();
    await MusicCacheTests.Check(temp.FullName);
    await ScdCacheTests.Check(temp.FullName);
    LibraryFolderTests.Check(temp.FullName);
    await MusicDownloadTests.Check(temp.FullName);
    await NeteaseCollectionTests.Check();
    await LyricsTests.Check(temp.FullName);
    await CheckQueue();
    await CheckAnchoredQueue();
    await OrderTests.RunAsync();
    await LocalSeekTests.RunAsync();
    Console.WriteLine("PASS: local WAV positioning, pause, output restart, rapid seeks and disposal");
    AnchoredMonitorTests.Run();
    await ActionPresetTests.RunAsync();
    await BeefwebTests.RunAsync();
    await PulsarTests.RunAsync(temp.FullName);
    CheckModFiles(temp.FullName);
    CheckModBrowse(temp.FullName);
    Console.WriteLine("PASS: audio conversion, independent SCD decoding, local import, playback queue, and Penumbra v4 mod files.");
    return 0;
}
finally
{
    temp.Delete(recursive: true);
}

static async Task CheckAudio(string executable, string decoder, string directory)
{
    var transcoder = new AudioTranscoder();
    var original = Path.Combine(directory, "A.ogg");
    var substitute = Path.Combine(directory, "B.mp3");
    await Run(executable, "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
        "sine=frequency=440:sample_rate=48000:duration=2", "-c:a", "libvorbis", original);
    await Run(executable, "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
        "sine=frequency=880:sample_rate=48000:duration=3", "-c:a", "libmp3lame", substitute);
    var template = CreateTemplate(await File.ReadAllBytesAsync(original));
    var properties = ScdFile.Inspect(template, 0);
    Require(properties.Channels == 1 && properties.SampleRate == 48_000, "template format");

    var local = new LocalTrackSource();
    var imported = local.ImportFolder(directory, CancellationToken.None);
    Require(imported.Added == 2 && !imported.LimitReached, "local folder import");
    var tracks = await local.SearchAsync("", CancellationToken.None);
    Require(tracks.Select(track => track.Title).SequenceEqual(["A", "B"]), "local catalog order");
    Require((await local.SearchAsync("B.mp3", CancellationToken.None)).Single().Title == "B", "local search");
    var sources = new TrackSources([local]);
    foreach (var track in tracks)
    {
        await using var input = await sources.OpenAudioAsync(track, CancellationToken.None);
        var ogg = await transcoder.EncodeVorbisAsync(input, 1, 48_000, CancellationToken.None);
        var scd = ScdFile.ReplaceVorbis(template, 0, ogg);
        Require(ScdFile.Inspect(scd, 0) == properties, "SCD round trip");
        Require(template.AsSpan(0x14, 0x70 - 0x14).SequenceEqual(scd.AsSpan(0x14, 0x70 - 0x14)), "untouched SCD metadata");
        var scdPath = Path.Combine(directory, track.Title + ".scd");
        var decoded = Path.Combine(directory, track.Title + ".pcm");
        var decodedVorbis = Path.Combine(directory, track.Title + "-direct.pcm");
        var encoded = Path.Combine(directory, track.Title + "-transcoded.ogg");
        await File.WriteAllBytesAsync(scdPath, scd);
        await File.WriteAllBytesAsync(encoded, ogg);
        await Run(decoder, "-i", "-o", decoded, scdPath);
        await Run(decoder, "-i", "-o", decodedVorbis, encoded);
        var decodedBytes = await File.ReadAllBytesAsync(decoded);
        var decodedVorbisBytes = await File.ReadAllBytesAsync(decodedVorbis);
        var (channels, rate, frames) = ReadPcmWave(decodedBytes);
        var expectedFrames = (track.Title == "A" ? 2 : 3) * 48_000;
        Require(channels == 1 && rate == 48_000 && Math.Abs(frames - expectedFrames) < 4_800,
            "independently decoded format and sample count");
        Require(decodedBytes.AsSpan().SequenceEqual(decodedVorbisBytes), "SCD audio decodes identically to payload");
        Console.WriteLine($"PASS: {Path.GetExtension(track.Id)} → SCD → {frames} PCM frames at 48000 Hz");
    }

    // Verify synthetic single-entry Vorbis SCD creation (used for new custom SCD paths).
    {
        await using var input = File.OpenRead(substitute);
        var stereoOgg = await transcoder.EncodeVorbisAsync(input, 2, 48_000, CancellationToken.None);
        var createdScd = ScdFile.CreateVorbis(stereoOgg);
        var createdInfo = ScdFile.Inspect(createdScd, 0);
        Require(createdInfo.Codec == ScdCodec.Vorbis && createdInfo.Channels == 2 && createdInfo.SampleRate == 48_000,
            "synthetic Vorbis SCD inspect");
        var createdPath = Path.Combine(directory, "synthetic.scd");
        var createdPcm = Path.Combine(directory, "synthetic.pcm");
        var directPcm = Path.Combine(directory, "synthetic-direct.pcm");
        var directOgg = Path.Combine(directory, "synthetic-direct.ogg");
        await File.WriteAllBytesAsync(createdPath, createdScd);
        await File.WriteAllBytesAsync(directOgg, stereoOgg);
        await Run(decoder, "-i", "-o", createdPcm, createdPath);
        await Run(decoder, "-i", "-o", directPcm, directOgg);
        var createdPcmBytes = await File.ReadAllBytesAsync(createdPcm);
        var directPcmBytes = await File.ReadAllBytesAsync(directPcm);
        var (ch, sr, fr) = ReadPcmWave(createdPcmBytes);
        Require(ch == 2 && sr == 48_000 && Math.Abs(fr - 3 * 48_000) < 4_800, "synthetic SCD format and frames");
        Require(createdPcmBytes.AsSpan().SequenceEqual(directPcmBytes), "synthetic SCD decodes identically to payload");
        Console.WriteLine($"PASS: synthetic Vorbis SCD → {fr} stereo PCM frames at 48000 Hz");

        // Verify ScdSoundOptions (Loop + AudioType=BgmDucking + Volume=1.5x) and TrackEntry loop opcodes.
        var loopOpts = new ScdSoundOptions(Loop: true, AudioType: ScdAudioType.BgmDucking, Volume: 1.5f);
        var loopedScd = ScdFile.CreateVorbis(stereoOgg, loopOpts);
        ScdTimingTests.Check(createdScd, loopedScd, fr);
        CheckMusicTimeline();
        var soundOffset = BinaryPrimitives.ReadInt32LittleEndian(loopedScd.AsSpan(0x50));
        var trackOffset = BinaryPrimitives.ReadInt32LittleEndian(loopedScd.AsSpan(0x60));
        var audioOffset = BinaryPrimitives.ReadInt32LittleEndian(loopedScd.AsSpan(0x70));
        Require(loopedScd[soundOffset + 1] == 16, "SCD BusNumber set to BgmDucking (16)");
        Require((BinaryPrimitives.ReadInt32LittleEndian(loopedScd.AsSpan(soundOffset + 4)) & 0x0401) == 0x0401, "SCD Loop+BusDucking attributes");
        Require(Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(loopedScd.AsSpan(soundOffset + 8)) - 1.5f) < 0.001f, "SCD Volume override");
        Require(BinaryPrimitives.ReadInt32LittleEndian(loopedScd.AsSpan(audioOffset + 0x14)) == stereoOgg.Length, "SCD Audio LoopEnd set");
        Require(BinaryPrimitives.ReadUInt16LittleEndian(loopedScd.AsSpan(trackOffset + 0x54)) == 0x000D, "TrackEntry LoopStart (0x0D)");
        Require(BinaryPrimitives.ReadUInt16LittleEndian(loopedScd.AsSpan(trackOffset + 0x64)) == 0x000E, "TrackEntry LoopEnd (0x0E)");

        // Verify extra zero-padded template tolerance in ReplaceVorbis.
        var paddedTemplate = new byte[createdScd.Length + 64];
        createdScd.CopyTo(paddedTemplate, 0);
        var bgmOpts = new ScdSoundOptions(Loop: true, AudioType: ScdAudioType.Bgm, Volume: 1.25f);
        var editedScd = ScdFile.ReplaceVorbis(paddedTemplate, 0, stereoOgg, bgmOpts);
        Require(editedScd[soundOffset + 1] == 1, "ReplaceVorbis BusNumber set to standard BGM (1)");
        Require((BinaryPrimitives.ReadInt32LittleEndian(editedScd.AsSpan(soundOffset + 4)) & 0x0001) == 0x0001, "ReplaceVorbis Loop attribute");
        Console.WriteLine("PASS: ScdSoundOptions (Loop TrackEntry 0x0D/0x0E, Bus=16/1, Volume) & extra zero-padding tolerance");
    }

    var wave = Path.Combine(directory, "preview.wav");
    await using (var input = File.OpenRead(substitute))
        await transcoder.DecodePcmAsync(input, wave, CancellationToken.None);
    var waveBytes = await File.ReadAllBytesAsync(wave);
    Require(waveBytes.AsSpan(0, 4).SequenceEqual("RIFF"u8), "preview WAV");

    // Verify managed stereo MS ADPCM encoding (per-channel block header order + nibble interleaving).
    var stereoAdpcmPath = Path.Combine(directory, "stereo-adpcm.wav");
    var stereoPcmPath = Path.Combine(directory, "stereo-adpcm.pcm");
    await using (var input = File.OpenRead(substitute))
        await File.WriteAllBytesAsync(stereoAdpcmPath,
            await transcoder.EncodeAdpcmAsync(input, new ScdAudioInfo(2, 48_000, ScdCodec.MsAdpcm, 256), CancellationToken.None));
    await Run(decoder, "-i", "-o", stereoPcmPath, stereoAdpcmPath);
    var stereoWave = await File.ReadAllBytesAsync(stereoPcmPath);
    var (stereoChannels, stereoRate, stereoFrames) = ReadPcmWave(stereoWave);
    Require(stereoChannels == 2 && stereoRate == 48_000 && Math.Abs(stereoFrames - 3 * 48_000) < 9_600,
        "stereo ADPCM format and frames");
    var stereoData = stereoWave.AsSpan(stereoWave.AsSpan().IndexOf("data"u8) + 8);
    for (var channel = 0; channel < 2; channel++)
    {
        var crossings = 0;
        for (var frame = stereoRate / 4; frame < stereoRate * 3 / 4; frame++)
        {
            var offset = frame * 2 * sizeof(short) + channel * sizeof(short);
            if (BinaryPrimitives.ReadInt16LittleEndian(stereoData[(offset - 2 * sizeof(short))..]) < 0 &&
                BinaryPrimitives.ReadInt16LittleEndian(stereoData[offset..]) >= 0)
                crossings++;
        }

        Require(Math.Abs(crossings * 2 - 880) < 24, $"stereo ADPCM channel {channel} tone");
    }
    Console.WriteLine($"PASS: managed stereo MS ADPCM → {stereoFrames} frames at 48000 Hz, both channels 880 Hz");

    try
    {
        await transcoder.EncodeVorbisAsync(new MemoryStream([1, 2, 3, 4]), 1, 48_000, CancellationToken.None);
        throw new Exception("Corrupt input unexpectedly passed.");
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or NotSupportedException) { }
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    try
    {
        await transcoder.EncodeVorbisAsync(Stream.Null, 1, 48_000, cancellation.Token);
        throw new Exception("Cancelled input unexpectedly passed.");
    }
    catch (OperationCanceledException) { }
    try
    {
        ScdFile.Inspect(template[..^3], 0);
        throw new Exception("Truncated SCD unexpectedly passed.");
    }
    catch (InvalidDataException) { }
}

static void CheckMusicTimeline()
{
    var plain = new ScdTiming(150, null, null, 0);
    var loop = new ScdTiming(150, 10, 145, 0);
    Require(MusicTimeline.PositionAt(84.625, plain) == 84.625, "mid-song observation");
    Require(MusicTimeline.PositionAt(151, plain) == 150, "non-looping release tail");
    Require(MusicTimeline.PositionAt(0.25, loop) == 0.25, "intro or restarted voice");
    Require(MusicTimeline.PositionAt(145, loop) == 10, "partial loop boundary");
    Require(MusicTimeline.PositionAt(281.5, loop) == 11.5, "multiple loops without UI updates");
    Require(MusicTimeline.PositionAt(180.5, new ScdTiming(60, 0, 60, 0)) == 0.5, "full loop");
    Require(MusicTimeline.PositionAt(42, null) == 42, "unknown duration preserves native time");
    Require(MusicTimeline.PositionAt(double.NaN, plain) == null && MusicTimeline.PositionAt(-1, plain) == null,
        "invalid clock is unavailable");
    var frame = new MusicFrame();
    Require(frame.Current == null, "no progress before a voice starts");
    frame.Observe("step", .2, new ScdTiming(.5, null, null, 0), null, null, 0, false);
    Require(frame.Current == null, "ignore unrelated short effects");
    frame.Observe("song", 147, loop, "sound/song.scd", 1, 0, false);
    frame.Observe("effect", 1, new ScdTiming(2, null, null, 0), "sound/effect.scd", 5, 0, false);
    Require(frame.Current is { Title: "song", Position: 12, CueFrame: 1 }, "action music over effects");
    frame.Observe("other", 13, plain, "sound/other.scd", 2, 1, false);
    Require(frame.Ambiguous && frame.Current == null, "do not guess between equivalent voices");
    frame.Observe("published", 65, plain, null, null, 1, true);
    Require(frame.Current is { Title: "published", Position: 65 }, "exact published audio wins");
    frame = new MusicFrame();
    Require(frame.Current == null, "stop clears old voice");
    frame.Observe("published", .125, plain, null, null, 1, true);
    Require(frame.Current is { Position: .125 }, "same song restart uses fresh native position");
    Console.WriteLine("PASS: SCD timing, Sound selection, native music position and loops");
}

static async Task CheckAdpcm(string executable, string decoder, string directory, string original)
{
    var template = await File.ReadAllBytesAsync(original);
    var info = ScdFile.Inspect(template, 0);
    Require(info.Codec == ScdCodec.MsAdpcm, "ADPCM game template");
    var converter = new AudioTranscoder();
    foreach (var (name, duration, frequency) in new[] { ("A.ogg", 2, 440), ("B.mp3", 3, 880), ("A.ogg", 2, 440) })
    {
        await using var input = File.OpenRead(Path.Combine(directory, name));
        var wave = await converter.EncodeAdpcmAsync(input, info, CancellationToken.None);
        var result = ScdFile.ReplaceAdpcm(template, 0, wave);
        var replaced = ScdFile.Inspect(result, 0);
        Require(replaced.Codec == info.Codec && replaced.SampleRate == info.SampleRate && replaced.Channels == info.Channels, "ADPCM SCD round trip");
        var path = Path.Combine(directory, "game-template.scd");
        var output = Path.Combine(directory, "game-decoded.wav");
        await File.WriteAllBytesAsync(path, result);
        await Run(decoder, "-i", "-o", output, path);
        var (channels, rate, samples) = ReadPcmWave(await File.ReadAllBytesAsync(output));
        ScdTimingTests.CheckAdpcm(result, samples);
        Require(channels == info.Channels && rate == info.SampleRate && Math.Abs(samples - duration * rate) < rate / 10,
            "independent ADPCM decode from real game template");
        var decoded = await File.ReadAllBytesAsync(output);
        var dataOffset = decoded.AsSpan().IndexOf("data"u8) + 8;
        var crossings = 0;
        for (var frame = rate / 4; frame < rate * 3 / 4; frame++)
        {
            var offset = dataOffset + frame * channels * 2;
            if (BinaryPrimitives.ReadInt16LittleEndian(decoded.AsSpan(offset - channels * 2)) < 0 &&
                BinaryPrimitives.ReadInt16LittleEndian(decoded.AsSpan(offset)) >= 0)
                crossings++;
        }
        Require(Math.Abs(crossings * 2 - frequency) < 12, "decoded ADPCM contains expected track");
        Console.WriteLine($"PASS: {name} → real ADPCM SCD → {samples} PCM frames at {rate} Hz");
    }
}

static (int Channels, int Rate, int Frames) ReadPcmWave(byte[] wave)
{
    Require(wave.AsSpan(0, 4).SequenceEqual("RIFF"u8) && wave.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8), "decoded PCM WAVE");
    var channels = BinaryPrimitives.ReadUInt16LittleEndian(wave.AsSpan(22));
    var rate = BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(24));
    var dataOffset = wave.AsSpan().IndexOf("data"u8);
    Require(dataOffset >= 36 && channels > 0, "decoded PCM data");
    return (channels, rate, BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(dataOffset + 4)) / (2 * channels));
}

static async Task CheckQueue()
{
    var sessions = new System.Collections.Concurrent.ConcurrentDictionary<string, TestSession>();
    using var player = new PlaybackQueue((track, _) =>
    {
        if (track.Id == "broken")
            throw new IOException("broken test track");
        var session = new TestSession();
        sessions[track.Id] = session;
        return Task.FromResult<IPlaybackSession>(session);
    });
    Track TrackNamed(string id) => new("test", id, id, "");
    player.Enqueue(TrackNamed("A"));
    player.Enqueue(TrackNamed("B"));
    player.Enqueue(TrackNamed("broken"));
    player.Enqueue(TrackNamed("C"));
    var order = player.Snapshot().Entries;
    player.Move(order[1].Id, -1);
    await WaitFor(() => player.Snapshot().State == PlaybackState.Playing);
    sessions["A"].PositionSeconds = 12.25;
    player.TogglePause();
    Require(player.LocalPosition() is { Track.Id: "A", Seconds: 12.25, Duration: 180 }, "paused local song position and duration");
    Require(player.Snapshot().State == PlaybackState.Paused && sessions["A"].Paused, "pause");
    player.TogglePause();
    sessions["A"].Finish();
    await WaitFor(() => sessions.ContainsKey("B"));
    Require(player.Snapshot().Error?.Contains("broken test track") == true, "skip failed input");
    player.Next();
    sessions["B"].Finish();
    await WaitFor(() => sessions.ContainsKey("C"));
    Require(player.Snapshot().Current?.Id == "C" && sessions["B"].Disposed, "skip and stale completion");
    sessions["C"].Finish();
    await WaitFor(() => player.Snapshot().State == PlaybackState.Idle);
    Require(player.Snapshot().Entries.Select(x => x.Track.Id).SequenceEqual(["A", "B", "C"]) &&
        player.Snapshot().Entries.All(x => x.Played), "retain completed and skipped tracks without replaying failed inputs");
    player.Enqueue(TrackNamed("stop"));
    await WaitFor(() => sessions.ContainsKey("stop"));
    player.Stop();
    await WaitFor(() => sessions["stop"].Disposed);
    Require(player.Snapshot().State == PlaybackState.Idle, "stop");
    Require(player.LocalPosition() == null, "stop clears local title source");
}

static async Task CheckAnchoredQueue()
{
    var localSessions = new System.Collections.Concurrent.ConcurrentDictionary<string, TestSession>();
    using var player = new PlaybackQueue((track, _) =>
    {
        var session = new TestSession();
        localSessions[track.Id] = session;
        return Task.FromResult<IPlaybackSession>(session);
    });
    Track TrackNamed(string id) => new("test", id, id, "");

    var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
    var failMode = "none";
    TaskCompletionSource? gatePublish = null;
    TaskCompletionSource? enteredPublish = null;
    var stopCount = 0;

    var steps = new TestAnchoredSteps(
        validate: token =>
        {
            token.ThrowIfCancellationRequested();
            events.Enqueue("validate");
            if (failMode == "locked")
                throw new InvalidOperationException("该表情尚未解锁。");
            return Task.FromResult("actor-1");
        },
        publish: async (track, actor, token) =>
        {
            token.ThrowIfCancellationRequested();
            events.Enqueue($"publish:{track.Id}:{actor}");
            if (enteredPublish is not null)
                enteredPublish.TrySetResult();
            if (gatePublish is not null)
                await gatePublish.Task.WaitAsync(token);
            if (failMode == "publish")
                throw new IOException("路径冲突");
        },
        redraw: (actor, token) =>
        {
            token.ThrowIfCancellationRequested();
            events.Enqueue($"redraw:{actor}");
            if (failMode == "redraw")
                throw new TimeoutException("重绘未确认");
            return Task.CompletedTask;
        },
        trigger: (actor, token) =>
        {
            token.ThrowIfCancellationRequested();
            events.Enqueue($"trigger:{actor}");
            return Task.CompletedTask;
        });

    player.EnableAnchored(
        new ManualAnchor((track, report, token) => AnchoredPipeline.RunAsync(track, steps, report, token)),
        token =>
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref stopCount);
            events.Enqueue("disable");
            return Task.CompletedTask;
        });

    Require(player.Snapshot().Mode == PlaybackMode.Anchored, "anchored mode active");

    // Enqueue in anchored mode only queues and does not auto-start.
    player.Enqueue(TrackNamed("Q1"));
    player.Enqueue(TrackNamed("Q2"));
    await Task.Delay(60);
    Require(player.Snapshot().State == PlaybackState.Idle && player.Snapshot().Entries.Length == 2 && events.IsEmpty,
        "anchored enqueue does not auto-start");

    // 1. Unlock failure -> no publish, redraw, or trigger.
    failMode = "locked";
    player.PlayNow(TrackNamed("Locked"));
    await WaitFor(() => player.Snapshot().Error?.Contains("尚未解锁") == true);
    Require(player.Snapshot().State == PlaybackState.Idle && player.Snapshot().Entries.Length == 2,
        "locked failure keeps queue intact");
    Require(events.ToArray().SequenceEqual(["validate"]), "locked failure stops before publish");

    // 2. Publish failure -> no redraw or trigger.
    events.Clear();
    failMode = "publish";
    player.PlayNow(TrackNamed("Conflict"));
    await WaitFor(() => player.Snapshot().Error?.Contains("路径冲突") == true);
    Require(events.ToArray().SequenceEqual(["validate", "publish:Conflict:actor-1"]),
        "publish failure stops before redraw");

    // 3. Redraw failure -> no trigger.
    events.Clear();
    failMode = "redraw";
    player.PlayNow(TrackNamed("NoRedraw"));
    await WaitFor(() => player.Snapshot().Error?.Contains("重绘未确认") == true);
    Require(events.ToArray().SequenceEqual(["validate", "publish:NoRedraw:actor-1", "redraw:actor-1"]),
        "redraw failure stops before trigger");

    // 4. Success path -> strict order validate -> publish -> redraw -> trigger; holds current without auto-advance.
    events.Clear();
    failMode = "none";
    player.Next(); // plays Q1
    await WaitFor(() => player.Snapshot().State == PlaybackState.Playing);
    Require(player.Snapshot().Current?.Id == "Q1" && player.Snapshot().Entries.Length == 1, "anchored next starts Q1");
    Require(events.ToArray().SequenceEqual(["validate", "publish:Q1:actor-1", "redraw:actor-1", "trigger:actor-1"]),
        "strict publish -> redraw -> trigger order");
    player.TogglePause();
    Require(player.Snapshot().State == PlaybackState.Playing, "pause is ignored in anchored mode");

    // 5. Stale cancellation during rapid switch: old task cancelled in publish must never redraw or trigger.
    events.Clear();
    enteredPublish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    gatePublish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    player.PlayNow(TrackNamed("SlowA"));
    await enteredPublish.Task.WaitAsync(TimeSpan.FromSeconds(5));
    enteredPublish = null;
    gatePublish = null;
    player.Next(); // cancels SlowA and starts Q2
    await WaitFor(() => player.Snapshot().State == PlaybackState.Playing && player.Snapshot().Current?.Id == "Q2");
    Require(events.ToArray().SequenceEqual([
        "validate", "publish:SlowA:actor-1",
        "validate", "publish:Q2:actor-1", "redraw:actor-1", "trigger:actor-1"]),
        "stale anchored task never triggers after switch");

    // 6. Stop cancels in-flight task and disables replacement after prior work settles.
    events.Clear();
    enteredPublish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    gatePublish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    player.PlayNow(TrackNamed("CancelOnStop"));
    await enteredPublish.Task.WaitAsync(TimeSpan.FromSeconds(5));
    player.Stop();
    await WaitFor(() => Volatile.Read(ref stopCount) == 1 && player.Snapshot().Status?.Contains("已停用") == true);
    enteredPublish = null;
    gatePublish = null;
    Require(player.Snapshot().State == PlaybackState.Idle, "anchored stop returns idle");
    Require(events.ToArray().SequenceEqual(["validate", "publish:CancelOnStop:actor-1", "disable"]),
        "stop cancels before redraw/trigger and runs disable");

    // 7. Restore local playback while preserving upcoming queue.
    player.Enqueue(TrackNamed("BackLocal"));
    var retained = player.Snapshot().Entries;
    Require(retained.Select(x => x.Track.Id).SequenceEqual(["BackLocal", "Q1", "Q2"]),
        "stop drops unqueued track and enqueue precedes played items");
    player.DisableAnchored();
    Require(player.Snapshot().Mode == PlaybackMode.Local && player.Snapshot().Entries.SequenceEqual(retained),
        "switch back to local preserves upcoming");
    player.Next();
    await WaitFor(() => localSessions.ContainsKey("BackLocal") && player.Snapshot().State == PlaybackState.Playing);
    localSessions["BackLocal"].Finish();
    await WaitFor(() => player.Snapshot().State == PlaybackState.Idle);
    Console.WriteLine("PASS: anchored queue (unlock/publish/redraw gating, strict order, stale cancel, stop disable, local restore)");
}

static void CheckModFiles(string directory)
{
    var root = Path.Combine(directory, "penumbra-mods");
    Directory.CreateDirectory(root);
    var collection = Guid.NewGuid();
    var mod = new PenumbraModFiles(root, collection, "TestChar", 1192);
    Require(mod.Read(registered: false) is null, "initial mod absent");
    var baseline = mod.Create();
    Require(baseline.Mapping is null, "empty baseline manifest");

    var assetA = mod.Store("sound/test/action_a.scd", [1, 2, 3, 4], CancellationToken.None);
    var manifestA = mod.Build(baseline, assetA);
    mod.Replace(baseline, manifestA);
    mod.Verify(manifestA);

    var assetB = mod.Store("sound/test/action_a.scd", [5, 6, 7, 8], CancellationToken.None);
    Require(assetA.RelativePath != assetB.RelativePath, "content hash separates A and B");
    var manifestB = mod.Build(manifestA, assetB);
    mod.Replace(manifestA, manifestB);
    mod.Verify(manifestB);
    Require(File.Exists(assetA.FullPath) && File.Exists(assetB.FullPath), "old asset retained for live handles");

    // Verify rollback back to A and rejection of stale expected manifest
    try
    {
        mod.Replace(manifestA, manifestB);
        throw new Exception("Stale expected manifest unexpectedly replaced.");
    }
    catch (IOException) { }

    mod.Replace(manifestB, manifestA);
    mod.Verify(manifestA);

    // Verify minimal C063 TMB creation and dual-asset (SCD + PAP) manifest publishing.
    const string customScdPath = "sound/djstudio/emote_125.scd";
    var tmbBytes = TmbBuilder.CreateSoundTmb(customScdPath, soundIndex: 0);
    Require(tmbBytes.AsSpan(0, 4).SequenceEqual("TMLB"u8), "TMLB magic");
    Require(BinaryPrimitives.ReadInt32LittleEndian(tmbBytes.AsSpan(4)) == tmbBytes.Length, "TMLB total size");
    Require(BinaryPrimitives.ReadInt32LittleEndian(tmbBytes.AsSpan(8)) == 5, "TMLB item count");
    var c063Offset = 12 + 0x10 + 0x10 + 0x1C + 0x18;
    Require(tmbBytes.AsSpan(c063Offset, 4).SequenceEqual("C063"u8), "C063 record position");
    Require(BinaryPrimitives.ReadInt32LittleEndian(tmbBytes.AsSpan(c063Offset + 12)) == -1, "C063 duration -1");
    Require(tmbBytes[c063Offset + 28] == 3, "C063 soundPosition 3");
    var pathRelOffset = BinaryPrimitives.ReadInt32LittleEndian(tmbBytes.AsSpan(c063Offset + 20));
    var pathPos = c063Offset + 8 + pathRelOffset;
    var pathEnd = Array.IndexOf(tmbBytes, (byte)0, pathPos);
    var parsedPath = System.Text.Encoding.ASCII.GetString(tmbBytes, pathPos, pathEnd - pathPos);
    Require(parsedPath == customScdPath, "C063 path offset round trip");

    // Verify lossless TMB injection replaces old djstudio C063 track and is idempotent on repeat injection.
    const string injectedScdPath = "sound/djstudio/emote_101.scd";
    var injectedTmb = TmbBuilder.InjectSoundIntoTmb(tmbBytes, injectedScdPath, soundIndex: 0);
    Require(BinaryPrimitives.ReadInt32LittleEndian(injectedTmb.AsSpan(8)) == 7, "injected TMB item count");
    var tmacOffset = 12 + 0x10 + 0x10;
    Require(BinaryPrimitives.ReadInt32LittleEndian(injectedTmb.AsSpan(tmacOffset + 24)) == 1,
        "old djstudio C063 track replaced so TMAC keeps exactly 1 active sound track");
    var newC063Offset = 12 + 0x10 + 0x10 + 0x1C + 0x18 + 0x20 + 0x18;
    Require(injectedTmb.AsSpan(newC063Offset, 4).SequenceEqual("C063"u8), "injected C063 record");
    var injRel = BinaryPrimitives.ReadInt32LittleEndian(injectedTmb.AsSpan(newC063Offset + 20));
    var injPos = newC063Offset + 8 + injRel;
    var injEnd = Array.IndexOf(injectedTmb, (byte)0, injPos);
    Require(System.Text.Encoding.ASCII.GetString(injectedTmb, injPos, injEnd - injPos) == injectedScdPath,
        "injected C063 path round trip");
    var injectedAgain = TmbBuilder.InjectSoundIntoTmb(injectedTmb, injectedScdPath, soundIndex: 0);
    Require(injectedAgain.AsSpan().SequenceEqual(injectedTmb),
        "re-injecting same SCD path is byte-for-byte idempotent (no stacked C063)");

    // Simulate a legacy TMB with stacked duplicate C063 tracks and verify pruning back to 1 active track.
    var cleanNonDj = TmbBuilder.CreateSoundTmb("sound/custom/other.scd", soundIndex: 0);
    var once = TmbBuilder.InjectSoundIntoTmb(cleanNonDj, injectedScdPath, soundIndex: 0);
    Require(BinaryPrimitives.ReadInt32LittleEndian(once.AsSpan(tmacOffset + 24)) == 2,
        "non-djstudio track preserved alongside 1 injected djstudio track");
    var twice = TmbBuilder.InjectSoundIntoTmb(once, injectedScdPath, soundIndex: 0);
    Require(twice.AsSpan().SequenceEqual(once), "non-djstudio + djstudio re-injection is idempotent");
    // Corrupt TMAC track list to have the djstudio track ID duplicated twice (simulating legacy stacked tracks).
    var onceListPos = tmacOffset + 8 + BinaryPrimitives.ReadInt32LittleEndian(once.AsSpan(tmacOffset + 20));
    var dup = once.ToArray();
    var djTrackId = BinaryPrimitives.ReadInt16LittleEndian(dup.AsSpan(onceListPos + 2));
    BinaryPrimitives.WriteInt16LittleEndian(dup.AsSpan(onceListPos), djTrackId);
    var prunedDup = TmbBuilder.InjectSoundIntoTmb(dup, injectedScdPath, soundIndex: 0);
    Require(BinaryPrimitives.ReadInt32LittleEndian(prunedDup.AsSpan(tmacOffset + 24)) == 1,
        "legacy duplicate C063 tracks pruned down to 1 active track");

    var customAudio = mod.Store(customScdPath, [9, 10, 11, 12], CancellationToken.None);
    var customTimeline = mod.StoreTimeline("chara/human/c0101/animation/a0001/bt_common/emote/dance_male_loop.pap",
        [0x70, 0x61, 0x70, 0x20], CancellationToken.None);
    var manifestCustom = mod.Build(manifestA, customAudio, customTimeline);
    mod.Replace(manifestA, manifestCustom);
    mod.Verify(manifestCustom);
    var readBack = mod.Read(registered: true)!;
    Require(readBack.Mapping?.GamePath == customScdPath &&
            readBack.Timeline?.GamePath == "chara/human/c0101/animation/a0001/bt_common/emote/dance_male_loop.pap",
        "dual SCD + PAP manifest readback");

    // Verify PruneUnusedAssets removes obsolete SCD files while keeping active assets.
    mod.PruneUnusedAssets(manifestCustom);
    Require(!File.Exists(assetA.FullPath) && !File.Exists(assetB.FullPath), "obsolete SCD files pruned");
    Require(File.Exists(customAudio.FullPath) && File.Exists(customTimeline.FullPath), "active SCD + PAP kept");
    Console.WriteLine("PASS: Penumbra v4 mod files (create, A -> B -> A, stale rejection, lossless TMB injection, PAP, unused SCD prune)");
}

static void CheckModBrowse(string directory)
{
    var root = Path.Combine(directory, "browse-mods");
    var mod = Directory.CreateDirectory(Path.Combine(root, "Test Audio"));
    var manifest = Path.Combine(mod.FullName, "meta.json");
    File.WriteAllText(manifest, """
        {
          "FileVersion": 4,
          "Name": "Test Audio",
          "DefaultData": { "Files": { "sound/test/a.scd": "local/a.scd", "chara/test.tex": "local/a.scd" } },
          "Groups": [
            { "Type": "Single", "Name": "A", "Options": [{ "Name": "B", "Files": { "sound/test/a.scd": "different.scd" },
              "FileSwaps": { "sound/test/b.scd": "sound/test/only_a_value.scd", "sound/../invalid.scd": "whatever.scd" } }] },
            { "Type": "Combining", "Name": "Combination", "Options": [{ "Name": "Layer" }],
              "Containers": [{}, { "Files": { "vfx/test/c.scd": "layer.scd" } }] }
          ]
        }
        """);
    var before = File.ReadAllBytes(manifest);
    var paths = PenumbraPathReader.Read(root, mod.Name, CancellationToken.None);
    Require(paths.Select(path => path.GamePath).Order().SequenceEqual(["sound/test/a.scd", "sound/test/b.scd", "vfx/test/c.scd"]),
        "mod browser reads unique game-path keys in defaults, options and combining containers");
    Require(paths.Single(path => path.GamePath.EndsWith("a.scd", StringComparison.Ordinal)).Location.Contains("B"), "duplicate path retains option source");
    Require(before.AsSpan().SequenceEqual(File.ReadAllBytes(manifest)), "source manifest untouched");
    try
    {
        PenumbraPathReader.Read(root, "../browse-mods/Test Audio", CancellationToken.None);
        throw new Exception("Traversal unexpectedly accepted.");
    }
    catch (Exception ex) when (ex is ArgumentException or IOException) { }

    File.WriteAllText(manifest, """{ "FileVersion": 4, "DefaultData": { "Files": {} } }""");
    Require(PenumbraPathReader.Read(root, mod.Name, CancellationToken.None).Count == 0, "empty mod browser");

    // Verify audio-free action mod discovery: zero .scd entries in meta.json, SCD referenced inside .pap / .tmb / .avfx.
    var stageDir = Directory.CreateDirectory(Path.Combine(root, "AudioFree Stage"));
    var papPath = Path.Combine(stageDir.FullName, "paps", "loop.pap");
    Directory.CreateDirectory(Path.GetDirectoryName(papPath)!);
    var stageTmb = TmbBuilder.CreateSoundTmb("sound/djstudio_stage.scd", soundIndex: 0);
    var fakePap = new byte[26 + 40 + 64 + stageTmb.Length];
    "pap "u8.CopyTo(fakePap.AsSpan(0, 4));
    BinaryPrimitives.WriteInt16LittleEndian(fakePap.AsSpan(8), 1);         // animCount = 1
    BinaryPrimitives.WriteInt32LittleEndian(fakePap.AsSpan(14), 26);       // infoOffset
    BinaryPrimitives.WriteInt32LittleEndian(fakePap.AsSpan(18), 66);       // havokOffset
    BinaryPrimitives.WriteInt32LittleEndian(fakePap.AsSpan(22), 130);      // footerOffset
    stageTmb.CopyTo(fakePap.AsSpan(130));
    File.WriteAllBytes(papPath, fakePap);

    var tmbPath = Path.Combine(stageDir.FullName, "paps", "extra.tmb");
    File.WriteAllBytes(tmbPath, TmbBuilder.CreateSoundTmb("sound/custom_action.scd", soundIndex: 0));

    // Build minimal AVFX with two emitters: one vanilla sound/vfx/* (ignored) and one custom mod sound (discovered).
    static byte[] AvfxChunk(string revTag, byte[] payload)
    {
        var pad = (4 - (payload.Length & 3)) & 3;
        var buf = new byte[8 + payload.Length + pad];
        System.Text.Encoding.ASCII.GetBytes(revTag).CopyTo(buf, 0);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4), payload.Length);
        payload.CopyTo(buf, 8);
        return buf;
    }
    static byte[] EmitScd(string path)
    {
        var sdNm = AvfxChunk("mNdS", System.Text.Encoding.ASCII.GetBytes(path + "\0"));
        var sdNo = AvfxChunk("oNdS", new byte[4]);
        var combined = new byte[sdNm.Length + sdNo.Length];
        sdNm.CopyTo(combined, 0);
        sdNo.CopyTo(combined, sdNm.Length);
        return AvfxChunk("timE", combined);
    }
    var e1 = EmitScd("sound/vfx/se_vfx_common.scd");
    var e2 = EmitScd("sound/custom_avfx_music.scd");
    var avfxBody = new byte[e1.Length + e2.Length];
    e1.CopyTo(avfxBody, 0);
    e2.CopyTo(avfxBody, e1.Length);
    var avfxPath = Path.Combine(stageDir.FullName, "vfx", "stage.avfx");
    Directory.CreateDirectory(Path.GetDirectoryName(avfxPath)!);
    File.WriteAllBytes(avfxPath, AvfxChunk("XFVA", avfxBody));

    File.WriteAllText(Path.Combine(stageDir.FullName, "meta.json"), """
        {
          "FileVersion": 4,
          "Name": "AudioFree Stage",
          "Groups": [
            {
              "Type": "Single",
              "Name": "Actions",
              "Options": [
                {
                  "Name": "BPM",
                  "Files": {
                    "chara/human/c0101/animation/a0001/bt_common/emote/dance_male_loop.pap": "paps\\loop.pap",
                    "chara/human/c0801/animation/a0001/bt_common/emote/dance_male_loop.pap": "paps\\loop.pap",
                    "chara/action/emote/extra.tmb": "paps\\extra.tmb",
                    "vfx/stage.avfx": "vfx\\stage.avfx",
                    "chara/human/c0401/animation/a0001/bt_common/emote/missing.pap": "paps\\missing.pap"
                  }
                }
              ]
            }
          ]
        }
        """);
    var stagePaths = PenumbraPathReader.Read(root, stageDir.Name, CancellationToken.None);
    Require(stagePaths.Select(p => p.GamePath).Order().SequenceEqual(
            ["sound/custom_action.scd", "sound/custom_avfx_music.scd", "sound/djstudio_stage.scd"]),
        "audio-free mod browser discovers SCD refs inside .pap/.tmb/.avfx while skipping vanilla sound/vfx/* and missing files");
    Require(stagePaths.Single(p => p.GamePath == "sound/djstudio_stage.scd").Location.Contains("BPM"),
        "referenced SCD path preserves option label");
    Console.WriteLine("PASS: read-only Penumbra path browser (groups, duplicates, path keys, audio-free PAP/TMB/AVFX refs, traversal rejection)");
}

static async Task WaitFor(Func<bool> condition)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (!condition())
        await Task.Delay(10, timeout.Token);
}

static byte[] CreateTemplate(byte[] ogg)
{
    const int audio = 0x70;
    const int vorbis = audio + 0x20;
    const int payload = vorbis + 0x20;
    var data = new byte[(payload + ogg.Length + 15) & ~15];
    "SEDBSSCF"u8.CopyTo(data);
    Write(8, 3);
    data[0x0D] = 4;
    BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x0E), 0x30);
    Write(0x10, data.Length);
    BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x34), 1);
    Write(0x38, 0x50);
    Write(0x3C, 0x50);
    Write(0x50, audio);
    Write(0x64, 0x12345678);
    Write(audio, ogg.Length);
    Write(audio + 4, 1);
    Write(audio + 8, 48_000);
    Write(audio + 0x0C, 6);
    Write(audio + 0x18, 0x20);
    BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(vorbis + 0x0C), 0.5f);
    ogg.CopyTo(data, payload);
    return data;

    void Write(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), value);
}

static async Task Run(string executable, params string[] arguments)
{
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
    foreach (var argument in arguments)
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new Exception("FFmpeg did not start.");
    var stderr = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    Require(process.ExitCode == 0, await stderr);
}

static void Require(bool value, string check)
{
    if (!value)
        throw new Exception($"Check failed: {check}");
}

sealed class TestSession : IPlaybackSession
{
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int disposed;
    public Task Completion => completion.Task;
    public double? PositionSeconds { get; set; } = 0;
    public double? DurationSeconds => 180;
    public bool Paused { get; private set; }
    public bool Disposed => Volatile.Read(ref disposed) != 0;
    public void SetPaused(bool paused) => Paused = paused;
    public void Finish() => completion.TrySetResult();
    public void Dispose() => Interlocked.Exchange(ref disposed, 1);
}

sealed class TestAnchoredSteps(
    Func<CancellationToken, Task<string>> validate,
    Func<Track, string, CancellationToken, Task> publish,
    Func<string, CancellationToken, Task> redraw,
    Func<string, CancellationToken, Task> trigger) : IAnchoredPlaybackSteps<string>
{
    public Task<string> ValidateAsync(CancellationToken token) => validate(token);
    public Task PublishAsync(Track track, string actor, CancellationToken token) => publish(track, actor, token);
    public Task RedrawAsync(string actor, CancellationToken token) => redraw(actor, token);
    public Task TriggerAsync(string actor, CancellationToken token) => trigger(actor, token);
}

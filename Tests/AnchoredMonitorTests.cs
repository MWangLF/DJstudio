using DJstudio.Core.Audio;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using static DJstudio.Core.Playback.AnchoredOutcome;

internal static class AnchoredMonitorTests
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Anchored monitor: " + reason);
    }

    public static void Run()
    {
        static AnchoredMonitor New(bool loop = false, bool manual = false) => new("song.scd", 2, 5, loop, manual, manual ? 0 : 42, 0);
        static AnchoredVoice Sound(double seconds, long id = 6, bool loop = false) =>
            new(id, "SONG.scd", seconds, new ScdTiming(10, loop ? 0 : null, loop ? 10 : null, 2));
        static AnchoredOutcome? Stop(AnchoredMonitor monitor, long time)
        {
            Check(monitor.Observe(time, []) == null && monitor.Observe(time + 200, []) == null, "transient absence");
            return monitor.Observe(time + 400, []);
        }

        var manual = New(manual: true);
        Check(manual.Observe(60_000, [Sound(9, 5), Sound(5) with { File = "other.scd" },
            Sound(6) with { Timing = new ScdTiming(10, null, null, 1) }]) == null && !manual.Heard, "wait for a new matching voice");
        Check(manual.Observe(60_100, [Sound(9.4)]) == null && !manual.Heard, "one sample cannot prove progression");
        Check(manual.Observe(60_300, [Sound(9.6)]) == null && manual.Heard, "real clock progress");
        Check(manual.Observe(60_400, []) == null && manual.Observe(60_550, [Sound(9.85)]) == null, "voice recovered");
        Check(manual.Observe(60_700, [Sound(10)]) == null, "clock at duration while voice is still playing");
        Check(Stop(manual, 60_800) == Completed && manual.Observe(62_000, [], valid: false) == Completed, "stable natural end is final");

        var shortPlay = New();
        shortPlay.Observe(10, [Sound(2)]);
        shortPlay.Observe(30, [Sound(2.02)]);
        Check(Stop(shortPlay, 40) == Interrupted, "early stop");
        Check(New().Observe(16_000, []) == Interrupted, "no automatic start");
        Check(New().Observe(10, [Sound(1) with { Timing = null }]) == Interrupted, "unknown mapping");
        Check(New().Observe(10, [Sound(double.NaN)]) == Interrupted, "invalid clock");
        Check(New().Observe(10, [Sound(1), Sound(1, 7)]) == Interrupted, "multiple matching voices");
        Check(New().Observe(10, [Sound(1, loop: true)]) == Interrupted, "unexpected loop");
        var unresolved = New();
        unresolved.Observe(100, [Sound(9.5)]);
        unresolved.Observe(200, [Sound(9.6)]);
        unresolved.Observe(300, []);
        unresolved.Observe(450, []);
        Check(unresolved.Observe(700, [Sound(.1, 7) with { Timing = null, Pending = true }]) == Interrupted,
            "unresolved replacement cannot confirm a natural end");
        foreach (var scenario in new[] { "restart", "reused slot", "transition", "lost frames" })
        {
            var m = New();
            m.Observe(100, [Sound(9.5)]);
            m.Observe(200, [Sound(9.6)]);
            var result = scenario switch
            {
                "restart" => m.Observe(300, [Sound(.1)]),
                "reused slot" => m.Observe(300, [Sound(9.7, 7)]),
                "transition" => m.Observe(300, [], valid: false),
                _ => m.Observe(5_000, []),
            };
            Check(result == Interrupted, scenario);
        }
        var loop = New(loop: true);
        loop.Observe(100, [Sound(9.9, loop: true)]);
        Check(loop.Observe(300, [Sound(.1, loop: true)]) == null && Stop(loop, 350) == Interrupted, "loop wrap and stop");
        var emote = New();
        emote.Observe(100, [Sound(.1)], 42);
        Check(emote.Observe(200, [Sound(.2)]) == null && emote.Observe(300, [Sound(.3)], 42) == null, "transient emote loss");
        emote.Observe(500, [Sound(.5)], 43);
        Check(emote.Observe(900, [Sound(.9)], 43) == Interrupted, "confirmed emote changed while sound continued");
        var continuing = New();
        continuing.Observe(100, [Sound(.1)], 42);
        continuing.Observe(200, [Sound(.2)]);
        Check(continuing.Observe(800, [Sound(.8)]) == null && continuing.Heard, "cleared emote ID with live audio");
        Check(continuing.Observe(3400, [Sound(3.4)]) == null, "same progressing voice survives a framework hitch");
        continuing.Observe(3500, [Sound(3.5)], 43);
        Check(continuing.Observe(3700, [Sound(3.7)]) == null && continuing.Observe(4100, [Sound(4.1)]) == null,
            "a transient different emote cannot latch a stale interruption");
        Check(Stop(continuing, 4200) == Interrupted, "early silence still pauses after emote ID clears");
        foreach (var tail in new[] { 10.0, 10.65 })
        {
            var ending = New();
            ending.Observe(100, [Sound(9.2)], 42);
            Check(ending.Observe(900, [Sound(10)]) == null && ending.Observe(1300, [Sound(tail)]) == Completed,
                "clamped or advancing voice at the end of a non-looping SCD");
        }
        var delayed = New();
        delayed.Observe(100, [Sound(9.4)], 42);
        delayed.Observe(1300, [Sound(10.6)]);
        Check(Stop(delayed, 1400) == Completed, "KeyOff past the nominal duration is a natural end");
        var repeating = New(loop: true);
        repeating.Observe(100, [Sound(9.8, loop: true)], 42);
        repeating.Observe(400, [Sound(10.1, loop: true)]);
        Check(repeating.Observe(1000, [Sound(10.7, loop: true)]) == null, "accumulating loop clock never advances the queue");
        var frozen = New();
        for (var i = 0; i < 5; i++) Check(frozen.Observe(i * 1000, [Sound(0)]) == null, "clock startup grace");
        Check(frozen.Observe(5000, [Sound(0)]) == Interrupted, "missing clock");
        CheckCacheAsync().GetAwaiter().GetResult();
        Console.WriteLine("PASS: anchored voice identity, clock, termination and deferred cache updates");
    }

    private static async Task CheckCacheAsync()
    {
        var temp = Directory.CreateTempSubdirectory("DJstudio-monitor-cache-");
        try
        {
            var handler = new AudioServer();
            using var http = new MusicHttp(handler);
            var sources = new TrackSources([]);
            var config = new OnlineSource { Name = "mock", GdCompatible = false, SearchUrl = "https://music.example/{query}" };
            sources.ConfigureOnline(http, [config]);
            using var cache = sources.Cache;
            await cache.ConfigureAsync(temp.FullName, 2);
            async Task<Func<CancellationToken, Task>> Prepare(string id)
            {
                var track = new Track(config.Id, id, id, "", new OnlineSong("test", 128, id, "https://music.example/audio"));
                Func<CancellationToken, Task>? update = null;
                await sources.DecodeAsync(track, stream => Task.FromResult(stream.Length), default, action => update = action);
                return update!;
            }
            var first = await Prepare("A");
            Check(cache.Recent.Count == 0 && handler.Requests == 1, "preparation cannot publish a cache miss");
            await first(default);
            await (await Prepare("B"))(default);
            var hit = await Prepare("A");
            await first(default);
            Check(cache.Recent[0].Track.Id == "B" && handler.Requests == 2, "read-only hit and idempotent commit");
            await hit(default);
            Check(cache.Recent[0].Track.Id == "A" && handler.Requests == 2, "playback promotes without downloading again");
            var old = await Prepare("C");
            await cache.ConfigureAsync("", 0);
            await old(default);
            Check(cache.Recent.Count == 0, "retired cache session cannot be revived");
        }
        finally { temp.Delete(true); }
    }

    private sealed class AudioServer : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var bytes = new byte[512];
            new byte[] { 0xff, 0xfb, 0x90, 0x64 }.CopyTo(bytes, 0);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }
}

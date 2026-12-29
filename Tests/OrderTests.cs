using System.Collections.Concurrent;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;

internal sealed class ManualAnchor(Func<Track, Action<string>, CancellationToken, Task<string>> play) : IAnchoredSession
{
    public Task<object> PrepareAsync(Track track, bool loop, CancellationToken token) => Task.FromResult<object>(track);
    public async Task<AnchoredOutcome> PlayAsync(Track track, bool loop, object? prepared, Action<string> status,
        Action started, CancellationToken token)
    {
        status(await play(track, status, token));
        started();
        await Task.Delay(Timeout.Infinite, token);
        throw new InvalidOperationException();
    }
}

internal static class OrderTests
{
    private sealed class Session : IPlaybackSession
    {
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => Done.Task;
        public double? PositionSeconds { get; private set; } = 0;
        public double? DurationSeconds => 140;
        public bool CanSeek => true;
        public Task SeekAsync(double seconds, CancellationToken token) { PositionSeconds = seconds; return Task.CompletedTask; }
        public void SetPaused(bool paused) { }
        public void Dispose() { }
    }

    private sealed class Anchor : IAnchoredSession
    {
        public readonly ConcurrentQueue<(string Track, CancellationToken Token)> Encoded = new();
        public TaskCompletionSource<object>? Pending;
        public readonly ConcurrentQueue<(string Track, bool Loop, object? Prepared, TaskCompletionSource<AnchoredOutcome> Done)> Plays = new();
        public Task<object> PrepareAsync(Track track, bool loop, CancellationToken token)
        {
            var pending = Interlocked.Exchange(ref Pending, null);
            Encoded.Enqueue((track.Id, token));
            return pending?.Task ?? Task.FromResult<object>(track.Id);
        }
        public async Task<AnchoredOutcome> PlayAsync(Track track, bool loop, object? prepared, Action<string> status,
            Action started, CancellationToken token)
        {
            var done = new TaskCompletionSource<AnchoredOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            Plays.Enqueue((track.Id, loop, prepared, done));
            started();
            return await done.Task.WaitAsync(token);
        }
    }

    private static async Task Until(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(5000);
        while (!predicate()) await Task.Delay(5, timeout.Token);
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static Track Song(string name) => new("local", name, name, "");

    private static async Task CheckSelection()
    {
        using var queue = new PlaybackQueue((_, _) => Task.FromResult<IPlaybackSession>(new Session()));
        var version = queue.IntentVersion;
        var chosen = Song("A");
        queue.Enqueue(Song("current"));
        queue.Enqueue(chosen);
        queue.Enqueue(Song("B"));
        queue.Enqueue(Song("D"));
        queue.Enqueue(Song("C"));
        var items = queue.Snapshot().Entries;
        var (a, b, d, c) = (items[0].Id, items[1].Id, items[2].Id, items[3].Id);
        bool OrderIs(params long[] ids) => queue.Snapshot().Entries.Select(i => i.Id).SequenceEqual(ids);
        Check(queue.Snapshot().Current?.Id == "current", "idle local enqueue starts playback");
        Check(queue.MoveTo(a, c, true) && OrderIs(b, d, c, a), "move first after last");
        Check(queue.MoveTo(a, b, false) && OrderIs(a, b, d, c), "move last before first");
        Check(queue.MoveTo(a, c, false) && OrderIs(b, d, a, c), "move forward before target");
        Check(queue.MoveTo(c, b, true) && OrderIs(b, c, d, a), "move backward after target");
        queue.Remove(c);
        Check(!queue.MoveTo(c, b, false) && !queue.MoveTo(b, c, true) && !queue.MoveTo(b, b, false) &&
            !queue.MoveTo(b, d, false) && !queue.PlayQueued(c) && OrderIs(b, d, a) &&
            queue.IntentVersion == version, "list edits and stale drops do not change playback intent");

        var original = queue.Snapshot().CurrentItem!.Id;
        var results = await Task.WhenAll(Task.Run(() => queue.PlayQueued(a)), Task.Run(() => queue.PlayQueued(a)));
        Check(results.Count(ok => ok) == 1 && queue.Snapshot().Current == chosen && OrderIs(b, d, original) &&
            queue.IntentVersion == version + 1 && !queue.TryPlayNow(Song("late"), version), "consume only the selected row once");
        queue.SetOrder(PlayOrder.RepeatAll);
        Check(queue.PlayQueued(d) && OrderIs(b, original, a), "selected repeat-all item rotates the previous item once");
        queue.Next();
        Check(queue.Snapshot().Current?.Id == "B" && OrderIs(original, a, d), "next preserves remaining order and identities");
    }

    private static async Task CheckAnchoredSelection()
    {
        var late = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var anchor = new Anchor { Pending = late };
        using var queue = new PlaybackQueue((_, _) => throw new InvalidOperationException());
        queue.EnableAnchored(anchor);
        queue.Enqueue(Song("B"));
        queue.Enqueue(Song("C"));
        queue.Enqueue(Song("D"));
        var items = queue.Snapshot().Entries;
        Check(queue.Snapshot().State == PlaybackState.Idle, "anchored enqueue waits for explicit playback");
        queue.PlayNow(Song("A"));
        await Until(() => anchor.Encoded.Count == 1);
        Check(queue.MoveTo(items[1].Id, items[0].Id, false), "replace anchored head");
        await Until(() => anchor.Encoded.Count == 2);
        Check(anchor.Encoded.First().Token.IsCancellationRequested && anchor.Encoded.Last().Track == "C", "cancel old encoder");
        late.SetResult("stale B");
        Check(queue.MoveTo(items[2].Id, items[0].Id, false) && !anchor.Encoded.Last().Token.IsCancellationRequested,
            "tail reorder retains head preparation");
        Check(queue.PlayQueued(items[2].Id), "select non-head row");
        await Until(() => anchor.Encoded.Count == 3);
        Check(anchor.Plays.Last() is { Track: "D", Prepared: null } && anchor.Encoded.ElementAt(1).Token.IsCancellationRequested,
            "a different track never uses the old payload");
        Check(queue.PlayQueued(items[1].Id), "select prepared head");
        await Until(() => anchor.Plays.Count == 3);
        Check(anchor.Plays.Last() is { Track: "C", Prepared: "C" }, "selected head reuses matching preparation");
        queue.SetOrder(PlayOrder.RepeatOne);
        Check(queue.PlayQueued(items[0].Id), "select during repeat one");
        await Until(() => anchor.Plays.Last() is { Track: "B", Loop: true });
        Check(queue.Snapshot().Entries.Length == 2 && queue.Snapshot().Entries.All(x => x.Played) &&
            !queue.Contains(Song("A")) && anchor.Plays.Last().Prepared == null, "manual selection applies single repeat without keeping unqueued PlayNow track");
    }

    private static async Task CheckIntent()
    {
        var sessions = new ConcurrentQueue<Session>();
        using var queue = new PlaybackQueue((_, _) =>
        {
            var session = new Session();
            sessions.Enqueue(session);
            return Task.FromResult<IPlaybackSession>(session);
        });
        var download = Song("download");
        void Invalidates(Action command)
        {
            var before = queue.IntentVersion;
            command();
            Check(queue.IntentVersion == before + 1 && !queue.TryPlayNow(download, before), "new command rejects late download");
        }
        Invalidates(() => queue.PlayNow(Song("A")));
        queue.Enqueue(Song("B"));
        await Until(() => queue.LocalPosition() != null);
        var snapshot = queue.Snapshot();
        var version = queue.IntentVersion;
        sessions.First().Done.SetResult();
        await Until(() => queue.LocalPosition()?.Track.Id == "B");
        queue.Next(snapshot.RunId);
        Check(!queue.PlayQueued(snapshot.Entries.Single().Id) && queue.IntentVersion == version,
            "natural advance and stale selection preserve download intent");
        var accepted = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => queue.TryPlayNow(download, version))));
        Check(accepted.Count(ok => ok) == 1 && queue.IntentVersion == version + 1 && queue.Snapshot().Current == download,
            "only one download can claim an intent");
        await Until(() => queue.LocalPosition()?.Track == download);
        Invalidates(() => queue.TogglePause());
        Invalidates(() => queue.SetOrder(PlayOrder.RepeatOne));
        Invalidates(() => queue.Next());
        Invalidates(() => queue.Stop());
        Invalidates(() => queue.UsePlayer(true));
        Invalidates(() => queue.UsePlayer(true, true));
        queue.Enqueue(Song("C"));
        version = queue.IntentVersion;
        Check(!queue.TryPlayNow(download, version) && !queue.PlayQueued(queue.Snapshot().Entries[0].Id) &&
            queue.IntentVersion == version && queue.Snapshot() is { Current: null, Entries.Length: 2 }, "external player rejects selection and keeps only queued entries");
        Invalidates(() => queue.EnableAnchored(new Anchor()));
        Invalidates(queue.DisableAnchored);
        queue.Dispose();
        Check(!queue.TryPlayNow(download, queue.IntentVersion), "disposed queue rejects late downloads");
    }

    private static async Task CheckEnqueueAt()
    {
        using var queue = new PlaybackQueue((_, _) => Task.FromResult<IPlaybackSession>(new Session()));
        Check(queue.EnqueueAt(Song("A"), 0) == null && queue.Snapshot().Current?.Id == "A", "idle EnqueueAt starts playback");
        var b = queue.EnqueueAt(Song("B"), 0);
        var c = queue.EnqueueAt(Song("C"), 99);
        var m = queue.EnqueueAt(Song("M"), 1);
        var h = queue.EnqueueAt(Song("H"), -5);
        Check(b.HasValue && c.HasValue && m.HasValue && h.HasValue &&
            queue.Snapshot().Entries.Select(x => x.Track.Id).SequenceEqual(["H", "B", "M", "C"]),
            "EnqueueAt inserts at exact clamped positions");
        queue.SetOrder(PlayOrder.Shuffle);
        var exact = queue.EnqueueAt(Song("Exact"), 2);
        Check(exact.HasValue && queue.Snapshot().Entries[2].Id == exact.Value, "explicit drop respects exact slot during shuffle");

        var anchor = new Anchor();
        using var anchored = new PlaybackQueue((_, _) => throw new InvalidOperationException());
        anchored.EnableAnchored(anchor);
        var q1 = anchored.EnqueueAt(Song("Q1"), 0);
        Check(q1.HasValue && anchored.Snapshot() is { State: PlaybackState.Idle, Entries.Length: 1 }, "anchored EnqueueAt waits for trigger");
        anchored.PlayNow(Song("Now"));
        await Until(() => anchor.Encoded.Count == 1);
        Check(anchor.Encoded.First().Track == "Q1", "prepares initial head");
        var q0 = anchored.EnqueueAt(Song("Q0"), 0);
        await Until(() => anchor.Encoded.Count == 2);
        Check(q0.HasValue && anchor.Encoded.First().Token.IsCancellationRequested && anchor.Encoded.Last().Track == "Q0",
            "inserting at anchored head cancels old preparation and encodes new head");
        var q2 = anchored.EnqueueAt(Song("Q2"), 2);
        Check(q2.HasValue && !anchor.Encoded.Last().Token.IsCancellationRequested &&
            anchored.Snapshot().Entries.Select(x => x.Track.Id).SequenceEqual(["Q0", "Q1", "Q2"]),
            "inserting after head preserves preparation");

        anchored.UsePlayer(true, true);
        var ext = anchored.EnqueueAt(Song("Ext"), 0);
        Check(ext.HasValue && anchored.Snapshot() is { External: true, Current: null }, "external EnqueueAt never starts local playback");
    }

    private static async Task CheckRotation(PlayOrder order)
    {
        var anchor = new Anchor();
        using var queue = new PlaybackQueue((_, _) => throw new InvalidOperationException());
        queue.EnableAnchored(anchor);
        foreach (var title in new[] { "A", "B", "C" }) queue.Enqueue(Song(title));
        queue.SetOrder(order);
        var initial = queue.Snapshot().Entries;
        queue.Next();
        for (var i = 0; i < initial.Length; i++)
        {
            await Until(() => anchor.Plays.Count == i + 1 && queue.Snapshot().State == PlaybackState.Playing);
            var snapshot = queue.Snapshot();
            var id = initial[i].Id;
            Check(snapshot.CurrentItem?.Id == id && snapshot.Count == 3 &&
                snapshot.Entries.Select(x => x.Id).SequenceEqual(initial.Skip(i + 1).Concat(initial.Take(i)).Select(x => x.Id)),
                $"{order}: current is pinned exactly once and previous tracks rotate to the tail");
            queue.Remove(id);
            Check(!queue.MoveTo(id, snapshot.Entries[0].Id, false) && !queue.PlayQueued(id) && queue.Snapshot().Count == 3,
                "pinned row cannot be moved, consumed twice or removed");
            if (i > 0) Check((string?)anchor.Plays.Last().Prepared == initial[i].Track.Id, "advance consumes the correct SCD");
            if (i < 2 || order == PlayOrder.RepeatAll) await Until(() => anchor.Encoded.Count == i + 1);
            else Check(snapshot.Status != "正在预生成下一首 SCD…" && anchor.Encoded.Count == 2, "no preparation for played entries");
            anchor.Plays.Last().Done.SetResult(AnchoredOutcome.Completed);
        }
        if (order != PlayOrder.RepeatAll)
        {
            await Until(() => queue.Snapshot().State == PlaybackState.Idle);
            var finished = queue.Snapshot();
            Check(finished.Count == 3 && finished.Entries.All(x => x.Played) && anchor.Plays.Count == 3 &&
                finished.Entries.Select(x => x.Id).SequenceEqual(initial.Select(x => x.Id)), "one pass ends with queue intact");
            queue.Next();
        }
        await Until(() => anchor.Plays.Count == 4);
        Check(queue.Snapshot().CurrentItem?.Id == initial[0].Id && queue.Snapshot().Entries.All(x => !x.Played),
            "repeat all or explicit restart begins the next round");
        anchor.Plays.Last().Done.SetResult(AnchoredOutcome.Interrupted);
        await Until(() => queue.Snapshot().Interrupted);
        Check(queue.Snapshot().CurrentItem?.Id == initial[0].Id && queue.Snapshot().Count == 3,
            "interruption keeps the same entry pinned");
    }

    private static async Task CheckUniqueTracks()
    {
        using var queue = new PlaybackQueue((_, _) => Task.FromResult<IPlaybackSession>(new Session()));
        var file = Song(@"C:\Music\Demo.mp3");
        var alias = file with { Id = @"c:\music\DEMO.mp3", Title = "New title" };
        var other = file with { Id = @"D:\Music\Demo.mp3" };
        Check(queue.Enqueue(file) && !queue.Enqueue(alias) && queue.EnqueueAt(alias, 0) == null &&
            queue.Snapshot().Count == 1, "current local file cannot be added twice");
        Check(queue.Enqueue(other), "different files sharing a title remain distinct");
        var remote = new Track("provider", "123", "Demo", "", new OnlineSong("test", 128, "one", "https://example.org/a"));
        var quality = remote with { Online = new OnlineSong("test", 320, "two"), Title = "Updated" };
        var downloaded = Song($@"C:\Music\Demo [320-{remote.LyricKey[^20..]}].mp3");
        var added = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => queue.Enqueue(remote))));
        Check(added.Count(x => x) == 1 && !queue.Enqueue(quality) && !queue.Enqueue(downloaded) &&
            queue.EnqueueAt(remote, 0) == null && queue.Snapshot().Count == 3, "atomic add, quality, cache and local download deduplication");
        Check(queue.Enqueue(remote with { SourceId = "other" }) &&
            queue.Enqueue(remote with { Online = remote.Online! with { Platform = "other" } }), "recording IDs are scoped by provider and platform");
        var before = queue.Snapshot();
        var id = before.Entries.Single(x => x.Track == remote).Id;
        Check(queue.TryPlayNow(downloaded, queue.IntentVersion) && queue.Snapshot().CurrentItem?.Id == id &&
            queue.Snapshot().Current == downloaded && queue.Snapshot().Count == before.Count, "downloaded playback reuses queued identity");
        queue.PlayNow(quality);
        Check(queue.Snapshot().CurrentItem?.Id == id && !queue.Enqueue(alias) && !queue.Enqueue(remote) &&
            queue.Snapshot().Count == before.Count, "replay, pinned and played rows do not duplicate");
        queue.PlayNow(alias);
        Check(queue.Snapshot().CurrentItem?.Id == before.CurrentItem!.Id && queue.Snapshot().Count == before.Count,
            "direct playback of a played track restores its row");
        queue.Remove(id);
        Check(!queue.Contains(downloaded) && queue.Enqueue(downloaded) && !queue.Enqueue(remote), "remove releases the recording for re-add");
        queue.Stop();
        Check(!queue.Enqueue(file) && queue.Snapshot().State == PlaybackState.Idle, "stopped queue rejects duplicate without restarting");
        Console.WriteLine("PASS: unique queue membership for direct, batch, drag, download, replay and concurrent requests");
    }

    private static async Task CheckCurrentActions()
    {
        using var queue = new PlaybackQueue((_, _) => Task.FromResult<IPlaybackSession>(new Session()));
        queue.Enqueue(Song("A"));
        queue.Enqueue(Song("B"));
        await Until(() => queue.Snapshot().CanPause);
        var first = queue.Snapshot();
        queue.TogglePause(first.RunId);
        Check(queue.Snapshot() is { State: PlaybackState.Paused, CanPause: true }, "menu pause");
        queue.TogglePause(first.RunId);
        Check(queue.Snapshot().State == PlaybackState.Playing, "menu resume");
        queue.SetOrder(PlayOrder.RepeatOne);
        queue.RemoveCurrent(first.RunId);
        await Until(() => queue.LocalPosition()?.Track.Id == "B");
        queue.Stop(first.RunId);
        queue.TogglePause(first.RunId);
        queue.RemoveCurrent(first.RunId);
        Check(queue.Snapshot() is { Current.Id: "B", Count: 1, State: PlaybackState.Playing } && !queue.Contains(Song("A")),
            "removal bypasses repeat one and stale menu events are ignored");
        queue.Stop(queue.Snapshot().RunId);
        Check(queue.Snapshot() is { Count: 1, Current: null }, "stop retains the row");
        queue.Remove(queue.Snapshot().Entries[0].Id);
        var anchor = new Anchor();
        int disabled = 0;
        queue.EnableAnchored(anchor, _ => { Interlocked.Increment(ref disabled); return Task.CompletedTask; });
        queue.SetOrder(PlayOrder.RepeatAll);
        queue.PlayNow(Song("A"));
        queue.Enqueue(Song("B"));
        await Until(() => anchor.Encoded.Any(x => x.Track == "B"));
        Check(!queue.Snapshot().ShowPause && !queue.Enqueue(Song("B")), "active anchor has no pause button");
        queue.RemoveCurrent(queue.Snapshot().RunId);
        await Until(() => anchor.Plays.Count == 2);
        Check(anchor.Plays.Last() is { Track: "B", Prepared: "B" } && queue.Snapshot().Count == 1 &&
            !queue.Contains(Song("A")), "remove uses prepared successor without rotating the removed track");
        anchor.Plays.Last().Done.SetResult(AnchoredOutcome.Interrupted);
        await Until(() => queue.Snapshot().Interrupted);
        Check(queue.Snapshot().CanPause, "interrupted anchor exposes the timeline replay control");
        queue.RemoveCurrent(queue.Snapshot().RunId);
        await Until(() => Volatile.Read(ref disabled) == 1);
        Check(queue.Snapshot() is { Count: 0, State: PlaybackState.Idle, HasNext: false } && !queue.Contains(Song("B")),
            "remove sole repeat-all entry stops and disables anchored replacement");
        Console.WriteLine("PASS: guarded current menu pause, resume, stop, remove, anchored preparation and last-track cleanup");
    }

    private static async Task CheckManualOnlyQueue()
    {
        var sessions = new ConcurrentQueue<Session>();
        using var queue = new PlaybackQueue((_, _) =>
        {
            var session = new Session();
            sessions.Enqueue(session);
            return Task.FromResult<IPlaybackSession>(session);
        });

        // Direct PlayNow does not add to queue; switching drops the unqueued track cleanly.
        queue.PlayNow(Song("T1"));
        await Until(() => queue.LocalPosition()?.Track.Id == "T1");
        var snap = queue.Snapshot();
        Check(snap is { Current.Id: "T1", PinnedItem: null, Count: 0, Entries.Length: 0, HasNext: false } &&
            !queue.Contains(Song("T1")), "direct PlayNow stays out of queue");

        queue.PlayNow(Song("T2"));
        await Until(() => queue.LocalPosition()?.Track.Id == "T2");
        snap = queue.Snapshot();
        Check(snap is { Current.Id: "T2", PinnedItem: null, Count: 0, Entries.Length: 0 } &&
            !queue.Contains(Song("T1")) && !queue.Contains(Song("T2")), "switching away from unqueued track leaves queue empty");

        // Stopping an unqueued track does not leave it in the queue.
        queue.Stop();
        Check(queue.Snapshot() is { State: PlaybackState.Idle, Current: null, Count: 0, Entries.Length: 0 },
            "stop does not keep unqueued track in queue");

        // RepeatAll with an empty queue does not loop or report HasNext for an unqueued track.
        queue.SetOrder(PlayOrder.RepeatAll);
        queue.PlayNow(Song("T3"));
        await Until(() => queue.LocalPosition()?.Track.Id == "T3");
        Check(queue.Snapshot() is { Current.Id: "T3", Count: 0, HasNext: false }, "RepeatAll does not treat unqueued track as queue");
        sessions.Last().Done.SetResult();
        await Until(() => queue.Snapshot().State == PlaybackState.Idle);
        Check(queue.Snapshot() is { Count: 0, Entries.Length: 0 }, "unqueued track finishing under RepeatAll does not enter queue");

        // RepeatOne still repeats an unqueued track without adding it to the queue.
        queue.SetOrder(PlayOrder.RepeatOne);
        queue.PlayNow(Song("T4"));
        await Until(() => queue.LocalPosition()?.Track.Id == "T4");
        var t4Run = queue.LocalPosition()!.Id;
        sessions.Last().Done.SetResult();
        await Until(() => queue.LocalPosition() is { Track.Id: "T4" } pos && pos.Id != t4Run);
        Check(queue.Snapshot() is { Current.Id: "T4", PinnedItem: null, Count: 0, Entries.Length: 0 } && !queue.Contains(Song("T4")),
            "RepeatOne loops unqueued track without adding it to queue");

        // Manually enqueuing the currently playing unqueued track promotes it to pinned without restarting playback.
        var promotedRun = queue.LocalPosition()!.Id;
        Check(queue.Enqueue(Song("T4")), "manual enqueue of currently playing unqueued track succeeds");
        Check(queue.LocalPosition()?.Id == promotedRun && queue.Contains(Song("T4")) &&
            queue.Snapshot() is { Current.Id: "T4", PinnedItem.Track.Id: "T4", Count: 1, Entries.Length: 0 },
            "promoting active track pins it without interrupting playback");

        // Playing another unqueued track keeps manually enqueued T4 in queue, and switching back drops the unqueued track.
        queue.SetOrder(PlayOrder.Sequential);
        queue.PlayNow(Song("Temp"));
        await Until(() => queue.LocalPosition()?.Track.Id == "Temp");
        Check(queue.Snapshot() is { Current.Id: "Temp", PinnedItem: null, Count: 1 } &&
            queue.Snapshot().Entries.Select(x => x.Track.Id).SequenceEqual(["T4"]) && !queue.Contains(Song("Temp")),
            "manually enqueued track remains in queue while unqueued track plays");
        queue.Next();
        await Until(() => queue.LocalPosition()?.Track.Id == "T4");
        Check(queue.Snapshot() is { Current.Id: "T4", PinnedItem.Track.Id: "T4", Count: 1, Entries.Length: 0 } &&
            !queue.Contains(Song("Temp")), "next switches to queued track and drops unqueued track");

        Console.WriteLine("PASS: manual-only queue excludes direct PlayNow tracks on switch/stop/finish and supports promotion");
    }

    public static async Task RunAsync()
    {
        foreach (var order in new[] { PlayOrder.Sequential, PlayOrder.Shuffle, PlayOrder.RepeatAll }) await CheckRotation(order);
        Console.WriteLine("PASS: anchored queue pinning, prepared transitions, finite rounds and repeat all");
        await CheckUniqueTracks();
        await CheckCurrentActions();
        await CheckManualOnlyQueue();
        await CheckSelection();
        await CheckAnchoredSelection();
        await CheckEnqueueAt();
        await CheckIntent();
        var sessions = new ConcurrentQueue<Session>();
        using var queue = new PlaybackQueue((_, _) =>
        {
            var session = new Session();
            sessions.Enqueue(session);
            return Task.FromResult<IPlaybackSession>(session);
        });
        queue.Enqueue(Song("A"));
        queue.Enqueue(Song("B"));
        await Until(() => queue.LocalPosition() != null);
        var first = queue.LocalPosition()!;
        queue.TogglePause();
        queue.UsePlayer(true);
        await queue.SeekAsync(first.Id, 32.5);
        Check(queue.LocalPosition() is { Seconds: 32.5, Playing: false, Epoch: 2 } && sessions.Count == 1, "preserve paused player on mode change");
        queue.TogglePause();
        queue.SetOrder(PlayOrder.RepeatOne);
        sessions.First().Done.SetResult();
        await Until(() => queue.LocalPosition() is { } c && c.Id != first.Id);
        Check(queue.Snapshot() is { Current.Id: "A", Entries.Length: 1 }, "single repeat preserves queue");
        await queue.SeekAsync(first.Id, 90);
        queue.Next(first.Id);
        Check(queue.LocalPosition() is { Seconds: 0, Track.Id: "A" }, "reject stale seek and next");
        queue.SetOrder(PlayOrder.RepeatAll);
        sessions.Last().Done.SetResult();
        await Until(() => queue.LocalPosition()?.Track.Id == "B");
        Check(queue.Snapshot().Entries.Single().Track.Id == "A", "repeat all rotates");
        queue.UsePlayer(true, true);
        queue.Enqueue(Song("C"));
        queue.PlayNow(Song("D"));
        Check(queue.Snapshot() is { External: true, Current: null, Entries.Length: 3 }, "external playback never starts local output");
        queue.UsePlayer(false);
        queue.SetOrder(PlayOrder.Shuffle);
        var ids = queue.Snapshot().Entries.Select(t => t.Id).ToArray();
        Check(ids.Distinct().Count() == 3, "shuffle preserves queue items");
        foreach (var id in ids) queue.Remove(id);
        queue.SetOrder(PlayOrder.Sequential);
        queue.SetScdLoop(false);
        var anchor = new Anchor();
        queue.EnableAnchored(anchor);
        queue.PlayNow(Song("A"));
        queue.Enqueue(Song("B"));
        queue.Enqueue(Song("C"));
        await Until(() => anchor.Encoded.Any(e => e.Track == "B"));
        queue.Move(queue.Snapshot().Entries[1].Id, -1);
        await Until(() => anchor.Encoded.Any(e => e.Track == "C"));
        Check(anchor.Plays.Count == 1, "no early publish");
        anchor.Plays.First().Done.SetResult(AnchoredOutcome.Completed);
        await Until(() => anchor.Plays.Count == 2);
        var second = anchor.Plays.Last();
        Check(second is { Track: "C", Loop: false, Prepared: "C" }, "prepared item follows reorder");
        second.Done.SetResult(AnchoredOutcome.Interrupted);
        await Until(() => queue.Snapshot().Interrupted);
        Check(queue.Snapshot() is { State: PlaybackState.Paused, Current.Id: "C", Entries.Length: 1 } && !queue.Contains(Song("A")), "anchor interruption retains current without keeping unqueued track");
        queue.SetOrder(PlayOrder.RepeatOne);
        Check(anchor.Plays.Count == 2, "no restart while interrupted");
        queue.TogglePause();
        await Until(() => anchor.Plays.Count == 3);
        Check(anchor.Plays.Last() is { Track: "C", Loop: true }, "resume re-applies loop flag");
        queue.Next();
        await Until(() => anchor.Plays.Count == 4);
        Check(anchor.Plays.Last() is { Track: "B", Loop: true }, "manual skip breaks repeat");
        queue.Stop();
        Console.WriteLine("PASS: queue drops, exact selection, download intents, seek identity, modes, shuffle, repeats, SCD preparation and interruption");
    }
}

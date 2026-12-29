using System.Collections.Concurrent;
using DJstudio.Core.Audio;
using DJstudio.Core.Mods;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using static DJstudio.Core.Playback.AnchoredOutcome;

internal static class ActionPresetTests
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("ActionPresetTests failed: " + reason);
    }

    private sealed class LoopTestAnchor : IAnchoredSession
    {
        public readonly ConcurrentQueue<(string Track, bool Loop)> Prepared = new();
        public readonly ConcurrentQueue<(string Track, bool Loop, object? Payload, Func<bool> CanAdvance, Func<bool> CanWait, TaskCompletionSource<AnchoredOutcome> Done)> Plays = new();

        public Task<object> PrepareAsync(Track track, bool loop, CancellationToken token)
        {
            Prepared.Enqueue((track.Id, loop));
            return Task.FromResult<object>((track.Id, loop));
        }

        public Task<AnchoredOutcome> PlayAsync(Track track, bool loop, object? prepared, Action<string> status, Action started, CancellationToken token) =>
            PlayAsync(track, loop, prepared, status, started, () => false, () => false, token);

        public async Task<AnchoredOutcome> PlayAsync(Track track, bool loop, object? prepared, Action<string> status,
            Action started, Func<bool> canAdvance, Func<bool> canWaitForNext, CancellationToken token)
        {
            var done = new TaskCompletionSource<AnchoredOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            Plays.Enqueue((track.Id, loop, prepared, canAdvance, canWaitForNext, done));
            started();
            return await done.Task.WaitAsync(token);
        }
    }

    private static Track Song(string id) => new("local", id, id, "");

    private static async Task Until(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(5000);
        while (!predicate()) await Task.Delay(5, timeout.Token);
    }

    public static async Task RunAsync()
    {
        CheckPresetStoreAndMigration();
        CheckSelfManagedModFilterAndDiff();
        CheckLoopingMonitorAdvanceAndLastTrackWait();
        await CheckDecoupledScdLoopInQueueAsync();
        Console.WriteLine("PASS: action presets, migration, Penumbra temp diff, looping SCD advance and last-track loop");
    }

    private static void CheckPresetStoreAndMigration()
    {
        var presets = new List<ActionPreset>();
        var activeId = Guid.Empty;
        var changed = ActionPresetStore.EnsureInitialized(
            presets, ref activeId, 187, true, "sound/hurricane.scd", "", 0, "默认");
        Check(changed && presets.Count == 1 && presets[0].IsDefault && presets[0].Id == activeId,
            "legacy settings migrate into default preset");
        Check(presets[0].ActionId == 187 && presets[0].IsEmote && presets[0].ScdPath == "sound/hurricane.scd",
            "migrated default preset preserves action and path");

        // Re-running on clean list produces no changes.
        Check(!ActionPresetStore.EnsureInitialized(presets, ref activeId, 0, false, "", "", 0, "默认"),
            "second EnsureInitialized is idempotent");

        // Dirty-state comparison ignores Id/Name/IsDefault and detects mod option edits.
        var copy = presets[0].Clone();
        copy.Name = "Renamed";
        Check(ActionPresetStore.SameContent(presets[0], copy), "SameContent ignores Name");
        copy.ModAssociations.Add(new PenumbraModAssociation
        {
            ModDirectory = "AzulaGuitar",
            ModName = "Azula Guitar",
            Enabled = true,
            Priority = 20,
            Settings = new Dictionary<string, List<string>> { ["Style"] = ["Electric"] },
        });
        Check(!ActionPresetStore.SameContent(presets[0], copy), "SameContent detects added mod association");

        var copy2 = copy.Clone();
        Check(ActionPresetStore.SameContent(copy, copy2), "Cloned preset with mod associations matches");
        copy2.ModAssociations[0].Settings["Style"] = ["Acoustic"];
        Check(!ActionPresetStore.SameContent(copy, copy2), "SameContent detects changed option value");
        Check(copy.ModAssociations[0].OptionSummary("default") == "Style: Electric", "OptionSummary formats group/option");
    }

    private static void CheckSelfManagedModFilterAndDiff()
    {
        var col1 = Guid.NewGuid();
        var col2 = Guid.NewGuid();
        var selfDir = $"DJstudio-{col1:N}";
        Check(ActionPresetStore.IsSelfManagedModDirectory(selfDir), "detects DJstudio self-managed mod directory");
        Check(ActionPresetStore.IsSelfManagedModDirectory(selfDir.ToLowerInvariant()), "case-insensitive self-managed check");
        Check(!ActionPresetStore.IsSelfManagedModDirectory("DJstudio-Props"), "does not block unrelated third-party mod");
        Check(!ActionPresetStore.IsSelfManagedModDirectory("AzulaGuitar"), "normal mod allowed");

        var normalized = ActionPresetStore.NormalizeAssociations([
            new PenumbraModAssociation { ModDirectory = selfDir, Enabled = true },
            new PenumbraModAssociation { ModDirectory = "ModA", ModName = "Mod A", Enabled = true },
            new PenumbraModAssociation { ModDirectory = "moda", ModName = "Duplicate", Enabled = false },
            new PenumbraModAssociation { ModDirectory = "  ", Enabled = true },
            new PenumbraModAssociation { ModDirectory = "ModB", Enabled = true },
        ]);
        Check(normalized.Count == 2 && normalized[0].ModDirectory == "ModA" && normalized[1].ModDirectory == "ModB",
            "NormalizeAssociations strips self-managed, empty and duplicate entries");

        // ComputeTempRemovals removes mods no longer in the next preset or belonging to another collection.
        var applied = new Dictionary<Guid, HashSet<string>>
        {
            [col1] = new(StringComparer.OrdinalIgnoreCase) { "ModA", "ModOld" },
            [col2] = new(StringComparer.OrdinalIgnoreCase) { "ModC" },
        };
        var removals = ActionPresetStore.ComputeTempRemovals(applied, col1, normalized);
        Check(removals.Count == 2 &&
              removals.Contains((col1, "ModOld")) &&
              removals.Contains((col2, "ModC")),
            "ComputeTempRemovals retains still-linked ModA and removes ModOld and other-collection ModC");
    }

    private static void CheckLoopingMonitorAdvanceAndLastTrackWait()
    {
        static AnchoredVoice LoopSound(double seconds, long id = 6) =>
            new(id, "SONG.scd", seconds, new ScdTiming(10, 0, 10, 0));

        // 1. Looping SCD with a next track in Sequential/Shuffle/RepeatAll advances cleanly at cycleEnd (10s).
        var hasNext = true;
        var canWait = true;
        var m1 = new AnchoredMonitor("song.scd", 0, 5, loop: true, manual: false, expectedEmote: 42, startedAt: 0,
            canAdvance: () => hasNext, canWaitForNext: () => canWait);
        Check(m1.Observe(100, [LoopSound(0.2)], 42) == null, "pass 1 start");
        Check(m1.Observe(200, [LoopSound(0.5)], 42) == null && m1.Heard, "pass 1 progress");
        Check(m1.Observe(9500, [LoopSound(9.5)]) == null, "still before cycleEnd");
        Check(m1.Observe(10100, [LoopSound(10.1)]) == Completed, "looping SCD advances at cycleEnd when next track exists");

        // 2. Last track in Sequential loops past cycleEnd (10s -> 15s -> 22s) and advances immediately once a new track is queued.
        hasNext = false;
        canWait = true;
        var m2 = new AnchoredMonitor("song.scd", 0, 5, loop: true, manual: false, expectedEmote: 42, startedAt: 0,
            canAdvance: () => hasNext, canWaitForNext: () => canWait);
        m2.Observe(100, [LoopSound(0.2)], 42);
        m2.Observe(200, [LoopSound(0.5)], 42);
        Check(m2.Observe(10200, [LoopSound(10.2)]) == null, "last track keeps looping past pass 1");
        Check(m2.Observe(15000, [LoopSound(15.0)]) == null, "last track continues in pass 2");
        hasNext = true; // User adds a new song to the queue while last track is looping!
        Check(m2.Observe(15050, [LoopSound(15.05)]) == Completed, "advances immediately when new track is added during last-track loop");

        // 3. RepeatOne (canWait=false, canAdvance=false) loops forever; switching to Sequential mid-pass 2 finishes current pass cleanly.
        hasNext = false;
        canWait = false;
        var m3 = new AnchoredMonitor("song.scd", 0, 5, loop: true, manual: false, expectedEmote: 42, startedAt: 0,
            canAdvance: () => hasNext, canWaitForNext: () => canWait);
        m3.Observe(100, [LoopSound(0.2)], 42);
        m3.Observe(200, [LoopSound(0.5)], 42);
        Check(m3.Observe(10500, [LoopSound(10.5)]) == null, "RepeatOne keeps looping past pass 1");
        hasNext = true;
        canWait = true; // User switched from RepeatOne to Sequential mid-pass 2.
        Check(m3.Observe(12000, [LoopSound(12.0)]) == null, "finishes current pass 2 without cutting mid-song");
        Check(m3.Observe(20100, [LoopSound(20.1)]) == Completed, "advances cleanly at end of pass 2");
    }

    private static async Task CheckDecoupledScdLoopInQueueAsync()
    {
        var anchor = new LoopTestAnchor();
        using var queue = new PlaybackQueue((_, _) => throw new InvalidOperationException());
        Check(queue.ScdLoop, "ScdLoop defaults to true");
        queue.EnableAnchored(anchor);
        queue.Enqueue(Song("A"));
        queue.Enqueue(Song("B"));
        queue.Next();

        await Until(() => anchor.Plays.Count == 1 && anchor.Prepared.Count == 1);
        var playA = anchor.Plays.Last();
        Check(playA.Track == "A" && playA.Loop, "Sequential defaults to Loop=true SCD");
        Check(anchor.Prepared.Last() == ("B", true), "next track B is pre-encoded with Loop=true");
        Check(playA.CanAdvance() && playA.CanWait(), "Sequential with B queued allows advance");

        // Switching across Sequential / Shuffle / RepeatAll / RepeatOne does not turn off ScdLoop or restart active looping track.
        queue.SetOrder(PlayOrder.Shuffle);
        queue.SetOrder(PlayOrder.RepeatAll);
        queue.SetOrder(PlayOrder.RepeatOne);
        Check(queue.ScdLoop && anchor.Plays.Count == 1 && !playA.CanAdvance() && !playA.CanWait(),
            "RepeatOne does not restart already-looping SCD and disables advance");
        queue.SetOrder(PlayOrder.Sequential);
        Check(queue.ScdLoop && anchor.Plays.Count == 1 && playA.CanAdvance(),
            "leaving RepeatOne preserves ScdLoop=true and re-enables advance");

        // Natural completion of A advances to B (last track in queue).
        playA.Done.SetResult(Completed);
        await Until(() => anchor.Plays.Count == 2);
        var playB = anchor.Plays.Last();
        Check(playB.Track == "B" && playB.Loop && !playB.CanAdvance() && playB.CanWait(),
            "last track B stays looping and waits for newly queued tracks");

        // Adding C flips CanAdvance() to true and pre-encodes C.
        queue.Enqueue(Song("C"));
        await Until(() => anchor.Prepared.Any(p => p.Track == "C"));
        Check(playB.CanAdvance(), "enqueueing C while B loops triggers CanAdvance()");
        playB.Done.SetResult(Completed);
        await Until(() => anchor.Plays.Count == 3);
        Check(anchor.Plays.Last() is { Track: "C", Loop: true }, "switches to newly queued C");

        // Manually turning ScdLoop off re-applies as Loop=false, while RepeatOne forces Loop=true and restores Loop=false afterwards.
        queue.SetScdLoop(false);
        await Until(() => anchor.Plays.Count == 4);
        Check(!queue.ScdLoop && anchor.Plays.Last() is { Track: "C", Loop: false }, "manual ScdLoop=false encodes non-looping SCD");
        queue.SetOrder(PlayOrder.RepeatOne);
        await Until(() => anchor.Plays.Count == 5);
        Check(!queue.ScdLoop && anchor.Plays.Last() is { Track: "C", Loop: true }, "RepeatOne forces Loop=true even when ScdLoop=false");
        queue.SetOrder(PlayOrder.Sequential);
        await Until(() => anchor.Plays.Count == 6);
        Check(!queue.ScdLoop && anchor.Plays.Last() is { Track: "C", Loop: false }, "leaving RepeatOne restores manual ScdLoop=false");

        // RefreshAnchoredOptions cancels stale preparation and reapplies the currently playing anchored track.
        queue.Enqueue(Song("D"));
        await Until(() => anchor.Prepared.Any(p => p.Track == "D"));
        var preparedBefore = anchor.Prepared.Count;
        queue.RefreshAnchoredOptions();
        await Until(() => anchor.Plays.Count == 7 && anchor.Prepared.Count > preparedBefore);
        Check(anchor.Plays.Last() is { Track: "C", Loop: false }, "RefreshAnchoredOptions reapplies current anchored track and re-prepares next");
    }
}

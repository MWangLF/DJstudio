using DJstudio.Core.Sources;

namespace DJstudio.Core.Playback;

public enum PlaybackState { Idle, Loading, Playing, Paused }
public enum PlaybackMode { Local, Anchored, Pulsar }
public enum PlayOrder { Sequential, Shuffle, RepeatAll, RepeatOne }
public sealed record QueueItem(long Id, Track Track, bool Played = false, bool InQueue = true);
public sealed record PlaybackClock(long Id, long Epoch, Track Track, double? Seconds, double? Duration,
    bool Playing, bool CanSeek, string? WavePath);
public sealed record PlaybackSnapshot(PlaybackState State, PlaybackMode Mode, QueueItem? CurrentItem,
    QueueItem[] Entries, string? Error, string? Status = null, PlayOrder Order = PlayOrder.Sequential,
    bool External = false, bool Interrupted = false, long RunId = 0)
{
    public Track? Current => CurrentItem?.Track;
    public QueueItem? PinnedItem => CurrentItem is { InQueue: true } item ? item : null;
    public int Count => Entries.Length + (CurrentItem is { InQueue: true } ? 1 : 0);
    public bool HasNext => Entries.Length > 0 || Order == PlayOrder.RepeatAll && CurrentItem is { InQueue: true };
    public bool ShowPause => Mode != PlaybackMode.Anchored || Interrupted;
    public bool CanPause => ShowPause && State is PlaybackState.Playing or PlaybackState.Paused;
}

public interface IPlaybackSession : IDisposable
{
    Task Completion { get; }
    double? PositionSeconds { get; }
    double? DurationSeconds => null;
    string? WavePath => null;
    bool CanSeek => false;
    Task SeekAsync(double seconds, CancellationToken token) => Task.CompletedTask;
    void SetPaused(bool paused);
}

public sealed class PlaybackQueue(Func<Track, CancellationToken, Task<IPlaybackSession>> open) : IDisposable
{
    private sealed class Run(long id, QueueItem item, IAnchoredSession? anchor, bool loop)
    {
        public readonly long Id = id;
        public QueueItem Item = item;
        public readonly IAnchoredSession? Anchor = anchor;
        public readonly bool Loop = loop;
        public readonly CancellationTokenSource Cancellation = new();
        public Task Cancelled = Task.CompletedTask;
        public IPlaybackSession? Session;
        public bool Active, Paused, Interrupted;
        public long Epoch;
    }

    private sealed class Preparation(QueueItem item, IAnchoredSession anchor, bool loop)
    {
        private readonly CancellationTokenSource cancel = new();
        public readonly QueueItem Item = item;
        public readonly bool Loop = loop;
        public Task<object> Result { get; private set; } = null!;

        public void Start() => Result = Task.Run(() => anchor.PrepareAsync(Item.Track, Loop, cancel.Token), cancel.Token);

        // A superseded encoder may finish after cancellation. Its result still belongs to this work item.
        public async Task ReleaseAsync()
        {
            try
            {
                await cancel.CancelAsync().ConfigureAwait(false);
                if (await Result.ConfigureAwait(false) is IDisposable owned) owned.Dispose();
            }
            catch (Exception) { /* Discarded results cannot affect the next playback session. */ }
            finally { cancel.Dispose(); }
        }
    }

    private readonly object sync = new();
    private readonly List<QueueItem> entries = [];
    // Includes the pinned row and the played tail. Rotation never changes membership.
    private readonly Dictionary<string, long> recordings = new(StringComparer.OrdinalIgnoreCase);
    private Task worker = Task.CompletedTask;
    private Run? current;
    private Preparation? preparing;
    private CancellationTokenSource? cleanup;
    private PlaybackMode mode;
    private PlayOrder order;
    private bool scdLoop = true;
    private IAnchoredSession? anchored;
    private Func<CancellationToken, Task>? anchoredStop;
    private long nextId, intentVersion;
    private bool disposed, external;
    private LocalizedText error, status;

    // A download may outlive a run. Only newer playback commands invalidate its intent.
    public long IntentVersion { get { lock (sync) return intentVersion; } }
    public bool ScdLoop { get { lock (sync) return scdLoop; } }
    private bool EffectiveAnchoredLoop => order == PlayOrder.RepeatOne || scdLoop;

    public PlaybackClock? LocalPosition() => LocalPosition(out _);

    public PlaybackClock? LocalPosition(out PlaybackMode currentMode)
    {
        lock (sync)
        {
            currentMode = mode;
            if (current is not { Session: { } session } run || session.Completion.IsCompleted) return null;
            return new(run.Id, run.Epoch, run.Item.Track, session.PositionSeconds, session.DurationSeconds,
                !run.Paused, session.CanSeek, session.WavePath);
        }
    }

    public PlaybackSnapshot Snapshot()
    {
        lock (sync)
        {
            var state = current switch
            {
                null => PlaybackState.Idle,
                { Interrupted: true } or { Paused: true } => PlaybackState.Paused,
                { Active: true } => PlaybackState.Playing,
                _ => PlaybackState.Loading,
            };
            var message = preparing?.Result.Status switch
            {
                TaskStatus.RanToCompletion => I18n.T("queue.scd_ready"),
                TaskStatus.Faulted => I18n.T("queue.scd_failed"),
                not null => I18n.T("queue.scd_preparing"),
                _ => status.IsEmpty ? null : status.Resolve(),
            };
            return new(state, mode, current?.Item, [..entries], error.IsEmpty ? null : error.Resolve(), message, order, external,
                current?.Interrupted == true, current?.Id ?? 0);
        }
    }

    public void SetOrder(PlayOrder value)
    {
        if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
        lock (sync)
        {
            if (disposed || value == order) return;
            intentVersion++;
            order = value;
            if (order == PlayOrder.RepeatAll || current == null && NextIndex() < 0) ResetRound();
            if (order == PlayOrder.Shuffle)
            {
                // Keep the finished portion at the back when shuffling mid-round.
                var played = entries.Where(item => item.Played).ToArray();
                entries.RemoveAll(item => item.Played);
                for (var i = entries.Count - 1; i > 0; i--)
                {
                    int j = Random.Shared.Next(i + 1);
                    (entries[i], entries[j]) = (entries[j], entries[i]);
                }
                entries.AddRange(played);
            }
            // A running SCD's loop flag is encoded in the file. Reapply only when that flag changes.
            if (current is { Anchor: not null, Interrupted: false } run && run.Loop != EffectiveAnchoredLoop)
            {
                StopCurrent();
                Start(run.Item);
            }
            else RefreshPreparation();
        }
    }

    public void SetScdLoop(bool value)
    {
        lock (sync)
        {
            if (disposed || value == scdLoop) return;
            intentVersion++;
            var prevEffective = EffectiveAnchoredLoop;
            scdLoop = value;
            if (current is { Anchor: not null, Interrupted: false } run && run.Loop != EffectiveAnchoredLoop)
            {
                StopCurrent();
                Start(run.Item);
            }
            else if (prevEffective != EffectiveAnchoredLoop)
            {
                CancelPreparation();
                RefreshPreparation();
            }
        }
    }

    public void RefreshAnchoredOptions()
    {
        lock (sync)
        {
            if (disposed || mode != PlaybackMode.Anchored || anchored == null) return;
            intentVersion++;
            CancelPreparation();
            if (current is { Anchor: not null, Interrupted: false } run)
            {
                StopCurrent();
                Start(run.Item);
            }
            else
            {
                RefreshPreparation();
            }
        }
    }

    public void RefreshAnchoredPreparation()
    {
        lock (sync)
        {
            if (disposed || mode != PlaybackMode.Anchored || anchored == null) return;
            CancelPreparation();
            RefreshPreparation();
        }
    }

    public void EnableAnchored(IAnchoredSession session, Func<CancellationToken, Task>? stop = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (sync)
        {
            if (disposed) return;
            intentVersion++;
            KeepCurrent();
            CancelCleanup();
            mode = PlaybackMode.Anchored;
            external = false;
            anchored = session;
            anchoredStop = stop;
            error = status = null;
        }
    }

    public void DisableAnchored() => UsePlayer(false);

    public void UsePlayer(bool pulsar, bool followExternal = false)
    {
        lock (sync)
        {
            if (disposed) return;
            var nextMode = pulsar ? PlaybackMode.Pulsar : PlaybackMode.Local;
            var nextExternal = pulsar && followExternal;
            if (mode != nextMode || external != nextExternal) intentVersion++;
            if (mode == PlaybackMode.Anchored || followExternal) KeepCurrent();
            CancelCleanup();
            mode = nextMode;
            external = nextExternal;
            anchored = null;
            anchoredStop = null;
            error = status = null;
        }
    }

    public bool Contains(Track track)
    {
        lock (sync) return recordings.ContainsKey(MusicDownload.RecordingKey(track));
    }

    public bool Enqueue(Track track) => TryInsert(track, null, out _);

    public long? EnqueueAt(Track track, int index)
    {
        TryInsert(track, index, out var insertedId);
        return insertedId;
    }

    private bool TryInsert(Track track, int? index, out long? insertedId)
    {
        lock (sync)
        {
            insertedId = null;
            if (disposed) return false;
            var key = MusicDownload.RecordingKey(track);
            if (recordings.ContainsKey(key)) return false;
            if (current is { Item.InQueue: false } active &&
                string.Equals(MusicDownload.RecordingKey(active.Item.Track), key, StringComparison.OrdinalIgnoreCase))
            {
                active.Item = active.Item with { InQueue = true };
                recordings.Add(key, active.Item.Id);
                RefreshPreparation();
                return true;
            }
            var item = new QueueItem(++nextId, track);
            recordings.Add(key, item.Id);
            if (index == null)
            {
                var end = entries.FindLastIndex(entry => !entry.Played) + 1;
                index = order == PlayOrder.Shuffle ? Random.Shared.Next(end + 1) : end;
            }
            entries.Insert(Math.Clamp(index.Value, 0, entries.Count), item);
            if (mode != PlaybackMode.Anchored && !external && current == null) Advance();
            else RefreshPreparation();
            if (current?.Item.Id != item.Id) insertedId = item.Id;
            return true;
        }
    }

    public void PlayNow(Track track) => PlayNowCore(track, null);

    public bool TryPlayNow(Track track, long expectedVersion) => PlayNowCore(track, expectedVersion);

    private bool PlayNowCore(Track track, long? expectedVersion)
    {
        lock (sync)
        {
            if (disposed || external || expectedVersion.HasValue && expectedVersion.Value != intentVersion) return false;
            var key = MusicDownload.RecordingKey(track);
            var inQueue = recordings.TryGetValue(key, out var id);
            if (inQueue && current?.Item.Id != id)
            {
                var index = entries.FindIndex(entry => entry.Id == id);
                // A direct play may request a different quality or the downloaded copy.
                if (entries[index].Track != track)
                {
                    if (preparing?.Item.Id == id) CancelPreparation();
                    entries[index] = entries[index] with { Track = track };
                }
                SkipTo(index);
                return true;
            }
            if (!inQueue) id = ++nextId;
            intentVersion++;
            if (current != null && (!inQueue || current.Item.Id != id)) Rotate(current.Item);
            StopCurrent();
            CancelCleanup();
            error = status = null;
            Start(new(id, track, Played: false, InQueue: inQueue));
            return true;
        }
    }

    public bool PlayQueued(long id)
    {
        lock (sync)
        {
            if (disposed || external) return false;
            var index = entries.FindIndex(item => item.Id == id);
            if (index < 0) return false;
            SkipTo(index);
            return true;
        }
    }

    public void Next(long? expectedRun = null)
    {
        lock (sync)
        {
            if (disposed || external || expectedRun.HasValue && expectedRun.Value != (current?.Id ?? 0)) return;
            SkipTo();
        }
    }

    private void SkipTo(int? selected = null, bool keepCurrent = true)
    {
        intentVersion++;
        if (entries.Count > 0 && NextIndex() < 0) ResetRound();
        if (keepCurrent && current != null) Rotate(current.Item);
        var prepared = TakePreparation();
        StopCurrent();
        CancelCleanup();
        error = status = null;
        Advance(prepared, selected);
    }

    public void Stop(long? expectedRun = null) => EndCurrent(expectedRun, remove: false);

    public void RemoveCurrent(long expectedRun) => EndCurrent(expectedRun, remove: true);

    private void EndCurrent(long? expectedRun, bool remove)
    {
        lock (sync)
        {
            if (disposed || expectedRun.HasValue && current?.Id != expectedRun) return;
            if (remove)
            {
                if (current == null) return;
                if (current.Item.InQueue) recordings.Remove(MusicDownload.RecordingKey(current.Item.Track));
                if (entries.Count != 0)
                {
                    SkipTo(keepCurrent: false);
                    return;
                }
                StopCurrent();
            }
            else KeepCurrent();
            intentVersion++;
            CancelCleanup();
            status = null;
            if (mode != PlaybackMode.Anchored || anchoredStop is not { } disable) return;
            var active = cleanup = new CancellationTokenSource();
            var preceding = worker;
            error = LocalizedText.Empty;
            status = I18n.L("action.disabling");
            worker = Task.Run(async () =>
            {
                LocalizedText failure = default;
                try
                {
                    await preceding.ConfigureAwait(false);
                    active.Token.ThrowIfCancellationRequested();
                    await disable(active.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (active.IsCancellationRequested) { }
                catch (Exception ex) { failure = I18n.L("queue.disable_failed", ex.Message); }
                lock (sync)
                {
                    if (cleanup == active)
                    {
                        cleanup = null;
                        error = failure;
                        status = failure.IsEmpty ? I18n.L("queue.disabled_done") : LocalizedText.Empty;
                    }
                    active.Dispose();
                }
            });
        }
    }

    public void TogglePause(long? expectedRun = null)
    {
        lock (sync)
        {
            if (disposed || current == null || expectedRun.HasValue && current.Id != expectedRun) return;
            if (current.Interrupted)
            {
                intentVersion++;
                var item = current.Item;
                StopCurrent();
                error = status = null;
                Start(item);
                return;
            }
            if (current.Session is not { } session) return;
            try
            {
                session.SetPaused(!current.Paused);
                intentVersion++;
                current.Paused = !current.Paused;
                current.Epoch++;
            }
            catch (Exception ex) { error = $"{current.Item.Track.Title}：{ex.Message}"; }
        }
    }

    public void SetPaused(bool paused, long? expectedRun = null)
    {
        lock (sync)
        {
            if (disposed || current == null || expectedRun.HasValue && current.Id != expectedRun) return;
            if (current.Interrupted || current.Session is not { } session || current.Paused == paused) return;
            try
            {
                session.SetPaused(paused);
                intentVersion++;
                current.Paused = paused;
                current.Epoch++;
            }
            catch (Exception ex) { error = $"{current.Item.Track.Title}：{ex.Message}"; }
        }
    }

    public async Task SeekAsync(long runId, double seconds)
    {
        Run run;
        IPlaybackSession session;
        CancellationToken token;
        lock (sync)
        {
            if (!double.IsFinite(seconds) || current is not { Session: { CanSeek: true } player } active ||
                active.Id != runId || player.DurationSeconds is not double duration || !double.IsFinite(duration) || duration <= 0) return;
            run = active;
            session = player;
            seconds = Math.Clamp(seconds, 0, duration);
            token = run.Cancellation.Token;
        }
        try
        {
            await session.SeekAsync(seconds, token).ConfigureAwait(false);
            lock (sync) if (current == run) run.Epoch++;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { lock (sync) if (current == run) error = I18n.L("queue.seek_failed", ex.Message); }
    }

    public void Remove(long id)
    {
        lock (sync)
        {
            var index = entries.FindIndex(item => item.Id == id);
            if (index < 0) return;
            recordings.Remove(MusicDownload.RecordingKey(entries[index].Track));
            entries.RemoveAt(index);
            RefreshPreparation();
        }
    }

    public void Move(long id, int direction)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        lock (sync)
        {
            var index = entries.FindIndex(item => item.Id == id);
            var target = index + direction;
            if (index >= 0 && target >= 0 && target < entries.Count)
                (entries[index], entries[target]) = (entries[target], entries[index] with { Played = false });
            RefreshPreparation();
        }
    }

    public bool MoveTo(long id, long targetId, bool after)
    {
        lock (sync)
        {
            if (disposed || id == targetId) return false;
            var source = entries.FindIndex(item => item.Id == id);
            var target = entries.FindIndex(item => item.Id == targetId);
            if (source < 0 || target < 0) return false;

            // The target moves left when removing an earlier item.
            if (source < target) target--;
            if (after) target++;
            if (source == target) return false;
            var item = entries[source];
            entries.RemoveAt(source);
            entries.Insert(target, item with { Played = false });
            RefreshPreparation();
            return true;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            StopCurrent();
            CancelCleanup();
            entries.Clear();
            recordings.Clear();
        }
    }

    private void KeepCurrent()
    {
        if (current is { Item.InQueue: true }) entries.Insert(0, current.Item);
        StopCurrent();
    }

    // Completed rows remain selectable. Only RepeatAll feeds them straight back into playback.
    private void Rotate(QueueItem item)
    {
        if (!item.InQueue) return;
        entries.Add(item with { Played = order != PlayOrder.RepeatAll });
    }

    private int NextIndex() => entries.FindIndex(item => !item.Played);

    private void ResetRound()
    {
        for (var i = 0; i < entries.Count; i++)
            if (entries[i].Played) entries[i] = entries[i] with { Played = false };
    }

    private void StopCurrent()
    {
        CancelPreparation();
        if (current is not { } run) return;
        current = null;
        if (!run.Interrupted) run.Cancelled = run.Cancellation.CancelAsync();
    }

    private void CancelCleanup()
    {
        if (cleanup is not { } active) return;
        cleanup = null;
        _ = active.CancelAsync();
    }

    private void CancelPreparation()
    {
        if (preparing == null) return;
        _ = preparing.ReleaseAsync();
        preparing = null;
    }

    private void RefreshPreparation()
    {
        if (current is not { Active: true, Anchor: { } anchor, Interrupted: false } run) return;
        if (order == PlayOrder.RepeatOne || !anchor.CanPrepare)
        {
            CancelPreparation();
            return;
        }
        var targetLoop = EffectiveAnchoredLoop;
        var index = NextIndex();
        var next = index >= 0 ? entries[index] : order == PlayOrder.RepeatAll && run.Item.InQueue && (entries.Count > 0 || !targetLoop) ? run.Item : null;
        if (preparing?.Item.Id == next?.Id && preparing?.Loop == targetLoop) return;
        CancelPreparation();
        if (next == null) return;
        preparing = new(next, anchor, targetLoop);
        preparing.Start();
    }

    private bool CanAdvanceAnchored(Run run)
    {
        lock (sync)
        {
            if (current != run || order == PlayOrder.RepeatOne) return false;
            if (NextIndex() >= 0) return true;
            return order == PlayOrder.RepeatAll && entries.Count > 0;
        }
    }

    private bool CanWaitForNextAnchored(Run run)
    {
        lock (sync) return current == run && order != PlayOrder.RepeatOne;
    }

    private Preparation? TakePreparation()
    {
        var result = preparing;
        preparing = null;
        return result;
    }

    private void Advance(Preparation? prepared = null, int? selected = null)
    {
        var index = selected ?? NextIndex();
        if (prepared != null && (index < 0 || prepared.Item.Id != entries[index].Id || prepared.Loop != EffectiveAnchoredLoop))
        {
            _ = prepared.ReleaseAsync();
            prepared = null;
        }
        if (index < 0) return;
        var item = entries[index];
        entries.RemoveAt(index);
        Start(item.Played ? item with { Played = false } : item, prepared);
    }

    private void Start(QueueItem item, Preparation? prepared = null)
    {
        var preceding = worker;
        var run = new Run(++nextId, item, anchored, EffectiveAnchoredLoop);
        current = run;
        worker = Task.Run(() => PlayAsync(run, preceding, prepared));
    }

    private async Task PlayAsync(Run run, Task preceding, Preparation? prepared)
    {
        string? failure = null;
        bool interrupted = false;
        IPlaybackSession? session = null;
        var track = run.Item.Track;
        var token = run.Cancellation.Token;
        try
        {
            await preceding.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (run.Anchor is { } anchor)
            {
                object? payload = null;
                if (prepared != null)
                {
                    try { payload = await prepared.Result.WaitAsync(token).ConfigureAwait(false); }
                    catch (Exception) when (!token.IsCancellationRequested) { /* Normal publish retries once. */ }
                }
                token.ThrowIfCancellationRequested();
                var outcome = await anchor.PlayAsync(track, run.Loop, payload, message =>
                {
                    lock (sync) if (current == run) status = message;
                }, () =>
                {
                    lock (sync)
                    {
                        if (current != run) return;
                        run.Active = true;
                        RefreshPreparation();
                    }
                }, () => CanAdvanceAnchored(run), () => CanWaitForNextAnchored(run), token).ConfigureAwait(false);
                bool repeatOne;
                lock (sync) repeatOne = order == PlayOrder.RepeatOne;
                interrupted = outcome == AnchoredOutcome.Interrupted || (run.Loop && repeatOne);
            }
            else
            {
                session = await open(track, token).ConfigureAwait(false);
                lock (sync)
                {
                    if (current == run)
                    {
                        run.Session = session;
                        run.Active = true;
                    }
                }
                await session.Completion.WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { failure = $"{track.Title}：{ex.Message}"; }
        finally
        {
            if (prepared != null) _ = prepared.ReleaseAsync();
            lock (sync) run.Session = null;
            try { session?.Dispose(); }
            catch (Exception ex) { failure ??= $"{track.Title}：{ex.Message}"; }
            Task cancelled;
            lock (sync)
            {
                if (current == run)
                {
                    if (failure != null) error = failure;
                    status = LocalizedText.Empty;
                    if (interrupted)
                    {
                        CancelPreparation();
                        run.Interrupted = true;
                        status = I18n.L("queue.paused_unconfirmed");
                    }
                    else
                    {
                        current = null;
                        if (failure != null && run.Anchor != null)
                        {
                            CancelPreparation();
                            if (run.Item.InQueue)
                            {
                                if (prepared != null) entries.Insert(0, run.Item);
                                else recordings.Remove(MusicDownload.RecordingKey(run.Item.Track));
                            }
                        }
                        else if (failure == null && order == PlayOrder.RepeatOne) Start(run.Item);
                        else
                        {
                            if (failure == null) Rotate(run.Item);
                            else if (run.Item.InQueue) recordings.Remove(MusicDownload.RecordingKey(run.Item.Track));
                            Advance(TakePreparation());
                        }
                    }
                }
                cancelled = run.Cancelled;
            }
            try { await cancelled.ConfigureAwait(false); }
            catch (AggregateException) { }
            run.Cancellation.Dispose();
        }
    }
}

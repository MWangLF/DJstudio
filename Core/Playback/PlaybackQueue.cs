using DJstudio.Core.Sources;

namespace DJstudio.Core.Playback;

public enum PlaybackState { Idle, Loading, Playing, Paused }
public enum PlaybackMode { Local, Anchored }
public sealed record QueueItem(long Id, Track Track);
public sealed record PlaybackSnapshot(
    PlaybackState State,
    PlaybackMode Mode,
    Track? Current,
    QueueItem[] Upcoming,
    string? Error,
    string? Status = null);

public interface IPlaybackSession : IDisposable
{
    Task Completion { get; }
    double? PositionSeconds { get; }
    double? DurationSeconds => null;
    void SetPaused(bool paused);
}

public sealed class PlaybackQueue(Func<Track, CancellationToken, Task<IPlaybackSession>> open) : IDisposable
{
    private sealed class Run(Track track, PlaybackMode mode, Func<Track, Action<string>, CancellationToken, Task<string>>? anchored)
    {
        public Track Track { get; } = track;
        public PlaybackMode Mode { get; } = mode;
        public Func<Track, Action<string>, CancellationToken, Task<string>>? Anchored { get; } = anchored;
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Cancelled { get; set; } = Task.CompletedTask;
        public IPlaybackSession? Session { get; set; }
        public bool AnchoredActive { get; set; }
        public bool Paused { get; set; }
    }

    private sealed class CleanupRun
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Cancelled { get; set; } = Task.CompletedTask;
    }

    private readonly object sync = new();
    private readonly List<QueueItem> upcoming = [];
    private Task worker = Task.CompletedTask;
    private Run? current;
    private CleanupRun? cleanup;
    private PlaybackMode mode = PlaybackMode.Local;
    private Func<Track, Action<string>, CancellationToken, Task<string>>? anchoredPlay;
    private Func<CancellationToken, Task>? anchoredStop;
    private long nextId;
    private bool disposed;
    private string? error;
    private string? status;

    public (Track Track, double? Seconds, double? Duration)? LocalPosition()
    {
        lock (sync)
        {
            if (current is not { Mode: PlaybackMode.Local, Session: { } session } || session.Completion.IsCompleted)
                return null;
            return (current.Track, session.PositionSeconds, session.DurationSeconds);
        }
    }

    public PlaybackSnapshot Snapshot()
    {
        lock (sync)
        {
            var state = current switch
            {
                null => PlaybackState.Idle,
                { Mode: PlaybackMode.Anchored, AnchoredActive: true } => PlaybackState.Playing,
                { Mode: PlaybackMode.Anchored } => PlaybackState.Loading,
                { Session: null } => PlaybackState.Loading,
                { Paused: true } => PlaybackState.Paused,
                _ => PlaybackState.Playing,
            };
            return new(state, mode, current?.Track, [..upcoming], error, status);
        }
    }

    public void EnableAnchored(
        Func<Track, Action<string>, CancellationToken, Task<string>> play,
        Func<CancellationToken, Task>? stop = null)
    {
        ArgumentNullException.ThrowIfNull(play);
        lock (sync)
        {
            if (disposed)
                return;
            StopCurrent();
            CancelCleanup();
            mode = PlaybackMode.Anchored;
            anchoredPlay = play;
            anchoredStop = stop;
            error = null;
            status = null;
        }
    }

    public void DisableAnchored()
    {
        lock (sync)
        {
            if (disposed)
                return;
            StopCurrent();
            CancelCleanup();
            mode = PlaybackMode.Local;
            anchoredPlay = null;
            anchoredStop = null;
            error = null;
            status = null;
        }
    }

    public void Enqueue(Track track)
    {
        lock (sync)
        {
            if (disposed)
                return;
            upcoming.Add(new(++nextId, track));
            if (mode == PlaybackMode.Local && current is null)
                Advance();
        }
    }

    public void PlayNow(Track track)
    {
        lock (sync)
        {
            if (disposed)
                return;
            StopCurrent();
            CancelCleanup();
            error = null;
            status = null;
            Start(track);
        }
    }

    public void Next()
    {
        lock (sync)
        {
            if (disposed)
                return;
            StopCurrent();
            CancelCleanup();
            error = null;
            status = null;
            Advance();
        }
    }

    public void Stop()
    {
        lock (sync)
        {
            if (disposed)
                return;
            StopCurrent();
            if (mode == PlaybackMode.Anchored && anchoredStop is { } disable)
            {
                CancelCleanup();
                var active = new CleanupRun();
                cleanup = active;
                var preceding = worker;
                error = null;
                status = "正在停用动作替换…";
                worker = Task.Run(() => RunStopAsync(disable, active, preceding));
            }
            else
            {
                CancelCleanup();
                status = null;
            }
        }
    }

    public void TogglePause()
    {
        lock (sync)
        {
            if (mode == PlaybackMode.Anchored || current?.Session is not { } session)
                return;
            try
            {
                session.SetPaused(!current.Paused);
                current.Paused = !current.Paused;
            }
            catch (Exception ex)
            {
                error = $"{current.Track.Title}：{ex.Message}";
            }
        }
    }

    public void Remove(long id)
    {
        lock (sync)
            upcoming.RemoveAll(item => item.Id == id);
    }

    public void Move(long id, int direction)
    {
        if (direction is not (-1 or 1))
            throw new ArgumentOutOfRangeException(nameof(direction));
        lock (sync)
        {
            var index = upcoming.FindIndex(item => item.Id == id);
            var target = index + direction;
            if (index >= 0 && target >= 0 && target < upcoming.Count)
                (upcoming[index], upcoming[target]) = (upcoming[target], upcoming[index]);
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            StopCurrent();
            CancelCleanup();
            upcoming.Clear();
        }
    }

    private void StopCurrent()
    {
        if (current is not { } run)
            return;
        current = null;
        run.Cancelled = run.Cancellation.CancelAsync();
    }

    private void CancelCleanup()
    {
        if (cleanup is not { } active)
            return;
        cleanup = null;
        active.Cancelled = active.Cancellation.CancelAsync();
    }

    private void Advance()
    {
        if (upcoming.Count == 0)
            return;
        var item = upcoming[0];
        upcoming.RemoveAt(0);
        Start(item.Track);
    }

    private void Start(Track track)
    {
        var preceding = worker;
        var run = new Run(track, mode, mode == PlaybackMode.Anchored ? anchoredPlay : null);
        current = run;
        worker = Task.Run(() => PlayAsync(run, preceding));
    }

    private void SetStatus(Run run, string message)
    {
        lock (sync)
        {
            if (current == run)
                status = message;
        }
    }

    private async Task PlayAsync(Run run, Task preceding)
    {
        string? failure = null;
        IPlaybackSession? session = null;
        try
        {
            await preceding.ConfigureAwait(false);
            var token = run.Cancellation.Token;
            token.ThrowIfCancellationRequested();
            if (run.Mode == PlaybackMode.Anchored)
            {
                var doneStatus = await run.Anchored!(run.Track, message => SetStatus(run, message), token).ConfigureAwait(false);
                lock (sync)
                {
                    if (current == run)
                    {
                        run.AnchoredActive = true;
                        status = doneStatus;
                    }
                }
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            }
            else
            {
                session = await open(run.Track, token).ConfigureAwait(false);
                lock (sync)
                {
                    if (current == run)
                        run.Session = session;
                }
                await session.Completion.WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            failure = $"{run.Track.Title}：{ex.Message}";
        }
        finally
        {
            lock (sync)
                run.Session = null;
            try { session?.Dispose(); }
            catch (Exception ex) { failure ??= $"{run.Track.Title}：{ex.Message}"; }

            Task cancelled;
            lock (sync)
            {
                if (current == run)
                {
                    current = null;
                    error = failure ?? error;
                    if (run.Mode == PlaybackMode.Anchored)
                        status = null;
                    else
                        Advance();
                }
                cancelled = run.Cancelled;
            }
            try { await cancelled.ConfigureAwait(false); }
            catch (AggregateException) { }
            run.Cancellation.Dispose();
        }
    }

    private async Task RunStopAsync(Func<CancellationToken, Task> disable, CleanupRun active, Task preceding)
    {
        string? failure = null;
        string? doneStatus = null;
        try
        {
            await preceding.ConfigureAwait(false);
            var token = active.Cancellation.Token;
            token.ThrowIfCancellationRequested();
            await disable(token).ConfigureAwait(false);
            doneStatus = "已停用后续动作替换。";
        }
        catch (OperationCanceledException) when (active.Cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            failure = $"停用动作替换失败：{ex.Message}";
        }
        finally
        {
            Task cancelled;
            lock (sync)
            {
                if (cleanup == active)
                {
                    cleanup = null;
                    if (failure is not null)
                    {
                        error = failure;
                        status = null;
                    }
                    else if (doneStatus is not null)
                    {
                        status = doneStatus;
                    }
                }
                cancelled = active.Cancelled;
            }
            try { await cancelled.ConfigureAwait(false); }
            catch (AggregateException) { }
            active.Cancellation.Dispose();
        }
    }
}

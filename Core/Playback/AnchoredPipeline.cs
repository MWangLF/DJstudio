using DJstudio.Core.Sources;

namespace DJstudio.Core.Playback;

public enum AnchoredOutcome { Completed, Interrupted }

public interface IAnchoredSession
{
    Task<object> PrepareAsync(Track track, bool loop, CancellationToken token);
    Task<AnchoredOutcome> PlayAsync(Track track, bool loop, object? prepared, Action<string> status,
        Action started, CancellationToken token);
}

public interface IAnchoredPlaybackSteps<TActor>
{
    Task<TActor> ValidateAsync(CancellationToken token);
    Task PublishAsync(Track track, TActor actor, CancellationToken token);
    Task RedrawAsync(TActor actor, CancellationToken token);
    Task TriggerAsync(TActor actor, CancellationToken token);
}

public static class AnchoredPipeline
{
    public static async Task<string> RunAsync<TActor>(
        Track track,
        IAnchoredPlaybackSteps<TActor> steps,
        Action<string>? reportStatus,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(steps);

        token.ThrowIfCancellationRequested();
        reportStatus?.Invoke($"正在检查动作解锁 · {track.Title}");
        var actor = await steps.ValidateAsync(token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        reportStatus?.Invoke($"正在转换并发布 · {track.Title}");
        await steps.PublishAsync(track, actor, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        reportStatus?.Invoke($"正在等待 Penumbra 重绘 · {track.Title}");
        await steps.RedrawAsync(actor, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        reportStatus?.Invoke($"正在触发动作 · {track.Title}");
        await steps.TriggerAsync(actor, token).ConfigureAwait(false);

        return $"已替换并触发动作 · {track.Title}";
    }
}

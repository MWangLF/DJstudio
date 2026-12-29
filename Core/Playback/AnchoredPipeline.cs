using DJstudio.Core.Sources;

namespace DJstudio.Core.Playback;

public enum AnchoredOutcome { Completed, Interrupted }

public interface IAnchoredSession
{
    bool CanPrepare => true;
    Task<object> PrepareAsync(Track track, bool loop, CancellationToken token);
    Task<AnchoredOutcome> PlayAsync(Track track, bool loop, object? prepared, Action<string> status,
        Action started, CancellationToken token);
    Task<AnchoredOutcome> PlayAsync(Track track, bool loop, object? prepared, Action<string> status,
        Action started, Func<bool> canAdvance, Func<bool> canWaitForNext, CancellationToken token) =>
        PlayAsync(track, loop, prepared, status, started, token);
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
        reportStatus?.Invoke(I18n.T("pipeline.check_unlock", track.Title));
        var actor = await steps.ValidateAsync(token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        reportStatus?.Invoke(I18n.T("pipeline.convert_publish", track.Title));
        await steps.PublishAsync(track, actor, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        reportStatus?.Invoke(I18n.T("pipeline.wait_redraw", track.Title));
        await steps.RedrawAsync(actor, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        reportStatus?.Invoke(I18n.T("pipeline.trigger_action", track.Title));
        await steps.TriggerAsync(actor, token).ConfigureAwait(false);

        return I18n.T("pipeline.done", track.Title);
    }
}

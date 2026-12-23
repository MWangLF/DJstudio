using Dalamud.Plugin.Services;
using DJstudio.Core;
using DJstudio.Core.Audio;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using DJstudio.Game;
using DJstudio.Penumbra;

namespace DJstudio.Audio;

internal sealed class AnchoredSession(
    AnchoredBinding binding,
    AnchoredAction action,
    ActionReplacement replacement,
    PenumbraPublisher publisher,
    IPluginLog log,
    CharacterMusic music) : IAnchoredSession
{
    private AnchoredBinding WithLoop(bool loop) => binding with
    {
        SoundOptions = (binding.SoundOptions ?? new ScdSoundOptions()) with { Loop = loop },
    };

    public Task<object> PrepareAsync(Track track, bool loop, CancellationToken token) =>
        replacement.PrepareAsync(WithLoop(loop), track, token);

    public async Task<AnchoredOutcome> PlayAsync(Track track, bool loop, object? prepared, Action<string> status,
        Action started, CancellationToken token)
    {
        var steps = new AnchoredPlaybackSteps(WithLoop(loop), action, replacement, publisher, log, music, prepared);
        await AnchoredPipeline.RunAsync(track, steps, status, token).ConfigureAwait(false);
        using var watch = steps.Observation!;
        token.ThrowIfCancellationRequested();
        status(I18n.T(steps.TriggeredAction ? "common.playing" : "audio.manual_trigger"));
        started();
        if (await watch.Heard.WaitAsync(token).ConfigureAwait(false))
        {
            if (!steps.TriggeredAction) status(I18n.T("common.playing"));
            await steps.RememberPlaybackAsync(token).ConfigureAwait(false);
        }
        var outcome = await watch.Finished.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (outcome == AnchoredOutcome.Interrupted)
            log.Information("DJstudio 锚定队列暂停：{Reason}", watch.InterruptionReason ?? "角色音乐采样已结束");
        return outcome;
    }
}

internal sealed class AnchoredPlaybackSteps(
    AnchoredBinding binding,
    AnchoredAction action,
    ActionReplacement replacement,
    PenumbraPublisher publisher,
    IPluginLog log,
    CharacterMusic music,
    object? prepared) : IAnchoredPlaybackSteps<ActorSnapshot>
{
    private ActionReplacement.PublishedMusic? published;
    private Func<CancellationToken, Task>? remember;
    public CharacterMusic.Observation? Observation { get; private set; }
    public bool TriggeredAction { get; private set; }

    internal async Task RememberPlaybackAsync(CancellationToken token)
    {
        if (Interlocked.Exchange(ref remember, null) is not { } update) return;
        try { await update(token).ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            log.Warning(ex, "DJstudio anchored cache update failed");
        }
    }

    public async Task<ActorSnapshot> ValidateAsync(CancellationToken token)
    {
        try
        {
            return await action.ValidateAndCaptureAsync(binding, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warning(ex, "DJstudio anchored validate failed");
            throw;
        }
    }

    public async Task PublishAsync(Track track, ActorSnapshot actor, CancellationToken token)
    {
        try
        {
            byte[]? timelineBytes = null;
            if (binding.TimelinePath is not null)
                timelineBytes = await replacement.BuildTimelineBytesAsync(binding.TimelinePath, binding.ScdPath, token).ConfigureAwait(false);

            (published, remember) = await replacement.PublishAnchoredAsync(
                track, binding, actor, prepared, timelineBytes, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warning(ex, "DJstudio anchored publish failed");
            throw;
        }
    }

    public async Task RedrawAsync(ActorSnapshot actor, CancellationToken token)
    {
        try
        {
            await publisher.RedrawLocalAsync(
                binding.CollectionId,
                actor.ObjectId,
                actor.ObjectIndex,
                actor.Address,
                binding.ScdPath,
                token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warning(ex, "DJstudio anchored redraw failed");
            throw;
        }
    }

    public async Task TriggerAsync(ActorSnapshot actor, CancellationToken token)
    {
        try
        {
            var baseline = music.LatestInstance;
            if (published == null || !ReferenceEquals(replacement.LastPublished, published))
                throw new InvalidOperationException(I18n.T("audio.err_superseded"));
            TriggeredAction = await action.TriggerAsync(binding, actor, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Observation = music.Observe(actor, published, binding, baseline);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warning(ex, "DJstudio anchored trigger failed");
            throw;
        }
    }
}

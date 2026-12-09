using Dalamud.Plugin.Services;
using DJstudio.Core.Audio;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using DJstudio.Game;
using DJstudio.Penumbra;

namespace DJstudio.Audio;

internal sealed class AnchoredPlaybackSteps(
    AnchoredBinding binding,
    AnchoredAction action,
    ActionReplacement replacement,
    PenumbraPublisher publisher,
    IPluginLog log) : IAnchoredPlaybackSteps<ActorSnapshot>
{
    public bool TriggeredAction { get; private set; }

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

            await replacement.PublishAsync(
                track,
                binding.ScdPath,
                binding.AudioIndex,
                binding.CollectionId,
                actor.ObjectId,
                actor.ObjectIndex,
                actor.Address,
                token,
                binding.TimelinePath,
                timelineBytes,
                binding.SoundOptions).ConfigureAwait(false);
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
            TriggeredAction = await action.TriggerAsync(binding, actor, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warning(ex, "DJstudio anchored trigger failed");
            throw;
        }
    }
}

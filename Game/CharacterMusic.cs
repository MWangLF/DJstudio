using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using DJstudio.Audio;
using DJstudio.Core;
using DJstudio.Core.Audio;
using DJstudio.Core.Playback;
using DJstudio.Penumbra;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Sound;

namespace DJstudio.Game;

internal sealed class CharacterMusic(IClientState client, IObjectTable objects, ActionSoundCatalog actions,
    PenumbraPublisher publisher, ActionReplacement replacement, IPluginLog log) : IDisposable
{
    private sealed record Metadata(ScdTiming? Timing, ActionSoundCatalog.MusicCue? Cue);
    private sealed class Voice(long instance, int id, nint resource, int sound, string file)
    {
        public readonly long Instance = instance;
        public volatile ScdTiming? Timing;
        public readonly long FirstSeen = Environment.TickCount64;
        public readonly int Id = id;
        public readonly nint Resource = resource;
        public readonly int Sound = sound;
        public readonly string File = file;
        public readonly bool IsMod = Path.IsPathFullyQualified(file) && file[1] == ':' && file.EndsWith(".scd", StringComparison.OrdinalIgnoreCase);
        public CancellationTokenSource? Cancel;
        public Task<Metadata>? Metadata;
        public string? Title;
    }

    // A slot is reusable. Only retain identity values, never a dereferenceable sound pointer.
    private readonly Voice?[] voices = new Voice?[256];
    private readonly SemaphoreSlim reader = new(1, 1);
    private (ulong Object, nint Address, uint Territory) actor;
    private long nextWarning;
    private long nextInstance;
    private Observation? observation;
    private volatile bool disposed;
    internal long LatestInstance => Interlocked.Read(ref nextInstance);

    // Only the Framework thread samples native data. Waiters receive asynchronous notifications,
    // never references to the pool, the mutable frame or a character pointer to dereference.
    internal sealed class Observation(CharacterMusic owner, ActorSnapshot expected, ActionReplacement.PublishedMusic published,
        AnchoredBinding binding, long baseline, Func<bool>? canAdvance = null, Func<bool>? canWaitForNext = null) : IDisposable
    {
        private readonly AnchoredMonitor monitor = new(published.File, published.AudioIndex, baseline,
            binding.SoundOptions?.Loop == true, binding.ActionId <= 0, binding.IsEmote ? binding.ActionId : 0,
            Environment.TickCount64, canAdvance, canWaitForNext);
        private readonly TaskCompletionSource<bool> heard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<AnchoredOutcome> finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<bool> Heard => heard.Task;
        internal Task<AnchoredOutcome> Finished => finished.Task;
        internal string? InterruptionReason => monitor.InterruptionReason;
        internal readonly List<AnchoredVoice> Voices = [];

        internal void Sample(ActionReplacement.PublishedMusic? current, int objectIndex, int emote)
        {
            var result = monitor.Observe(Environment.TickCount64, CollectionsMarshal.AsSpan(Voices), emote,
                objectIndex == expected.ObjectIndex && ReferenceEquals(current, published) &&
                owner.actor == (expected.ObjectId, expected.Address, expected.TerritoryType));
            if (monitor.Heard) heard.TrySetResult(true);
            if (result.HasValue) Finish(result.Value);
        }

        private void Finish(AnchoredOutcome result)
        {
            Interlocked.CompareExchange(ref owner.observation, null, this);
            heard.TrySetResult(false);
            finished.TrySetResult(result);
        }

        public void Dispose() => Finish(AnchoredOutcome.Interrupted);
    }

    internal Observation Observe(ActorSnapshot expected, ActionReplacement.PublishedMusic published,
        AnchoredBinding binding, long baseline, Func<bool>? canAdvance = null, Func<bool>? canWaitForNext = null)
    {
        var next = new Observation(this, expected, published, binding, baseline, canAdvance, canWaitForNext);
        Interlocked.Exchange(ref observation, next)?.Dispose();
        if (disposed) next.Dispose();
        return next;
    }
    private string? statusKey;
    internal MusicTimeline? Current { get; private set; }
    internal string? Status => statusKey != null ? I18n.T(statusKey) : null;

    internal void Update(IFramework framework)
    {
        try
        {
            Sample();
        }
        catch (Exception ex)
        {
            Clear();
            statusKey = "charmusic.unavail";
            if (Environment.TickCount64 >= nextWarning)
            {
                log.Warning(ex, "无法读取角色音乐时间轴");
                nextWarning = Environment.TickCount64 + 30_000;
            }
        }
    }

    private unsafe void Sample()
    {
        if (!client.IsLoggedIn || objects.LocalPlayer is not { } player || player.Address == 0)
        {
            Clear();
            return;
        }
        var identity = (player.GameObjectId, player.Address, client.TerritoryType);
        if (actor != identity)
        {
            Clear();
            actor = identity;
        }
        var manager = SoundManager.Instance();
        if (manager == null || manager->SoundDataPool == null)
        {
            Clear();
            return;
        }

        var watch = Volatile.Read(ref observation);
        if (watch != null)
        {
            var conditions = Conditions.Instance();
            if (conditions == null || conditions->BetweenAreas || conditions->BetweenAreas51 || conditions->LoggingOut || client.TerritoryType == 0)
            {
                Clear();
                return;
            }
            watch.Voices.Clear();
        }
        var entries = manager->SoundDataPool->Entries;
        var published = replacement.LastPublished;
        var frame = new MusicFrame();
        statusKey = null;
        for (var i = 0; i < Math.Min(entries.Length, voices.Length); i++)
        {
            ref var sound = ref entries[i];
            if (!sound.IsActive || !sound.IsLocalPlayer || sound.IsLoadingSoundResource || sound.VirtualTable == null ||
                sound.SoundResourceHandle == null || sound.SoundNumber > ushort.MaxValue)
            {
                Release(i);
                continue;
            }

            var id = sound.SoundController.SoundId;
            var resource = (nint)sound.SoundResourceHandle;
            var index = (int)sound.SoundNumber;
            var voice = voices[i];
            if (voice != null && (voice.Id != id || voice.Resource != resource || voice.Sound != index))
            {
                Release(i);
                voice = null;
            }
            // A single false IsPlaying sample does not invalidate an otherwise live native identity.
            if (!sound.IsPlaying()) continue;
            if (voice == null)
            {
                var file = sound.GetFileName().ToString().Replace('/', '\\');
                voices[i] = voice = new Voice(Interlocked.Increment(ref nextInstance), id, resource, index, file);
            }
            if (!voice.IsMod)
                continue;

            // The native clock already includes any delay between action dispatch and KeyOn.
            var elapsed = sound.GetElapsedTime();
            var ownFile = published != null && string.Equals(voice.File, published.File, StringComparison.OrdinalIgnoreCase);
            if (voice.Metadata == null)
            {
                // Avoid opening banks for every modded footstep. This never offsets the playhead.
                if (!ownFile && elapsed < .35f && Environment.TickCount64 - voice.FirstSeen < 350)
                    continue;
                voice.Cancel = new CancellationTokenSource();
                var token = voice.Cancel.Token;
                var timelines = ((Character*)player.Address)->Timeline.TimelineSequencer.TimelineIds.ToArray();
                voice.Metadata = Task.Run(() => InspectAsync(voice, timelines, token), token);
            }
            if (watch != null && ownFile)
            {
                var pending = !voice.Metadata.IsCompleted && voice.Timing == null;
                watch.Voices.Add(new AnchoredVoice(voice.Instance, voice.File, elapsed, voice.Timing, pending));
            }
            if (!voice.Metadata.IsCompletedSuccessfully)
            {
                statusKey = "charmusic.reading";
                continue;
            }
            var (timing, cue) = voice.Metadata.Result;
            var track = ownFile && timing?.AudioIndex == published!.AudioIndex ? published.Track : null;
            var title = track?.Title ?? (voice.Title ??= Path.GetFileNameWithoutExtension(voice.File));
            var sourceFile = track?.Online != null ? null : track?.Id ?? voice.File;
            frame.Observe(title, elapsed, timing, cue?.Path, cue?.Frame, index, track != null, sourceFile, track);
        }
        watch?.Sample(replacement.LastPublished, player.ObjectIndex, ((Character*)player.Address)->EmoteController.EmoteId);
        Current = frame.Current;
        if (frame.Ambiguous)
            statusKey = "charmusic.ambiguous";
    }

    private async Task<Metadata> InspectAsync(Voice voice, ushort[] timelines, CancellationToken token)
    {
        var file = voice.File;
        var index = voice.Sound;
        ScdTiming? timing = null;
        try
        {
            await reader.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await using var stream = File.OpenRead(file);
                if (stream.Length is > 0 and <= 134_217_728)
                {
                    var bytes = new byte[stream.Length];
                    await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                    // Cue resolution can involve several IPC round trips. Report timing immediately.
                    voice.Timing = timing = ScdTiming.Read(bytes, index);
                }
            }
            finally { reader.Release(); }

            foreach (var timeline in timelines.Where(t => t != 0).Distinct())
            {
                token.ThrowIfCancellationRequested();
                var cue = await actions.FindPlayingCueAsync(timeline, file, index, publisher, token).ConfigureAwait(false);
                if (cue != null)
                    return new(timing, cue);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { log.Debug(ex, "无法读取动作音乐的完整时间信息"); }
        return new(timing, null);
    }

    private void Release(int slot)
    {
        if (voices[slot] is not { } voice)
            return;
        voices[slot] = null;
        voice.Cancel?.Cancel();
        voice.Cancel?.Dispose();
    }

    private void Clear()
    {
        Interlocked.Exchange(ref observation, null)?.Dispose();
        for (var i = 0; i < voices.Length; i++)
            Release(i);
        Current = null;
        statusKey = null;
    }

    public void Dispose()
    {
        disposed = true;
        Clear();
    }
}

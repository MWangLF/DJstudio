using Dalamud.Plugin.Services;
using DJstudio.Audio;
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
    private sealed class Voice(int id, nint resource, int sound, string file)
    {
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
    internal MusicTimeline? Current { get; private set; }
    internal string? Status { get; private set; }

    internal void Update(IFramework framework)
    {
        try
        {
            Sample();
        }
        catch (Exception ex)
        {
            Clear();
            Status = "暂时无法读取游戏声音";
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

        var entries = manager->SoundDataPool->Entries;
        var published = replacement.LastPublished;
        var frame = new MusicFrame();
        Status = null;
        for (var i = 0; i < Math.Min(entries.Length, voices.Length); i++)
        {
            ref var sound = ref entries[i];
            if (!sound.IsActive || !sound.IsLocalPlayer || sound.IsLoadingSoundResource || sound.VirtualTable == null ||
                sound.SoundResourceHandle == null || sound.SoundNumber > ushort.MaxValue || !sound.IsPlaying())
            {
                Release(i);
                continue;
            }

            var id = sound.SoundController.SoundId;
            var resource = (nint)sound.SoundResourceHandle;
            var index = (int)sound.SoundNumber;
            var voice = voices[i];
            if (voice == null || voice.Id != id || voice.Resource != resource || voice.Sound != index)
            {
                Release(i);
                var file = sound.GetFileName().ToString().Replace('/', '\\');
                voices[i] = voice = new Voice(id, resource, index, file);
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
                var file = voice.File;
                voice.Metadata = Task.Run(() => InspectAsync(file, index, timelines, token), token);
            }
            if (!voice.Metadata.IsCompletedSuccessfully)
            {
                Status = "正在读取角色音乐…";
                continue;
            }
            var (timing, cue) = voice.Metadata.Result;
            var track = ownFile && timing?.AudioIndex == published!.AudioIndex ? published.Track : null;
            var title = track?.Title ?? (voice.Title ??= Path.GetFileNameWithoutExtension(voice.File));
            var sourceFile = track?.Online != null ? null : track?.Id ?? voice.File;
            frame.Observe(title, elapsed, timing, cue?.Path, cue?.Frame, index, track != null, sourceFile, track);
        }
        Current = frame.Current;
        if (frame.Ambiguous)
            Status = "有多条角色音乐同时播放，无法确定主音轨";
    }

    private async Task<Metadata> InspectAsync(string file, int index, ushort[] timelines, CancellationToken token)
    {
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
                    timing = ScdTiming.Read(bytes, index);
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
        for (var i = 0; i < voices.Length; i++)
            Release(i);
        Current = null;
        Status = null;
    }

    public void Dispose() => Clear();
}

using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using DJstudio.Core;
using DJstudio.Core.Lyrics;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;

namespace DJstudio.Game;

internal sealed class HonorificTitles : IDisposable
{
    private readonly IObjectTable objects;
    private readonly IPluginLog log;
    private readonly Configuration config;
    private readonly CharacterMusic music;
    private readonly PlaybackQueue playback;
    private readonly PulsarSender pulsar;
    private readonly ICallGateSubscriber<(uint Major, uint Minor)> version;
    private readonly ICallGateSubscriber<string> read;
    private readonly ICallGateSubscriber<int, string, object> set;
    private readonly ICallGateSubscriber<int, object> clear;
    private readonly ICallGateSubscriber<object> ready;
    private readonly ICallGateSubscriber<object> disposing;
    private sealed record LoadedLyricsSnapshot(string LyricKey, string? Binding, string? OnlineLyricId, TimedLyrics Lyrics, string Status);
    private readonly TemporaryTitle title;
    private readonly LyricSource lyrics;
    private readonly LiveLyricsTracker live = new();
    private volatile LoadedLyricsSnapshot? loadedLyrics;
    private SongCaption? caption;
    private (Track Track, CaptionMode Mode)? current;
    private ulong actor;
    private int reset;
    private int resume;
    private int seenFileVersion;
    private long nextUpdate;
    private long nextProbe;
    private long nextFileCheck;
    private string? observedFile;
    private DateTime? observedWriteUtc;
    private bool available;
    private bool verifiedReader;
    private bool probed;
    private (uint Major, uint Minor, bool Available)? apiInfo;
    public string Connection => !probed ? I18n.T("honorific.checking")
        : apiInfo is not { } api ? I18n.T("honorific.missing")
        : I18n.T(api.Available ? "honorific.api_ok" : "honorific.api_old", api.Major, api.Minor);
    private LocalizedText status;
    public string? Preview { get; private set; }
    public string Status => status.Resolve();
    public string? EffectiveLyricPath { get; private set; }
    public bool IsLiveActive { get; private set; }

    public HonorificTitles(IDalamudPluginInterface pi, IObjectTable objects, IPluginLog log,
        Configuration config, CharacterMusic music, PlaybackQueue playback, PulsarSender pulsar, TrackSources sources)
    {
        lyrics = new LyricSource(sources.GetLyricsAsync);
        this.objects = objects;
        this.log = log;
        this.config = config;
        this.music = music;
        this.playback = playback;
        this.pulsar = pulsar;
        version = pi.GetIpcSubscriber<(uint, uint)>("Honorific.ApiVersion");
        read = pi.GetIpcSubscriber<string>("Honorific.GetLocalCharacterTitle");
        set = pi.GetIpcSubscriber<int, string, object>("Honorific.SetCharacterTitle");
        clear = pi.GetIpcSubscriber<int, object>("Honorific.ClearCharacterTitle");
        ready = pi.GetIpcSubscriber<object>("Honorific.Ready");
        disposing = pi.GetIpcSubscriber<object>("Honorific.Disposing");
        title = new TemporaryTitle(() => read.InvokeFunc(), json => set.InvokeAction(0, json), () => clear.InvokeAction(0));
        ready.Subscribe(ResetConnection);
        disposing.Subscribe(ResetConnection);
    }

    private void ResetConnection() => Interlocked.Exchange(ref reset, 1);

    public bool Superseded => title.Superseded;
    public void ResumeSync() => Interlocked.Exchange(ref resume, 1);
    public void SetLiveLyrics(string? primaryPath, string? secondaryPath, TimedLyrics? parsed) =>
        live.SetLive(primaryPath, secondaryPath, parsed);
    public void ClearLiveLyrics() => live.ClearLive();
    public void NotifyFileChanged(string? path) => live.NotifyFileChanged(path);
    internal bool TryGetLiveLyrics(string? effectivePath, out TimedLyrics? parsed) =>
        live.TryGetLive(effectivePath, out parsed);
    internal bool ConsumeLiveFileChanged(string? effectivePath, ref int seenVersion) =>
        live.ConsumeReloadNeeded(effectivePath, ref seenVersion);
    internal bool TryGetLoadedLyrics(Track track, string? binding, out TimedLyrics? parsed, out string statusText)
    {
        if (loadedLyrics is { } snap &&
            string.Equals(snap.LyricKey, track.LyricKey, StringComparison.Ordinal) &&
            string.Equals(snap.Binding, binding, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(snap.OnlineLyricId, track.Online?.LyricId, StringComparison.Ordinal))
        {
            parsed = snap.Lyrics;
            statusText = snap.Status;
            return true;
        }
        parsed = null;
        statusText = "";
        return false;
    }

    public void Update(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (now < nextUpdate)
            return;
        nextUpdate = now + 50;
        try
        {
            var local = objects.LocalPlayer;
            var id = local is { ObjectIndex: 0 } ? local.GameObjectId : 0;
            var resumeNow = Interlocked.Exchange(ref resume, 0) != 0;
            if (Interlocked.Exchange(ref reset, 0) != 0 || actor != id)
            {
                title.Forget();
                resumeNow = false;
                actor = id;
                verifiedReader = false;
                nextProbe = 0;
            }
            if (now >= nextProbe)
            {
                probed = true;
                available = false;
                apiInfo = null;
                if (version.HasFunction && read.HasFunction && set.HasAction && clear.HasAction)
                {
                    var api = version.InvokeFunc();
                    available = api.Major == 3;
                    apiInfo = (api.Major, api.Minor, available);
                    if (!verifiedReader && available && id != 0)
                    {
                        _ = read.InvokeFunc();
                        verifiedReader = true;
                        log.Information($"Honorific API {api.Major}.{api.Minor} connected and title reader verified.");
                    }
                }
                nextProbe = now + 5000;
            }
            if (id == 0 || !config.HonorificEnabled || Playing() is not { } song)
            {
                if (id != 0 && available)
                    title.Release(now);
                if (current != null)
                    Reload();
                EffectiveLyricPath = null;
                IsLiveActive = false;
                status = I18n.L("queue.lyrics_waiting");
                return;
            }
            var bindingKey = config.BindingKey(song.Track);
            string? binding = null;
            if (config.TitleMode != CaptionMode.Song &&
                !config.LyricFiles.TryGetValue(bindingKey, out binding) &&
                config.CommonLyricFile.Length > 0)
                binding = config.CommonLyricFile;
            var effectiveFile = config.TitleMode == CaptionMode.Song
                ? null
                : binding ?? (song.Track.Online == null ? Path.ChangeExtension(song.Track.Id, ".lrc") : null);
            EffectiveLyricPath = effectiveFile;

            var key = (song.Track, config.TitleMode);
            var forceReload = live.ConsumeReloadNeeded(effectiveFile, ref seenFileVersion);
            if (!forceReload && effectiveFile != null && now >= nextFileCheck)
            {
                nextFileCheck = now + 1000;
                forceReload = HasExternalFileChanged(effectiveFile);
            }
            if (key != current || forceReload)
            {
                if (key != current)
                    caption = new SongCaption(song.Track.Title, config.TitleMode, stripArtist: song.Track.Online == null);
                if (config.TitleMode == CaptionMode.Song)
                    lyrics.Select(null, null);
                else
                    lyrics.Select(null, binding, song.Track, force: forceReload);
                RecordObservedWrite(effectiveFile);
                current = key;
            }
            lyrics.Poll();
            if (config.TitleMode != CaptionMode.Song && lyrics.Lyrics is { } fetched)
                loadedLyrics = new LoadedLyricsSnapshot(song.Track.LyricKey, binding, song.Track.Online?.LyricId, fetched, lyrics.Status);
            else if (config.TitleMode == CaptionMode.Song || lyrics.Loading)
                loadedLyrics = null;
            TimedLyrics? liveLyrics = null;
            var hasLive = config.TitleMode != CaptionMode.Song && live.TryGetLive(effectiveFile, out liveLyrics);
            IsLiveActive = hasLive;
            var activeLyrics = hasLive ? liveLyrics : lyrics.Lyrics;
            Preview = caption!.Render(activeLyrics, song.Seconds, config.LyricAdvanceMs);
            status = hasLive ? I18n.L("preview.live_status", Path.GetFileName(effectiveFile)) : LocalizedText.FromFunc(() => lyrics.Status);
            if (available)
            {
                title.Show(Preview, now, resumeNow);
                if (title.Superseded)
                    status = I18n.L("honorific.superseded");
            }
        }
        catch (Exception ex)
        {
            log.Warning(ex, "DJstudio failed to sync Honorific title");
            status = I18n.L("honorific.update_failed");
            nextUpdate = nextProbe = now + 5000;
        }
    }

    private CaptionSource? Playing()
    {
        var player = playback.LocalPosition(out var mode);
        return CaptionSource.Select(mode, config.IncludeLocalPreview, music.Current, player, pulsar.External);
    }

    public void Reload()
    {
        current = null;
        caption = null;
        Preview = null;
        loadedLyrics = null;
        IsLiveActive = false;
        observedFile = null;
        observedWriteUtc = null;
        lyrics.Select(null, null);
    }

    private void RecordObservedWrite(string? file)
    {
        observedFile = file;
        observedWriteUtc = TryGetWriteUtc(file);
    }

    private bool HasExternalFileChanged(string file)
    {
        var stamp = TryGetWriteUtc(file);
        if (!string.Equals(observedFile, file, StringComparison.OrdinalIgnoreCase))
        {
            observedFile = file;
            observedWriteUtc = stamp;
            return false;
        }
        if (stamp == observedWriteUtc) return false;
        observedWriteUtc = stamp;
        return true;
    }

    private static DateTime? TryGetWriteUtc(string? file)
    {
        if (string.IsNullOrWhiteSpace(file)) return null;
        try { return File.Exists(file) ? File.GetLastWriteTimeUtc(file) : null; }
        catch (Exception) { return null; }
    }

    public void Dispose()
    {
        ready.Unsubscribe(ResetConnection);
        disposing.Unsubscribe(ResetConnection);
        lyrics.Dispose();
        try
        {
            if (title.Active && available && Volatile.Read(ref reset) == 0 && actor != 0 &&
                objects.LocalPlayer is { ObjectIndex: 0 } player && player.GameObjectId == actor &&
                read.HasFunction && clear.HasAction)
                title.Release();
        }
        catch (Exception ex) { log.Warning(ex, "DJstudio 无法释放临时称号"); }
    }
}

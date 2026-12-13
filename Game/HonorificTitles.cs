using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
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
    private readonly ICallGateSubscriber<(uint Major, uint Minor)> version;
    private readonly ICallGateSubscriber<string> read;
    private readonly ICallGateSubscriber<int, string, object> set;
    private readonly ICallGateSubscriber<int, object> clear;
    private readonly ICallGateSubscriber<object> ready;
    private readonly ICallGateSubscriber<object> disposing;
    private readonly TemporaryTitle title;
    private readonly LyricSource lyrics;
    private SongCaption? caption;
    private (Track? Track, string? File, string Name, CaptionMode Mode)? current;
    private ulong actor;
    private int reset;
    private int resume;
    private long nextUpdate;
    private long nextProbe;
    private bool available;
    private bool verifiedReader;
    public string Connection { get; private set; } = "正在检测 Honorific…";
    public string? Preview { get; private set; }
    public string Status { get; private set; } = "";

    public HonorificTitles(IDalamudPluginInterface pi, IObjectTable objects, IPluginLog log,
        Configuration config, CharacterMusic music, PlaybackQueue playback, TrackSources sources)
    {
        lyrics = new LyricSource(sources.GetLyricsAsync);
        this.objects = objects;
        this.log = log;
        this.config = config;
        this.music = music;
        this.playback = playback;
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
                available = false;
                Connection = "未连接 Honorific，请在卫月中安装并启用";
                if (version.HasFunction && read.HasFunction && set.HasAction && clear.HasAction)
                {
                    var api = version.InvokeFunc();
                    available = api.Major == 3;
                    Connection = $"Honorific API {api.Major}.{api.Minor}" + (available ? " · 已连接" : " · 需要 API 3");
                    if (!verifiedReader && available && id != 0)
                    {
                        _ = read.InvokeFunc();
                        verifiedReader = true;
                        log.Information($"Honorific API {api.Major}.{api.Minor} 已连接，称号读取成功。");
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
                Status = "等待播放音乐";
                return;
            }
            var key = (song.Track, song.File, song.Name, config.TitleMode);
            if (key != current)
            {
                caption = new SongCaption(song.Name, config.TitleMode, stripArtist: song.Track?.Online == null);
                if (config.TitleMode == CaptionMode.Song)
                    lyrics.Select(null, null);
                else
                {
                    var bindingKey = song.Track != null ? config.BindingKey(song.Track) : song.File!;
                    if (!config.LyricFiles.TryGetValue(bindingKey, out var binding) && config.CommonLyricFile.Length > 0)
                        binding = config.CommonLyricFile;
                    lyrics.Select(song.File, binding, song.Track);
                }
                current = key;
            }
            lyrics.Poll();
            Preview = caption!.Render(lyrics.Lyrics, song.Seconds, config.LyricAdvanceMs);
            Status = lyrics.Status;
            if (available)
            {
                title.Show(Preview, now, resumeNow);
                if (title.Superseded)
                    Status = "检测到其他自定义称号，已暂停同步。原称号恢复后将自动继续，也可手动恢复。";
            }
        }
        catch (Exception ex)
        {
            log.Warning(ex, "DJstudio 无法同步 Honorific 称号");
            Status = "称号更新失败，稍后重试";
            nextUpdate = nextProbe = now + 5000;
        }
    }

    private (Track? Track, string? File, string Name, double? Seconds)? Playing()
    {
        if (music.Current is { } game && (game.Track != null || game.SourceFile != null))
            return (game.Track, game.SourceFile, game.Title, game.Position);
        if (config.IncludeLocalPreview && playback.LocalPosition() is { } preview)
            return (preview.Track, null, preview.Track.Title, preview.Seconds);
        return null;
    }

    public void Reload()
    {
        current = null;
        caption = null;
        Preview = null;
        lyrics.Select(null, null);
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

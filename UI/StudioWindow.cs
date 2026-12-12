using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using DJstudio.Audio;
using DJstudio.Core.Audio;
using DJstudio.Core.Mods;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using DJstudio.Game;
using DJstudio.Penumbra;

namespace DJstudio.UI;

internal sealed class StudioWindow : Window, IDisposable
{
    private const int PageSize = 60;
    private const string FileFilter = ".mp3,.ogg,.wav,.flac,.aac,.m4a,.opus,.aiff,.aif,.wma,.wv";
    private static readonly string[] AudioTypeLabels =
    [
        "跟随模板（不修改）",
        "背景音乐 / 乐曲 (BGM，压低原背景音乐)",
        "背景音乐 (标准 BGM)",
        "音效 (SE)",
        "语音 (Voice)",
        "系统音 (System)",
        "环境音 (Ambient)",
    ];
    private readonly Configuration config;
    private readonly Action save;
    private readonly LocalTrackSource local;
    private readonly PlaybackQueue playback;
    private readonly OnlineSearch online;
    private readonly MusicCache cache;
    private int cacheLimit;
    private readonly SourceEditor sourceEditor;
    private Track? actionTrack;
    private Track? localSelection;
    private bool showSourceEditor;
    private ActionReplacement.PublishedMusic? savedPublication;
    private readonly CharacterMusic music;
    private readonly HonorificTitles titles;
    private static readonly string[] TitleModes = ["仅歌名", "同步歌词", "歌名 + 歌词"];
    private readonly ActionSoundCatalog actions;
    private readonly ActionReplacement replacement;
    private readonly PenumbraPublisher penumbra;
    private readonly AnchoredAction anchoredAction;
    private readonly IPluginLog log;
    private readonly CancellationToken lifetime;
    private readonly FileDialogManager dialogs = new();
    private readonly EmotePicker emotePicker;
    private readonly ModPathPicker modPaths;
    private string? penumbraDirectoryRequested;
    private string? penumbraDirectoryToBrowse;
    private IReadOnlyList<Track> tracks = [];
    private IReadOnlyList<SoundCandidate> candidates = [];
    private Task<string>? import;
    private Task<IReadOnlyList<SoundCandidate>>? discovery;
    private Task<TemplateInspection>? inspection;
    private Task<CollectionChoice>? collectionQuery;
    private Task<string>? publication;
    private CancellationTokenSource? publicationCancellation;
    private Track? selected; // Last song chosen in either library.
    private CollectionChoice? collection;
    private AnchoredBinding? activeAnchored;
    private string filter = "";
    private string libraryStatus = "";
    private string queueStatus = "";
    private string actionStatus = "";
    private string settingsStatus = "";
    private string scdPath;
    private string customTimelinePath;
    private int page;
    private int actionId;
    private int audioIndex;
    private bool emote;
    private bool scdLoop;
    private int scdAudioType;
    private bool scdOverrideVolume;
    private float scdVolume;
    private bool requestedCollection;
    private bool openActionTab;
    private int openRequested;
    private bool focusOnOpen;

    public StudioWindow(Configuration config, Action save, LocalTrackSource local, TrackSources sources, MusicHttp http, PlaybackQueue playback,
        ActionSoundCatalog actions, ActionReplacement replacement, PenumbraPublisher penumbra, AnchoredAction anchoredAction,
        CharacterMusic music, HonorificTitles titles, IPluginLog log, EmotePicker emotePicker, ModPathPicker modPaths, CancellationToken lifetime) : base("DJstudio")
    {
        this.config = config;
        this.save = save;
        this.local = local;
        this.playback = playback;
        cache = sources.Cache;
        cache.SetManualLyrics(config.LyricFiles.Keys);
        cacheLimit = config.MusicCacheLimit;
        this.music = music;
        this.titles = titles;
        this.actions = actions;
        this.replacement = replacement;
        this.penumbra = penumbra;
        this.anchoredAction = anchoredAction;
        this.log = log;
        this.emotePicker = emotePicker;
        this.modPaths = modPaths;
        this.lifetime = lifetime;
        online = new OnlineSearch(config, sources, http, () => Save(), lifetime);
        sourceEditor = new SourceEditor(config, () =>
        {
            online.Refresh();
            if (selected?.Online != null) selected = null;
            if (actionTrack?.Online != null) actionTrack = null;
            titles.Reload();
            Save();
        });
        scdPath = config.ScdPath;
        customTimelinePath = config.CustomTimelinePath;
        audioIndex = config.AudioIndex;
        actionId = config.ActionId;
        emote = config.Emote;
        scdLoop = config.ScdLoop;
        scdAudioType = Math.Clamp(config.ScdAudioType, 0, AudioTypeLabels.Length - 1);
        scdOverrideVolume = config.ScdOverrideVolume;
        scdVolume = Math.Clamp(config.ScdVolume <= 0 ? 1.0f : config.ScdVolume, 0.1f, 2.0f);
        Size = new Vector2(720, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
        if (config.MusicFiles.Count + config.MusicFolders.Count > 0)
        {
            var files = config.MusicFiles.ToArray();
            var folders = config.MusicFolders.ToArray();
            libraryStatus = "正在读取本地曲库…";
            import = Task.Run(() => RestoreLibrary(files, folders), lifetime);
        }
    }

    public void Poll()
    {
        if (replacement.LastPublished is { } last && !ReferenceEquals(savedPublication, last))
        {
            savedPublication = last;
            var stored = last.Track.ForStorage();
            if (last.File != config.PublishedScd || stored != config.PublishedTrack || last.AudioIndex != config.PublishedAudioIndex)
            {
                config.PublishedScd = last.File;
                config.PublishedSource = null;
                config.PublishedTrack = stored;
                config.PublishedAudioIndex = last.AudioIndex;
                Save();
            }
        }
        var open = Interlocked.Exchange(ref openRequested, 0) != 0;
        if (Interlocked.Exchange(ref penumbraDirectoryRequested, null) is { } requestedDirectory)
        {
            open = true;
            openActionTab = true;
            penumbraDirectoryToBrowse = requestedDirectory;
        }
        if (open)
        {
            IsOpen = true;
            focusOnOpen = true;
        }
        if (import is { IsCompleted: true } importTask)
        {
            import = null;
            libraryStatus = ReadResult(importTask, result => result);
            RefreshTracks();
        }
        if (discovery is { IsCompleted: true } actionTask)
        {
            discovery = null;
            actionStatus = ReadResult(actionTask, result =>
            {
                candidates = result;
                return result.Count == 0
                    ? "没有识别到声音引用。可点「创建音频路径」为此动作新建，或从 Penumbra 选路径。"
                    : $"找到 {result.Count} 项声音引用。";
            });
        }
        if (inspection is { IsCompleted: true } inspectionTask)
        {
            inspection = null;
            actionStatus = ReadResult(inspectionTask, info =>
                $"{info.SourceLabel} · {info.Audio.Codec} · {info.Audio.Channels} 声道 · {info.Audio.SampleRate} Hz");
        }
        if (collectionQuery is { IsCompleted: true } collectionTask)
        {
            collectionQuery = null;
            actionStatus = ReadResult(collectionTask, result =>
            {
                collection = result;
                if (result.Id == Guid.Empty)
                    return result.Name;
                return result.IndividualSet
                    ? "已读取当前角色的 collection。"
                    : "已读取当前角色使用的 collection（与默认配置集共享，可直接使用）。";
            });
        }
        if (publication is { IsCompleted: true } publicationTask)
        {
            publication = null;
            publicationCancellation?.Dispose();
            publicationCancellation = null;
            actionStatus = ReadResult(publicationTask, result => result);
        }
    }

    public override void Draw()
    {
        if (!ImGui.BeginTabBar("DJstudioTabs"))
            return;
        if (ImGui.BeginTabItem("本地曲库"))
        {
            DrawLibrary();
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("联网搜歌"))
        {
            if (online.Draw(DrawTrackActions, track =>
            {
                if (track != null || selected?.Online != null) selected = track;
                actionTrack = null;
            }))
                showSourceEditor = true;
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("播放队列"))
        {
            DrawQueue();
            ImGui.EndTabItem();
        }
        var actionFlags = openActionTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        if (ImGui.BeginTabItem("动作替换", actionFlags))
        {
            openActionTab = false;
            DrawActions();
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("设置", showSourceEditor ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
        {
            DrawSettings();
            ImGui.EndTabItem();
        }
        ImGui.EndTabBar();
    }

    public void DrawDialogs() => dialogs.Draw();

    public void RequestOpen() => Interlocked.Exchange(ref openRequested, 1);

    public void OpenPenumbraMod(string directory) => Interlocked.Exchange(ref penumbraDirectoryRequested, directory);

    public override void PreDraw()
    {
        if (!focusOnOpen)
            return;
        focusOnOpen = false;
        ImGui.SetNextWindowCollapsed(false);
        ImGui.SetNextWindowFocus();
    }

    public void Dispose()
    {
        online.Dispose();
        dialogs.Reset();
    }

    private void DrawLibrary()
    {
        ImGui.BeginDisabled(import is not null);
        if (ImGui.Button("导入文件"))
            dialogs.OpenFileDialog("选择本地音频", FileFilter, (ok, path) => { if (ok) ImportFile(path); });
        ImGui.SameLine();
        if (ImGui.Button("扫描文件夹"))
            dialogs.OpenFolderDialog("选择曲库目录", (ok, path) => { if (ok) ImportFolder(path); });
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(110, ImGui.GetContentRegionAvail().X));
        if (ImGui.InputTextWithHint("##trackSearch", "搜索文件名或路径", ref filter, 512))
            RefreshTracks();

        if (libraryStatus.Length > 0)
            ImGui.TextWrapped(libraryStatus);
        if (tracks.Count == 0)
        {
            ImGui.TextDisabled(filter.Length == 0 ? "导入音频文件或扫描文件夹。" : "没有匹配的曲目。");
            return;
        }

        DrawTrackActions(localSelection);

        var pageCount = (tracks.Count + PageSize - 1) / PageSize;
        if (pageCount > 1)
        {
            ImGui.BeginDisabled(page == 0);
            if (ImGui.SmallButton("上一页"))
                page--;
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.BeginDisabled(page + 1 >= pageCount);
            if (ImGui.SmallButton("下一页"))
                page++;
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.TextDisabled($"{page + 1} / {pageCount} · {tracks.Count} 首");
        }

        if (ImGui.BeginChild("曲目列表", Vector2.Zero))
        {
            var last = Math.Min(tracks.Count, (page + 1) * PageSize);
            for (var index = page * PageSize; index < last; index++)
            {
                var track = tracks[index];
                ImGui.PushID(index);
                if (ImGui.Selectable($"{ImGuiLabel(track.Title)}###track", track == localSelection))
                {
                    localSelection = selected = track;
                    actionTrack = null;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(track.Id);
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    private void DrawTrackActions(Track? choice)
    {
        var state = playback.Snapshot();
        var isAnchored = state.Mode == PlaybackMode.Anchored;
        ImGui.BeginDisabled(choice is null);
        if (ImGui.Button(isAnchored ? "替换并触发" : "播放") && choice is { } play)
        {
            actionTrack = null;
            playback.PlayNow(play);
        }
        ImGui.SameLine();
        if (ImGui.Button("加入队列") && choice is { } enqueue)
            playback.Enqueue(enqueue);
        ImGui.SameLine();
        if (ImGui.Button("用于动作") && choice is not null)
        {
            actionTrack = selected = choice;
            openActionTab = true;
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextUnformatted(choice?.Title ?? "请选择一首曲目");
        if (choice?.Online != null)
        {
            if (state.State == PlaybackState.Loading && state.Current == choice)
                ImGui.TextDisabled("正在准备音频，可在播放队列中停止。");
            if (state.Error is { Length: > 0 } message)
                ImGui.TextUnformatted(message);
        }

        if (choice is not { } trackForLyrics)
            ImGui.TextDisabled("选中曲目后可绑定 .lrc 歌词");
        else
        {
            if (ImGui.SmallButton("绑定歌词"))
            {
                dialogs.OpenFileDialog("选择同步歌词", ".lrc", (ok, path) =>
                {
                    if (!ok || !path.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase))
                        return;
                    config.LyricFiles[trackForLyrics.LyricKey] = path;
                    cache.SetManualLyrics(config.LyricFiles.Keys);
                    titles.Reload();
                    Save();
                });
            }
            ImGui.SameLine();
            if (config.LyricFiles.TryGetValue(trackForLyrics.LyricKey, out var lyricsFile))
            {
                if (ImGui.SmallButton("解除绑定"))
                {
                    config.LyricFiles.Remove(trackForLyrics.LyricKey);
                    cache.SetManualLyrics(config.LyricFiles.Keys);
                    titles.Reload();
                    Save();
                }
                ImGui.SameLine();
                ImGui.TextUnformatted(Path.GetFileName(lyricsFile));
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(lyricsFile);
            }
            else
                ImGui.TextDisabled(trackForLyrics.Online == null ? "自动匹配同目录同名 .lrc · 在设置中启用称号联动"
                    : "启用歌词称号后自动向音源取词，手动绑定的 LRC 优先");
        }
    }

    private void DrawQueue()
    {
        var state = playback.Snapshot();
        var anchored = state.Mode == PlaybackMode.Anchored;

        MusicTimelineView.Draw(music);
        ImGui.Separator();
        var anchoredToggle = anchored;
        if (ImGui.Checkbox("锚定替换（停用本地音频预览，切歌自动替换并重绘触发动作）", ref anchoredToggle))
        {
            if (anchoredToggle)
                TryEnableAnchoredFromQueue(state.Current);
            else
                DeactivateAnchoredMode("已关闭锚定替换，恢复本地音频预览。");
            state = playback.Snapshot();
            anchored = state.Mode == PlaybackMode.Anchored;
        }

        if (anchored && activeAnchored is { } binding)
        {
            ImGui.TextDisabled($"当前锚定 · {binding.DisplayName} · {binding.ScdPath}（Audio {binding.AudioIndex}）");
            if (binding.TimelinePath is not null)
                ImGui.TextDisabled($"自定义时间轴 · {binding.TimelinePath}");
        }
        else if (!anchored)
        {
            ImGui.TextDisabled("当前模式 · 本地音频预览");
        }

        if (queueStatus.Length > 0)
            ImGui.TextWrapped(queueStatus);

        ImGui.Separator();
        ImGui.TextUnformatted(state.State switch
        {
            PlaybackState.Loading => anchored ? $"正在应用锚定替换 · {state.Current?.Title}" : $"正在准备 · {state.Current?.Title}",
            PlaybackState.Playing => anchored ? $"当前锚定曲目 · {state.Current?.Title}" : $"正在播放 · {state.Current?.Title}",
            PlaybackState.Paused => $"已暂停 · {state.Current?.Title}",
            _ => anchored ? "锚定队列空闲（点击曲库「替换并触发」或「播放队首」）" : "播放器空闲",
        });

        ImGui.BeginDisabled(anchored || state.State is not (PlaybackState.Playing or PlaybackState.Paused));
        if (ImGui.Button(state.State == PlaybackState.Paused ? "继续" : "暂停"))
            playback.TogglePause();
        ImGui.EndDisabled();
        if (anchored && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("锚定替换模式下已停用本地音频预览，不支持暂停。");

        ImGui.SameLine();
        ImGui.BeginDisabled(state.Current is null && state.Upcoming.Length == 0);
        if (ImGui.Button(state.Current is null ? "播放队首" : "下一首"))
            playback.Next();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(state.Current is null);
        if (ImGui.Button("停止"))
            playback.Stop();
        ImGui.EndDisabled();

        if (state.Status is { Length: > 0 } status)
            ImGui.TextWrapped(status);
        if (state.Error is { Length: > 0 } error)
            ImGui.TextWrapped($"错误：{error}");

        ImGui.Separator();
        if (state.Upcoming.Length == 0)
            ImGui.TextDisabled("队列为空");
        for (var index = 0; index < state.Upcoming.Length; index++)
        {
            var item = state.Upcoming[index];
            ImGui.PushID(item.Id.ToString());
            if (ImGui.SmallButton("移除"))
                playback.Remove(item.Id);
            ImGui.SameLine();
            ImGui.BeginDisabled(index == 0);
            if (ImGui.SmallButton("上移"))
                playback.Move(item.Id, -1);
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.BeginDisabled(index + 1 == state.Upcoming.Length);
            if (ImGui.SmallButton("下移"))
                playback.Move(item.Id, 1);
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.TextUnformatted(item.Track.Title);
            ImGui.PopID();
        }
    }

    private void DrawActions()
    {
        if (!requestedCollection)
            RefreshCollection();

        var queueState = playback.Snapshot();
        var effectiveTrack = actionTrack ?? queueState.Current ?? selected;
        ImGui.TextUnformatted(actionTrack == null && queueState.Current is { } playing
            ? $"当前队列曲目 · {playing.Title}（启用后将实时应用并接管播放队列）"
            : $"曲目 · {effectiveTrack?.Title ?? "请先从本地曲库或联网搜歌中选择曲目"}");
        if (effectiveTrack?.Online != null)
            ImGui.TextDisabled("动作替换会将音频写入自管模组，请确认音源和权利人允许此用途。");

        ImGui.BeginDisabled(publication is not null);
        ImGui.BeginDisabled(discovery is not null || inspection is not null);
        if (ImGui.Button("搜索表情"))
            emotePicker.Open();
        ImGui.SameLine();
        if (ImGui.Button("从 Penumbra 选路径"))
            modPaths.Open(null);
        ImGui.EndDisabled();

        if (publication is null && discovery is null && inspection is null && penumbraDirectoryToBrowse is { } directory)
        {
            penumbraDirectoryToBrowse = null;
            modPaths.Open(directory);
        }

        ImGui.BeginDisabled(discovery is not null || inspection is not null);
        if (ImGui.Checkbox("表情 ID", ref emote))
        {
            candidates = [];
            customTimelinePath = "";
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);
        if (ImGui.InputInt("动作 / 表情 ID", ref actionId))
        {
            candidates = [];
            customTimelinePath = "";
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(actionId <= 0);
        if (ImGui.Button("查找音效"))
            FindSelectedAction();
        ImGui.SameLine();
        if (ImGui.Button("创建音频路径"))
            CreateAudioPathForAction();
        ImGui.EndDisabled();
        ImGui.EndDisabled();

        DrawCandidates();

        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint("##scdPath", "游戏内 SCD 路径，如 sound/....scd（支持原版、Mod 路径或新建路径）", ref scdPath, 255))
        {
            // Keep customTimelinePath only when it still matches a DJstudio-generated path or user explicitly created one.
        }
        if (customTimelinePath.Length > 0)
        {
            ImGui.TextDisabled($"将同步生成时间轴：{customTimelinePath}");
            ImGui.SameLine();
            if (ImGui.SmallButton("清除新建时间轴"))
                customTimelinePath = "";
        }

        ImGui.SetNextItemWidth(150);
        ImGui.InputInt("Audio 索引（从 0 开始）", ref audioIndex);
        ImGui.SameLine();
        ImGui.BeginDisabled(inspection is not null || !HasTemplate());
        if (ImGui.Button("检查模板"))
            InspectTemplate();
        ImGui.EndDisabled();
        ImGui.TextDisabled("支持原版 SCD、Penumbra 模组 SCD（自动提高优先级覆盖，不改原模组）及新建自定义路径。");

        ImGui.Separator();
        ImGui.TextUnformatted("SCD 音频设置");
        ImGui.Checkbox("循环播放（Loop）", ref scdLoop);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(190);
        ImGui.Combo("音频类型", ref scdAudioType, AudioTypeLabels, AudioTypeLabels.Length);
        ImGui.Checkbox("覆盖音量", ref scdOverrideVolume);
        if (scdOverrideVolume)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(180);
            ImGui.SliderFloat("##scdVolume", ref scdVolume, 0.1f, 2.0f, "%.2fx");
        }
        ImGui.TextDisabled("音频类型决定该声音在游戏音量设置中归属的通道（如背景音乐、音效等）。");

        ImGui.Separator();
        ImGui.TextUnformatted($"当前 collection · {collection?.Name ?? "未读取"}");
        ImGui.SameLine();
        ImGui.BeginDisabled(collectionQuery is not null);
        if (ImGui.SmallButton("刷新"))
            RefreshCollection();
        ImGui.EndDisabled();
        var validCollection = collection is { } choice && choice.Id != Guid.Empty;
        if (validCollection && collection is { } current && config.CollectionId != current.Id)
        {
            if (ImGui.Button("选用此 collection"))
            {
                config.CollectionId = current.Id;
                Save();
                actionStatus = "已选定当前角色的 collection。";
            }
        }
        var assigned = validCollection && collection?.Id == config.CollectionId;
        ImGui.BeginDisabled(!assigned || effectiveTrack is null || !HasTemplate() || inspection is not null);
        if (ImGui.Button("转换并启用替换（接管播放队列）") && effectiveTrack is { } track)
            EnableAnchoredAndTakeOver(track);
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(!assigned);
        if (ImGui.Button("停用动作替换"))
        {
            DeactivateAnchoredMode("已停用动作替换，恢复本地音频预览。");
            var id = config.CollectionId;
            StartPublication(async token =>
            {
                await penumbra.DisableAsync(id, token).ConfigureAwait(false);
                return "已停用后续动作替换，并恢复本地音频预览。";
            }, "正在停用动作替换…");
        }
        ImGui.EndDisabled();
        ImGui.EndDisabled();
        if (publication is not null && ImGui.Button("取消"))
            publicationCancellation?.Cancel();
        if (actionStatus.Length > 0)
            ImGui.TextWrapped(actionStatus);
        if (queueState.Mode == PlaybackMode.Anchored)
        {
            if (queueState.Status is { Length: > 0 } liveStatus)
                ImGui.TextWrapped($"队列状态：{liveStatus}");
            if (queueState.Error is { Length: > 0 } liveError)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1.0f, 0.4f, 0.4f, 1.0f));
                ImGui.TextWrapped($"队列错误：{liveError}");
                ImGui.PopStyleColor();
            }
        }

        if (emotePicker.Draw() is { } chosenEmote)
        {
            emote = true;
            actionId = checked((int)chosenEmote.Id);
            scdPath = "";
            customTimelinePath = "";
            audioIndex = 0;
            FindSelectedAction();
        }
        if (modPaths.Draw() is { } path)
        {
            candidates = [];
            customTimelinePath = "";
            scdPath = path;
            audioIndex = 0;
            InspectTemplate();
        }
    }

    private void FindSelectedAction()
    {
        candidates = [];
        customTimelinePath = "";
        var id = (uint)actionId;
        var isEmote = emote;
        discovery = Task.Run<IReadOnlyList<SoundCandidate>>(() => actions.Find(id, isEmote)
            .Select(candidate => candidate with { AudioIndex = actions.FindAudioIndex(candidate) }).ToArray(), lifetime);
        actionStatus = "正在读取客户端资源…";
    }

    private void CreateAudioPathForAction()
    {
        if (actionId <= 0)
        {
            actionStatus = "请先选择一个有效的动作或表情 ID。";
            return;
        }

        var timeline = actions.FindPrimaryTimeline((uint)actionId, emote);
        if (timeline is null)
        {
            actionStatus = "未找到该动作或表情的时间轴（ActionTimeline），无法自动创建音频路径。";
            return;
        }

        candidates = [];
        customTimelinePath = timeline.TimelinePath;
        scdPath = $"sound/djstudio/{(emote ? "emote" : "action")}_{actionId}.scd";
        audioIndex = 0;
        actionStatus = timeline.ExistsInGame
            ? $"已创建音频路径 {scdPath}（将在保留原动画的基础上向 {timeline.TimelinePath} 无损注入音效）。"
            : $"已为该动作创建新音频路径 {scdPath}（将注入时间轴 {timeline.TimelinePath}）。";
    }

    private void InspectTemplate()
    {
        var path = NormalizedScdPath();
        var index = audioIndex;
        inspection = Task.Run(() => replacement.InspectAsync(path, index, lifetime), lifetime);
        actionStatus = "正在检查 SCD 模板…";
    }

    private void DrawCandidates()
    {
        if (candidates.Count == 0)
            return;
        if (ImGui.BeginChild("音效候选", new Vector2(0, Math.Min(candidates.Count, 6) * ImGui.GetTextLineHeightWithSpacing() + 8)))
        {
            for (var index = 0; index < candidates.Count; index++)
            {
                var candidate = candidates[index];
                ImGui.PushID(index);
                var sound = candidate.SoundIndex?.ToString() ?? "未知";
                if (ImGui.Selectable($"{ImGuiLabel(candidate.Stage)} · {ImGuiLabel(candidate.ScdPath)} · Sound {sound}###candidate",
                    candidate.ScdPath == NormalizedScdPath()))
                {
                    scdPath = candidate.ScdPath;
                    customTimelinePath = "";
                    audioIndex = candidate.AudioIndex ?? -1;
                    if (audioIndex < 0)
                        actionStatus = "这条声音引用没有唯一可确认的 Audio 索引。请手动核对模板。";
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(candidate.ResourcePath);
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    private void DrawCache()
    {
        if (ImGui.Button("选择缓存文件夹"))
        {
            dialogs.OpenFolderDialog("选择联网音乐缓存目录", (ok, path) =>
            {
                if (!ok || string.IsNullOrWhiteSpace(path)) return;
                config.MusicCacheFolder = path;
                ApplyCacheSettings();
            });
        }
        ImGui.SameLine();
        ImGui.TextUnformatted(config.MusicCacheFolder.Length == 0 ? "未选择文件夹" : config.MusicCacheFolder);
        ImGui.SetNextItemWidth(140);
        if (ImGui.InputInt("保留最近播放的歌曲数", ref cacheLimit, 1, 5))
            cacheLimit = Math.Clamp(cacheLimit, 0, MusicCache.MaximumSongs);
        ImGui.SameLine();
        ImGui.BeginDisabled(cacheLimit == config.MusicCacheLimit);
        if (ImGui.Button("应用数量")) ApplyCacheSettings();
        ImGui.EndDisabled();
        ImGui.TextDisabled($"0 停用，最多 {MusicCache.MaximumSongs} 首。调小后将移除最久未播放的缓存。仅缓存获准保存的资源。");
        ImGui.TextDisabled("选择目录后自动保存音频和可用歌词，手动绑定优先。更换目录或停用会保留原缓存。");
        var recent = cache.Recent;
        ImGui.TextUnformatted($"{cache.Status} · {recent.Count} / {config.MusicCacheLimit} 首");
        if (recent.Count == 0) return;
        var anchored = playback.Snapshot().Mode == PlaybackMode.Anchored;
        if (ImGui.BeginChild("##cachedSongs", new Vector2(0, ImGui.GetFrameHeightWithSpacing() * Math.Min(5, recent.Count))))
        {
            foreach (var item in recent)
            {
                var track = item.Track;
                ImGui.PushID(track.LyricKey);
                if (ImGui.SmallButton(anchored ? "替换并触发" : "播放"))
                {
                    actionTrack = null;
                    playback.PlayNow(track);
                }
                ImGui.SameLine();
                if (ImGui.SmallButton("加入队列")) playback.Enqueue(track);
                ImGui.SameLine();
                if (ImGui.SmallButton("用于动作"))
                {
                    actionTrack = selected = track;
                    openActionTab = true;
                }
                ImGui.SameLine();
                var words = config.LyricFiles.ContainsKey(track.LyricKey) ? "已绑定歌词" : item.HasLyrics ? "有歌词" : "仅音频";
                ImGui.TextUnformatted($"{track.Title} · {words} · {track.Online?.Platform}");
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    private void ApplyCacheSettings()
    {
        config.MusicCacheLimit = cacheLimit;
        _ = cache.ConfigureAsync(config.MusicCacheFolder, cacheLimit);
        Save();
    }

    private void DrawSettings()
    {
        if (showSourceEditor)
        {
            ImGui.SetNextItemOpen(true);
            ImGui.SetScrollY(0);
            showSourceEditor = false;
        }
        if (ImGui.CollapsingHeader("联网音源管理"))
            sourceEditor.Draw();
        if (ImGui.CollapsingHeader("联网音乐缓存"))
            DrawCache();
        ImGui.Separator();
        ImGui.TextUnformatted("角色称号");
        ImGui.SameLine();
        ImGui.TextDisabled(titles.Connection);
        var enabled = config.HonorificEnabled;
        if (ImGui.Checkbox("使用 Honorific 显示正在播放的音乐", ref enabled))
        {
            config.HonorificEnabled = enabled;
            Save();
        }
        var mode = (int)config.TitleMode;
        ImGui.SetNextItemWidth(200);
        if (ImGui.Combo("显示内容", ref mode, TitleModes, TitleModes.Length))
        {
            config.TitleMode = (Core.Lyrics.CaptionMode)mode;
            Save();
        }
        if (config.TitleMode != Core.Lyrics.CaptionMode.Song)
        {
            var advance = config.LyricAdvanceMs;
            ImGui.SetNextItemWidth(200);
            if (ImGui.InputInt("歌词提前量（毫秒）", ref advance, 100, 1000))
            {
                config.LyricAdvanceMs = Math.Clamp(advance, -30000, 30000);
                Save();
            }
            ImGui.TextDisabled("正数提前，负数延后。本地匹配同名 .lrc，联网曲目向音源取词，手动绑定优先。");
        }
        var preview = config.IncludeLocalPreview;
        if (ImGui.Checkbox("本地预听也显示称号（角色音乐优先）", ref preview))
        {
            config.IncludeLocalPreview = preview;
            Save();
        }
        ImGui.TextDisabled("仅临时修改本机角色称号。其他同步插件可能将称号分享给他人。");
        if (enabled)
        {
            ImGui.TextUnformatted($"预览 · {titles.Preview ?? "—"}");
            if (titles.Status.Length != 0)
                ImGui.TextDisabled(titles.Status);
            if (titles.Preview != null)
            {
                if (ImGui.SmallButton("恢复称号同步")) titles.ResumeSync();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("用当前歌名或歌词重新接管称号，不重新请求歌词。");
                if (config.TitleMode != Core.Lyrics.CaptionMode.Song)
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton("重新读取歌词")) titles.Reload();
                }
            }
        }
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted("音频转换");
        ImGui.TextWrapped("插件已内置托管解码与编码器，无需安装或指定 FFmpeg。");
        ImGui.Spacing();
        ImGui.TextDisabled("支持 MP3、OGG Vorbis、WAV、AIFF，以及系统编解码可用的 FLAC / M4A / AAC / WMA；输出为 48 kHz Vorbis 或模板原生 MS ADPCM。");
        if (settingsStatus.Length != 0)
            ImGui.TextWrapped(settingsStatus);
    }

    private void RefreshCollection()
    {
        requestedCollection = true;
        collection = null;
        actionStatus = "正在查询 Penumbra…";
        collectionQuery = Task.Run(() => penumbra.GetLocalCollectionAsync(lifetime), lifetime);
    }

    private void EnableAnchoredAndTakeOver(Track track)
    {
        if (!TryBuildBinding(out var binding, out var error))
        {
            actionStatus = error!;
            return;
        }

        SaveBindingToConfig(binding);
        ActivateAnchoredMode(binding);
        actionTrack = null;
        playback.PlayNow(track);
        actionStatus = $"已接管播放队列并停用本地预览，正在实时应用：{track.Title}";
        queueStatus = $"已由「动作替换」接管播放队列（{binding.DisplayName}）。";
    }

    private void TryEnableAnchoredFromQueue(Track? currentTrack)
    {
        if (!TryBuildBinding(out var binding, out var error))
        {
            queueStatus = error!;
            return;
        }

        SaveBindingToConfig(binding);
        ActivateAnchoredMode(binding);
        queueStatus = $"已启用锚定替换（{binding.DisplayName}），本地音频预览已停用。";
        if (currentTrack is not null)
            playback.PlayNow(currentTrack);
    }

    private void ActivateAnchoredMode(AnchoredBinding binding)
    {
        activeAnchored = binding;
        playback.EnableAnchored(
            async (track, reportStatus, token) =>
            {
                var steps = new AnchoredPlaybackSteps(
                    binding,
                    anchoredAction,
                    replacement,
                    penumbra,
                    log);
                var result = await AnchoredPipeline.RunAsync(track, steps, reportStatus, token).ConfigureAwait(false);
                return steps.TriggeredAction
                    ? result
                    : $"已替换并重绘 · {track.Title}（未绑定动作 ID，请手动使用对应动作）";
            },
            token => penumbra.DisableAsync(binding.CollectionId, token));
    }

    private void DeactivateAnchoredMode(string message)
    {
        activeAnchored = null;
        playback.DisableAnchored();
        queueStatus = message;
    }

    private bool TryBuildBinding(out AnchoredBinding binding, out string? error)
    {
        binding = null!;
        var validCollection = collection is { } choice && choice.Id != Guid.Empty && choice.Id == config.CollectionId;
        if (!validCollection)
        {
            error = "请先在「动作替换」页刷新并选用当前角色的 collection。";
            return false;
        }

        if (!HasTemplate())
        {
            error = "请先在「动作替换」页填写有效的 SCD 路径与 Audio 索引。";
            return false;
        }

        string validatedScd;
        try
        {
            validatedScd = PenumbraModFiles.ValidateGamePath(NormalizedScdPath());
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }

        string? validatedTimeline = null;
        var trimmedTimeline = NormalizedTimelinePath();
        if (trimmedTimeline.Length > 0)
        {
            try
            {
                validatedTimeline = PenumbraModFiles.ValidateTimelinePath(trimmedTimeline);
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        var display = actionId > 0
            ? (emote ? $"表情 #{actionId}" : $"动作 #{actionId}")
            : "仅路径替换（未绑定动作）";

        var soundOptions = new ScdSoundOptions(
            Loop: scdLoop,
            AudioType: (ScdAudioType)Math.Clamp(scdAudioType, 0, AudioTypeLabels.Length - 1),
            Volume: scdOverrideVolume ? Math.Clamp(scdVolume, 0.1f, 2.0f) : null);

        binding = new AnchoredBinding(actionId, emote, validatedScd, audioIndex, config.CollectionId, validatedTimeline, display, soundOptions);
        error = null;
        return true;
    }

    private void SaveBindingToConfig(AnchoredBinding binding)
    {
        config.ScdPath = binding.ScdPath;
        config.CustomTimelinePath = binding.TimelinePath ?? "";
        config.AudioIndex = binding.AudioIndex;
        config.ActionId = binding.ActionId;
        config.Emote = binding.IsEmote;
        config.ScdLoop = scdLoop;
        config.ScdAudioType = scdAudioType;
        config.ScdOverrideVolume = scdOverrideVolume;
        config.ScdVolume = scdVolume;
        Save();
    }

    private void StartPublication(Func<CancellationToken, Task<string>> operation, string status)
    {
        publicationCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = publicationCancellation.Token;
        publication = Task.Run(() => operation(token), token);
        actionStatus = status;
    }

    private void ImportFile(string path)
    {
        if (import is not null)
            return;
        try
        {
            var track = local.ImportFile(path);
            localSelection = selected = track;
            actionTrack = null;
            if (!config.MusicFiles.Contains(track.Id, StringComparer.OrdinalIgnoreCase))
            {
                config.MusicFiles.Add(track.Id);
                Save();
            }
            RefreshTracks();
            libraryStatus = $"已导入 {track.Title}。";
        }
        catch (Exception ex) { libraryStatus = Report(ex); }
    }

    private void ImportFolder(string path)
    {
        if (import is not null)
            return;
        libraryStatus = "正在扫描文件夹…";
        var task = Task.Run(() => local.ImportFolder(path, lifetime), lifetime);
        import = FinishFolderImport(task, path);
    }

    private async Task<string> FinishFolderImport(Task<(int Added, bool LimitReached)> task, string path)
    {
        var result = await task.ConfigureAwait(false);
        var text = $"新增 {result.Added} 首曲目。";
        if (result.LimitReached)
            text += "已达到本地曲库上限。";
        pendingFolder = path;
        return text;
    }

    private string? pendingFolder;

    private string RestoreLibrary(string[] files, string[] folders)
    {
        var failed = 0;
        foreach (var path in files)
        {
            lifetime.ThrowIfCancellationRequested();
            try { local.ImportFile(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { failed++; }
        }
        foreach (var folder in folders)
        {
            lifetime.ThrowIfCancellationRequested();
            try { local.ImportFolder(folder, lifetime); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { failed++; }
        }
        return failed == 0 ? "已读取本地曲库。" : $"已读取本地曲库，{failed} 个文件或目录无法恢复。";
    }

    private void RefreshTracks()
    {
        if (pendingFolder is { } folder)
        {
            pendingFolder = null;
            if (!config.MusicFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
            {
                config.MusicFolders.Add(folder);
                Save();
            }
        }
        tracks = local.SearchAsync(filter.Trim(), lifetime).GetAwaiter().GetResult();
        page = 0;
    }

    private bool Save()
    {
        try { save(); return true; }
        catch (Exception ex) { settingsStatus = Report(ex); return false; }
    }

    private string ReadResult<T>(Task<T> task, Func<T, string> result)
    {
        try { return result(task.GetAwaiter().GetResult()); }
        catch (OperationCanceledException) { return "操作已取消。"; }
        catch (Exception ex) { return Report(ex); }
    }

    private string Report(Exception error)
    {
        log.Warning(error, "DJstudio operation failed");
        return error.Message;
    }

    private bool HasTemplate() => audioIndex >= 0 && scdPath.Trim().Length > 0;
    private string NormalizedScdPath() => scdPath.Trim().Replace('\\', '/').ToLowerInvariant();
    private string NormalizedTimelinePath() => customTimelinePath.Trim().Replace('\\', '/').ToLowerInvariant();
    private static string ImGuiLabel(string value) => value.Replace("##", "＃＃", StringComparison.Ordinal);
}

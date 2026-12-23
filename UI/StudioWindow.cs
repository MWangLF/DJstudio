using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using DJstudio.Audio;
using DJstudio.Core;
using DJstudio.Core.Audio;
using DJstudio.Core.Mods;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using DJstudio.Game;
using DJstudio.Penumbra;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow : Window, IDisposable
{
    private const int PageSize = 60;
    private const int AudioTypeCount = 7;
    private const string FileFilter = ".mp3,.ogg,.wav,.flac,.aac,.m4a,.opus,.aiff,.aif,.wma,.wv";
    private static string[] AudioTypeLabels() =>
    [
        T("action.audio_follow"),
        T("action.audio_bgm_duck"),
        T("action.audio_bgm"),
        T("action.audio_se"),
        T("action.audio_voice"),
        T("action.audio_system"),
        T("action.audio_ambient"),
    ];
    private readonly Configuration config;
    private readonly Action save;
    private readonly LocalTrackSource local;
    private readonly TrackSources sources;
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
    private static string[] TitleModes() => [T("lyrics.mode_song"), T("lyrics.mode_lyrics"), T("lyrics.mode_both")];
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
    private Task<LocalizedText>? import;
    private Task<IReadOnlyList<SoundCandidate>>? discovery;
    private Task<TemplateInspection>? inspection;
    private Task<CollectionChoice>? collectionQuery;
    private Task<LocalizedText>? publication;
    private CancellationTokenSource? publicationCancellation;
    private Track? selected; // Last song chosen in either library.
    private CollectionChoice? collection;
    private AnchoredBinding? activeAnchored;
    private string filter = "";
    private LocalizedText libraryStatus;
    private LocalizedText queueStatus;
    private LocalizedText actionStatus;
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
    private bool showCache;
    private readonly Dictionary<string, CollapsibleSectionAnimation> sections = new(StringComparer.Ordinal);
    private readonly AlbumCover cover;
    public Window Mini { get; }
    public Window Transition { get; }
    public Window LyricEditor { get; }
    private int openRequested;
    private bool focusOnOpen;

    public StudioWindow(Configuration config, Action save, LocalTrackSource local, TrackSources sources, MusicHttp http, PlaybackQueue playback,
        ActionSoundCatalog actions, ActionReplacement replacement, PenumbraPublisher penumbra, AnchoredAction anchoredAction,
        CharacterMusic music, HonorificTitles titles, PulsarSender pulsar, IPluginLog log, EmotePicker emotePicker, ModPathPicker modPaths,
        AlbumCover cover, IUiBuilder uiBuilder, CancellationToken lifetime) : base("DJstudio")
    {
        this.config = config;
        this.save = save;
        this.local = local;
        this.sources = sources;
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
        online = new OnlineSearch(config, sources, http, () => Save(), playback.Enqueue, lifetime);
        sourceEditor = new SourceEditor(config, () =>
        {
            online.Refresh();
            cover.Reset();
            recentSelection = null;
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
        this.pulsar = pulsar;
        scdLoop = config.PlaybackOrder.HasValue ? config.PlaybackOrder == PlayOrder.RepeatOne : config.ScdLoop;
        scdAudioType = Math.Clamp(config.ScdAudioType, 0, AudioTypeCount - 1);
        scdOverrideVolume = config.ScdOverrideVolume;
        scdVolume = Math.Clamp(config.ScdVolume <= 0 ? 1.0f : config.ScdVolume, 0.1f, 2.0f);
        this.cover = cover;
        Mini = new MiniWindow(this);
        Transition = new TransitionWindow(this);
        LyricEditor = new LyricEditorWindow(this);
        InitLyricPreview(uiBuilder.FontAtlas);
        InitFloatingLyrics(uiBuilder);
        Flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        AllowClickthrough = AllowPinning = AllowBackgroundBlur = false;
        DisableFadeInFadeOut = true;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(848, 508), MaximumSize = new Vector2(float.MaxValue) };
        Size = new Vector2(888, 570);
        SizeCondition = ImGuiCond.FirstUseEver;
        RebuildFolderChoices(config.MusicFolderView);
        ReloadLibrary();
    }

    public void Poll()
    {
        state = playback.Snapshot();
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        var open = Interlocked.Exchange(ref openRequested, 0) != 0;
        if (Interlocked.Exchange(ref penumbraDirectoryRequested, null) is { } requestedDirectory)
        {
            open = true;
            currentPage = Page.Actions;
            penumbraDirectoryToBrowse = requestedDirectory;
        }
        if (pendingSwitchToMain)
        {
            pendingSwitchToMain = false;
            SwitchToMain();
        }
        if (pendingSwitchToMini)
        {
            pendingSwitchToMini = false;
            BeginMiniMorph();
        }
        if (open)
        {
            if (Mini.IsOpen || pendingSwitchToMini || modeTransition.Active && modeTransition.Destination == WindowModeTransition.Target.Mini)
                SwitchToMain();
            else if (!(modeTransition.Active && modeTransition.Destination == WindowModeTransition.Target.Main))
            {
                pendingSwitchToMini = false;
                DisableWindowSounds = false;
                Transition.IsOpen = false;
                Mini.IsOpen = false;
                IsOpen = true;
                focusOnOpen = true;
                // A saved binding can be activated from any page, before DrawActions has run.
                if (config.CollectionId != Guid.Empty && collectionQuery == null && collection?.Id != config.CollectionId)
                    RefreshCollection();
            }
        }
        if (modeTransition.Active && modeTransition.Step(dt))
        {
            Transition.IsOpen = false;
            if (modeTransition.CompletedTarget == WindowModeTransition.Target.Mini)
            {
                CloseLyricPreview(immediate: true);
                Mini.IsOpen = true;
                focusMini = true;
            }
            else if (modeTransition.CompletedTarget == WindowModeTransition.Target.Main)
            {
                IsOpen = true;
                focusOnOpen = true;
                if (config.CollectionId != Guid.Empty && collectionQuery == null && collection?.Id != config.CollectionId)
                    RefreshCollection();
            }
        }
        if (!IsOpen)
        {
            if (!LyricEditor.IsOpen) CancelAllCombos();
            if (!Mini.IsOpen && !LyricEditor.IsOpen && !FloatingLyrics.IsOpen) CancelFloatingOverlays();
            else OverlayAnim.CloseContextMenu();
        }
        else if (!pendingSwitchToMini && !modeTransition.Active)
        {
            DisableWindowSounds = false;
        }
        if (!IsOpen && !Mini.IsOpen && !Transition.IsOpen && !modeTransition.Active) cover.Reset();
        online.PollCollection();
        PollDownload();
        PollLyricEditor();
        PollLyricPreview(dt);
        PollFloatingLyrics(dt);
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
        if (import is { IsCompleted: true } importTask)
        {
            import = null;
            libraryStatus = ReadResult(importTask, result => result);
            if (pendingFolder is { } folder)
            {
                pendingFolder = null;
                if (!config.MusicFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)) config.MusicFolders.Add(folder);
                RebuildFolderChoices(folder);
                filter = "";
                Save();
            }
            RefreshTracks();
        }
        if (discovery is { IsCompleted: true } actionTask)
        {
            discovery = null;
            actionStatus = ReadResult(actionTask, result =>
            {
                candidates = result;
                if (scdPath.Length == 0 && result.Count == 1 && result[0].AudioIndex is int audio)
                {
                    scdPath = result[0].ScdPath;
                    audioIndex = audio;
                }
                return result.Count == 0
                    ? L("action.discovery_none")
                    : L("action.discovery_found", result.Count);
            });
        }
        if (inspection is { IsCompleted: true } inspectionTask)
        {
            inspection = null;
            actionStatus = ReadResult(inspectionTask, info =>
                L("action.inspect_result", info.SourceLabel, info.Audio.Codec, info.Audio.Channels, info.Audio.SampleRate));
        }
        if (collectionQuery is { IsCompleted: true } collectionTask)
        {
            collectionQuery = null;
            actionStatus = ReadResult(collectionTask, result =>
            {
                collection = result;
                if (result.Id == Guid.Empty)
                    return result.NameKey != null ? L(result.NameKey) : LocalizedText.FromLiteral(result.Name);
                return L(result.IndividualSet ? "action.collection_indiv" : "action.collection_shared");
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

    public void DrawDialogs()
    {
        if (config.FloatingLyricsEnabled && config.FloatingLyricsLocked)
            DrawLockedFloatingLyrics();
        if (!IsOpen && !Mini.IsOpen && !LyricEditor.IsOpen && !FloatingLyrics.IsOpen) return;
        Push();
        try
        {
            EndComboFrame();
            EndMarqueeFrame();
            EndFloatingOverlays(IsOpen ? DrawTrackMenuOverlayContent : null, IsOpen ? activeMenuSubHint : null);
        }
        finally { Pop(); }
        Push(dialog: true);
        try { dialogs.Draw(); }
        finally { Pop(); }
    }

    public void RequestOpen() => Interlocked.Exchange(ref openRequested, 1);

    public void OpenPenumbraMod(string directory) => Interlocked.Exchange(ref penumbraDirectoryRequested, directory);

    public override void PreDraw()
    {
        Push();
        if (pendingMainRect is { } rect)
        {
            ImGui.SetNextWindowPos(rect.Min, ImGuiCond.Always);
            ImGui.SetNextWindowSize(rect.Size, ImGuiCond.Always);
            pendingMainRect = null;
        }
        if (!focusOnOpen)
            return;
        focusOnOpen = false;
        ImGui.SetNextWindowCollapsed(false);
        ImGui.SetNextWindowFocus();
    }

    public override void PostDraw() => Pop();

    public void Dispose()
    {
        DisposeLyricEditor();
        DisposeLyricPreview();
        DisposeFloatingLyrics();
        CancelAllCombos(clear: true);
        CancelAllMarquees(clear: true);
        CancelFloatingOverlays(clear: true);
        cover.Reset();
        CancelDownload();
        online.Dispose();
        dialogs.Reset();
    }

    private (int Id, bool Emote, string Lang, string Name)? displayAction;

    private string ActionName()
    {
        if (displayAction is not { } current || current.Id != actionId || current.Emote != emote || current.Lang != CurrentLanguage)
            displayAction = (actionId, emote, CurrentLanguage, actions.DisplayName(actionId, emote));
        return displayAction.Value.Name;
    }

    private void DrawActions()
    {
        if (!morphRendering && !requestedCollection)
            RefreshCollection();

        var effectiveTrack = actionTrack ?? state.Current ?? selected;
        ImGui.SameLine();
        if (ImGui.SmallButton($"{T("action.repick_track")}##repick_track")) currentPage = lastLibrary;
        ImGui.Separator();
        ImGui.TextColored(Highlight, effectiveTrack?.Title ?? T("action.pick_track_prompt"));
        if (effectiveTrack?.Online != null)
            ImGui.TextWrapped(T("action.mod_auth_note"));

        ImGui.BeginDisabled(publication is not null);
        ImGui.BeginDisabled(discovery is not null || inspection is not null);
        if (!morphRendering && penumbraDirectoryToBrowse is { } directory)
        {
            modPaths.Open(directory);
            penumbraDirectoryToBrowse = null;
        }
        if (ImGui.Button($"{T("action.search_emote")}##search_emote")) emotePicker.Open();
        ImGui.SameLine();
        ImGui.TextUnformatted(ActionName());
        if (ImGui.Button($"{T("action.pick_penumbra")}##pick_penumbra")) modPaths.Open(null);
        ImGui.SameLine();
        ImGui.BeginDisabled(actionId <= 0);
        if (ImGui.Button($"{T("action.find_sound")}##find_sound")) FindSelectedAction();
        ImGui.SameLine();
        if (ImGui.Button($"{T("action.create_path")}##create_path")) CreateAudioPathForAction();
        ImGui.EndDisabled();
        if (scdPath.Length > 0)
        {
            ImGui.TextDisabled(T("action.path_summary", T(customTimelinePath.Length > 0 ? "action.badge_new" : "action.badge_template"), Path.GetFileName(scdPath), audioIndex));
            Hint(scdPath);
        }
        if (candidates.Count > 0)
            DrawAnimatedSection("action_candidates", $"{T("action.candidates_header", candidates.Count)}###candidates", DrawCandidates,
                headerFlags: scdPath.Length == 0 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);
        ImGui.EndDisabled();

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(T("action.collection_label", collection?.DisplayName ?? T("action.collection_unread")));
        ImGui.SameLine();
        ImGui.BeginDisabled(collectionQuery != null);
        if (ImGui.Button($"{T("common.refresh")}##refresh_col")) RefreshCollection();
        ImGui.EndDisabled();
        var validCollection = collection is { } choice && choice.Id != Guid.Empty;
        if (validCollection && collection is { } current && config.CollectionId != current.Id)
        {
            ImGui.SameLine();
            if (ImGui.Button($"{T("action.use_collection")}##use_col"))
            {
                config.CollectionId = current.Id;
                Save();
                actionStatus = L("action.collection_selected");
            }
        }
        DrawAnimatedSection("action_audio", $"{T("action.audio_settings")}###action_audio", () =>
        {
            if (ImGui.Checkbox($"{T("action.scd_loop")}##scd_loop", ref scdLoop)) SetPlaybackOrder(scdLoop ? PlayOrder.RepeatOne : PlayOrder.Sequential);
            Hint(T("action.scd_loop_hint"));
            var audioTypeLbl = T("action.audio_type");
            Combo($"{audioTypeLbl}##scd_audio_type", ref scdAudioType, AudioTypeLabels(),
                MathF.Max(1f, ImGui.GetContentRegionAvail().X - MathF.Max(95 * G, ImGui.CalcTextSize(audioTypeLbl).X + 16 * G)));
            ImGui.Checkbox($"{T("action.override_volume")}##scd_override_vol", ref scdOverrideVolume);
            if (scdOverrideVolume)
            {
                ImGui.SameLine();
                ImGui.SetNextItemWidth(-1);
                ImGui.SliderFloat("##scdVolume", ref scdVolume, 0.1f, 2.0f, "%.2fx");
            }
        });
        ImGui.BeginDisabled(discovery != null || inspection != null);
        DrawAnimatedSection("action_advanced", $"{T("action.advanced")}###action_advanced", () =>
        {
            var changed = ImGui.Checkbox($"{T("action.emote_id_check")}##is_emote_id", ref emote);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(140 * G);
            if (ImGui.InputInt($"{T("action.action_emote_id")}##action_id", ref actionId) || changed)
            {
                candidates = [];
                if (customTimelinePath.Length > 0) scdPath = "";
                customTimelinePath = "";
            }
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##scdPath", T("action.scd_path_hint"), ref scdPath, 255);
            if (customTimelinePath.Length > 0)
            {
                ImGui.TextWrapped(T("action.custom_timeline", customTimelinePath));
                if (ImGui.SmallButton($"{T("action.clear_timeline")}##clear_tl")) customTimelinePath = "";
            }
            ImGui.SetNextItemWidth(130 * G);
            ImGui.InputInt($"{T("action.audio_index")}##audio_index", ref audioIndex);
            ImGui.SameLine();
            ImGui.BeginDisabled(!HasTemplate());
            if (ImGui.Button($"{T("action.inspect_template")}##inspect_tpl")) InspectTemplate();
            ImGui.EndDisabled();
        });
        ImGui.EndDisabled();
        ImGui.Spacing();
        var assigned = validCollection && collection?.Id == config.CollectionId;
        var ready = assigned && effectiveTrack != null && HasTemplate() && inspection == null && discovery == null;
        ImGui.TextWrapped(T(actionId > 0 ? "action.apply_desc_trigger" : "action.apply_desc_manual"));
        var disableLbl = T("action.disable_btn");
        var disableW = ImGui.CalcTextSize(disableLbl).X + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetStyle().ItemSpacing.X + 4 * G;
        ImGui.BeginDisabled(!ready);
        if (Primary($"{T(actionId > 0 ? "action.apply_trigger" : "action.apply_takeover")}##apply_action",
            MathF.Max(120 * G, ImGui.GetContentRegionAvail().X - disableW)) && effectiveTrack != null)
            EnableAnchoredAndTakeOver(effectiveTrack);
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(!assigned);
        if (ImGui.Button($"{disableLbl}##disable_action"))
        {
            DeactivateAnchoredMode(L("action.disabled_local"));
            var id = config.CollectionId;
            StartPublication(async token =>
            {
                await penumbra.DisableAsync(id, token).ConfigureAwait(false);
                return L("action.disabled_future");
            }, L("action.disabling"));
        }
        ImGui.EndDisabled();
        ImGui.EndDisabled();
        if (publication is not null && ImGui.Button($"{T("common.cancel")}##cancel_pub"))
            publicationCancellation?.Cancel();
        if (!actionStatus.IsEmpty)
            ImGui.TextWrapped(actionStatus.Resolve());

        if (!morphRendering && emotePicker.Draw() is { } chosenEmote)
        {
            emote = true;
            actionId = checked((int)chosenEmote.Id);
            scdPath = "";
            customTimelinePath = "";
            audioIndex = 0;
            FindSelectedAction();
        }
        if (!morphRendering && modPaths.Draw() is { } path)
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
        actionStatus = L("action.reading_client");
    }

    private void CreateAudioPathForAction()
    {
        if (actionId <= 0)
        {
            actionStatus = L("action.need_valid_id");
            return;
        }

        var timeline = actions.FindPrimaryTimeline((uint)actionId, emote);
        if (timeline is null)
        {
            actionStatus = L("action.no_timeline");
            return;
        }

        candidates = [];
        customTimelinePath = timeline.TimelinePath;
        scdPath = $"sound/djstudio/{(emote ? "emote" : "action")}_{actionId}.scd";
        audioIndex = 0;
        actionStatus = L(timeline.ExistsInGame ? "action.created_path_preserve" : "action.created_path_simple", scdPath, timeline.TimelinePath);
    }

    private void InspectTemplate()
    {
        var path = NormalizedScdPath();
        var index = audioIndex;
        inspection = Task.Run(() => replacement.InspectAsync(path, index, lifetime), lifetime);
        actionStatus = L("action.inspecting");
    }

    private void DrawCandidates()
    {
        if (candidates.Count == 0)
            return;
        if (ImGui.BeginChild("##action_candidates_list", new Vector2(0, Math.Min(candidates.Count, 6) * ImGui.GetTextLineHeightWithSpacing() + 8)))
        {
            for (var index = 0; index < candidates.Count; index++)
            {
                var candidate = candidates[index];
                ImGui.PushID(index);
                var sound = candidate.SoundIndex?.ToString() ?? T("common.unknown");
                if (ImGui.Selectable($"{ImGuiLabel(candidate.Stage)} · {ImGuiLabel(candidate.ScdPath)} · Sound {sound}###candidate",
                    candidate.ScdPath == NormalizedScdPath()))
                {
                    scdPath = candidate.ScdPath;
                    customTimelinePath = "";
                    audioIndex = candidate.AudioIndex ?? -1;
                    if (audioIndex < 0)
                        actionStatus = L("action.candidate_ambiguous");
                }
                Hint(candidate.ResourcePath);
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    private void DrawCache()
    {
        ImGui.BeginDisabled(import != null || download != null);
        if (ImGui.Button($"{T("storage.select_folder")}##pick_storage_cfg")) PickStorage();
        ImGui.EndDisabled();
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(config.MusicCacheFolder.Length == 0 ? T("storage.not_selected") : MusicStorage.Root(config.MusicCacheFolder));
        ImGui.TextDisabled(T("storage.folder_desc"));
        ImGui.SetNextItemWidth(115 * G);
        if (ImGui.InputInt($"{T("storage.cache_limit_label")}##cache_limit", ref cacheLimit, 1, 5))
            cacheLimit = Math.Clamp(cacheLimit, 0, MusicCache.MaximumSongs);
        ImGui.SameLine();
        ImGui.BeginDisabled(cacheLimit == config.MusicCacheLimit);
        if (ImGui.Button($"{T("storage.apply_limit")}##apply_cache_limit")) ApplyCacheSettings();
        ImGui.EndDisabled();
        ImGui.TextDisabled(T("storage.cache_limit_hint", MusicCache.MaximumSongs));
        ImGui.TextDisabled(T("storage.cache_keep_note"));
        ImGui.TextWrapped(cache.Status);
        ImGui.PopTextWrapPos();
        if (ImGui.Button($"{T("storage.view_recent")}##view_recent_cfg")) currentPage = Page.Recent;
    }

    private void ApplyCacheSettings()
    {
        config.MusicCacheLimit = cacheLimit;
        _ = cache.ConfigureAsync(config.MusicCacheFolder, cacheLimit);
        Save();
    }

    private bool DrawAnimatedSection(string id, string label, Action drawContent, bool? forceOpen = null, bool scrollToHeader = false,
        ImGuiTreeNodeFlags headerFlags = ImGuiTreeNodeFlags.None)
    {
        if (morphRendering)
        {
            var hasAnim = sections.TryGetValue(id, out var existing);
            var isOpen = hasAnim ? existing!.IsOpen : headerFlags.HasFlag(ImGuiTreeNodeFlags.DefaultOpen);
            ImGui.SetNextItemOpen(isOpen, ImGuiCond.Always);
            ImGui.CollapsingHeader(label, headerFlags);
            if (!isOpen && (!hasAnim || existing!.Progress <= 0.002f)) return false;
            if (!hasAnim || existing!.Progress >= 0.998f)
            {
                drawContent();
                return true;
            }
            var h = existing.VisibleHeight;
            var alpha = ImGui.GetStyle().Alpha;
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, alpha * existing.ContentAlpha);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            var previewFlags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse |
                               ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoInputs;
            var visible = ImGui.BeginChild($"##anim_sec_{id}", new Vector2(0, h), false, previewFlags);
            ImGui.PopStyleVar();
            if (visible) drawContent();
            ImGui.EndChild();
            ImGui.PopStyleVar();
            return isOpen;
        }
        if (forceOpen.HasValue) ImGui.SetNextItemOpen(forceOpen.Value);
        var open = ImGui.CollapsingHeader(label, headerFlags);
        if (scrollToHeader) ImGui.SetScrollHereY(0f);
        if (!sections.TryGetValue(id, out var anim)) sections[id] = anim = new CollapsibleSectionAnimation();
        var mode = anim.Step(open, dragDt);
        if (mode == SectionRenderMode.Hidden) return false;
        var spacingY = ImGui.GetStyle().ItemSpacing.Y;
        if (mode == SectionRenderMode.Expanded)
        {
            var startY = ImGui.GetCursorPosY();
            drawContent();
            anim.RecordHeight(ImGui.GetCursorPosY() - startY - spacingY);
            return true;
        }
        var height = anim.VisibleHeight;
        var prevAlpha = ImGui.GetStyle().Alpha;
        // Push Alpha first, then zero WindowPadding so only the clipping child has no extra inset.
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, prevAlpha * anim.ContentAlpha);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse |
                    ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoNav;
        if (!open) flags |= ImGuiWindowFlags.NoInputs;
        var shown = ImGui.BeginChild($"##anim_sec_{id}", new Vector2(0, height), false, flags);
        ImGui.PopStyleVar();
        if (shown)
        {
            var startY = ImGui.GetCursorPosY();
            drawContent();
            if (open) anim.RecordHeight(ImGui.GetCursorPosY() - startY - spacingY);
        }
        ImGui.EndChild();
        ImGui.PopStyleVar();
        return open;
    }

    private void DrawLanguageSettings()
    {
        var labels = new string[SupportedLanguages.Length + 1];
        labels[0] = T("settings.language_auto", NativeName(DetectedGameLanguage));
        var idx = 0;
        for (var i = 0; i < SupportedLanguages.Length; i++)
        {
            labels[i + 1] = SupportedLanguages[i].NativeName;
            if (Preference == SupportedLanguages[i].Code) idx = i + 1;
        }
        var lbl = T("settings.language_label");
        var width = MathF.Max(140 * G, ImGui.GetContentRegionAvail().X - MathF.Max(98 * G, ImGui.CalcTextSize(lbl).X + 18 * G));
        if (Combo($"{lbl}##ui_language", ref idx, labels, width))
        {
            config.Language = idx == 0 ? Auto : SupportedLanguages[idx - 1].Code;
            SetPreference(config.Language);
            Save();
        }
        ImGui.PushTextWrapPos(0);
        ImGui.TextDisabled(T("settings.language_hint"));
        ImGui.PopTextWrapPos();
    }

    private void DrawSettings()
    {
        ImGui.Separator();
        DrawAnimatedSection("settings_language", $"{T("settings.language_section")}###settings_language", DrawLanguageSettings,
            headerFlags: ImGuiTreeNodeFlags.DefaultOpen);

        bool? openSources = !morphRendering && showSourceEditor ? true : !morphRendering && showCache ? false : null;
        if (!morphRendering && showSourceEditor)
        {
            ImGui.SetScrollY(0);
            showSourceEditor = false;
        }
        DrawAnimatedSection("settings_sources", $"{T("settings.sources")}###settings_sources", () => sourceEditor.Draw(), openSources);

        bool? openCache = !morphRendering && showCache ? true : null;
        if (!morphRendering && showCache)
        {
            ImGui.SetScrollY(0);
            showCache = false;
        }
        DrawAnimatedSection("settings_cache", $"{T("settings.cache_storage")}###settings_cache", DrawCache, openCache);

        DrawAnimatedSection("settings_audio", $"{T("settings.audio_conv")}###settings_audio", () =>
            ImGui.TextWrapped(T("settings.audio_conv_desc")));

        var scrollPulsar = !morphRendering && showPulsarSettings;
        bool? openPulsar = scrollPulsar ? true : null;
        if (!morphRendering) showPulsarSettings = false;
        DrawAnimatedSection("settings_pulsar", $"{T("settings.pulsar")}###settings_pulsar", DrawPulsarSettings, openPulsar, scrollToHeader: scrollPulsar);

        if (settingsStatus.Length != 0) ImGui.TextWrapped(settingsStatus);
    }

    private void DrawLyrics()
    {
        ImGui.Separator();
        ImGui.PushTextWrapPos(0);
        ImGui.TextDisabled(titles.Connection);
        var enabled = config.HonorificEnabled;
        if (ImGui.Checkbox($"{T("lyrics.enable_honorific")}##enable_honorific", ref enabled))
        {
            config.HonorificEnabled = enabled;
            Save();
        }
        var mode = (int)config.TitleMode;
        if (Combo($"{T("lyrics.display_mode")}##title_mode", ref mode, TitleModes(), 200 * G))
        {
            config.TitleMode = (Core.Lyrics.CaptionMode)mode;
            Save();
        }
        if (config.TitleMode != Core.Lyrics.CaptionMode.Song)
        {
            var advance = config.LyricAdvanceMs;
            ImGui.SetNextItemWidth(200 * G);
            if (ImGui.InputInt($"{T("lyrics.advance_ms")}##lyric_advance", ref advance, 100, 1000))
            {
                config.LyricAdvanceMs = Math.Clamp(advance, -30000, 30000);
                Save();
            }
            ImGui.TextDisabled(T("lyrics.advance_hint"));
        }
        var preview = config.IncludeLocalPreview;
        if (ImGui.Checkbox($"{T("lyrics.include_preview")}##include_preview", ref preview))
        {
            config.IncludeLocalPreview = preview;
            Save();
        }
        ImGui.TextDisabled(T("lyrics.scope_note"));
        ImGui.TextDisabled(T("lyrics.temp_note"));
        DrawLyricBindings();
        var scrollFloating = !morphRendering && showFloatingSettings;
        bool? openFloating = scrollFloating ? true : null;
        if (!morphRendering) showFloatingSettings = false;
        DrawAnimatedSection("lyrics_floating", $"{T("lyrics.floating_section")}###lyrics_floating", DrawFloatingLyricsSettings, openFloating,
            scrollToHeader: scrollFloating, headerFlags: ImGuiTreeNodeFlags.DefaultOpen);
        if (enabled)
        {
            ImGui.TextUnformatted(T("lyrics.preview_label", titles.Preview ?? T("common.none_dash")));
            if (titles.Status.Length != 0)
                ImGui.TextDisabled(titles.Status);
            if (titles.Preview != null)
            {
                if (ImGui.SmallButton($"{T("queue.resume_title_sync")}##resume_sync_l")) titles.ResumeSync();
                Hint(T("lyrics.resume_sync_hint"));
                if (config.TitleMode != Core.Lyrics.CaptionMode.Song)
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton($"{T("lyrics.reload_btn")}##reload_lyrics")) titles.Reload();
                }
            }
        }
        ImGui.PopTextWrapPos();
    }

    private void RefreshCollection()
    {
        requestedCollection = true;
        collection = null;
        actionStatus = L("action.querying_penumbra");
        collectionQuery = Task.Run(() => penumbra.GetLocalCollectionAsync(lifetime), lifetime);
    }

    private void EnableAnchoredAndTakeOver(Track track)
    {
        if (!TryBuildBinding(out var binding, out var error))
        {
            actionStatus = error;
            return;
        }

        SaveBindingToConfig(binding);
        ActivateAnchoredMode(binding);
        actionTrack = null;
        playback.PlayNow(track);
        actionStatus = L("action.takeover_status", track.Title);
        queueStatus = L("action.takeover_queue", LocalizedText.FromFunc(() => AnchoredDisplayName(binding)));
    }

    private void TryEnableAnchoredFromQueue(Track? currentTrack)
    {
        if (!TryBuildBinding(out var binding, out var error))
        {
            queueStatus = error;
            actionStatus = queueStatus;
            return;
        }

        SaveBindingToConfig(binding);
        ActivateAnchoredMode(binding);
        queueStatus = L("action.enabled_queue", LocalizedText.FromFunc(() => AnchoredDisplayName(binding)));
        if (currentTrack is not null)
            playback.PlayNow(currentTrack);
    }

    private void ActivateAnchoredMode(AnchoredBinding binding)
    {
        activeAnchored = binding;
        pulsar.End();
        if (scdLoop) playback.SetOrder(PlayOrder.RepeatOne);
        playback.EnableAnchored(new AnchoredSession(binding, anchoredAction, replacement, penumbra, log, music),
            token => penumbra.DisableAsync(binding.CollectionId, token));
    }

    private void DeactivateAnchoredMode(LocalizedText message)
    {
        activeAnchored = null;
        pulsar.End();
        playback.DisableAnchored();
        queueStatus = message;
    }

    private bool TryBuildBinding(out AnchoredBinding binding, out LocalizedText error)
    {
        binding = null!;
        var validCollection = collection is { } choice && choice.Id != Guid.Empty && choice.Id == config.CollectionId;
        if (!validCollection)
        {
            error = L("action.err_need_collection");
            return false;
        }

        if (!HasTemplate())
        {
            error = L("action.err_need_scd");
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

        var display = ActionName();

        var soundOptions = new ScdSoundOptions(
            Loop: scdLoop,
            AudioType: (ScdAudioType)Math.Clamp(scdAudioType, 0, AudioTypeLabels().Length - 1),
            Volume: scdOverrideVolume ? Math.Clamp(scdVolume, 0.1f, 2.0f) : null);

        binding = new AnchoredBinding(actionId, emote, validatedScd, audioIndex, config.CollectionId, validatedTimeline, display, soundOptions);
        error = LocalizedText.Empty;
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

    private (int Id, bool Emote, string Lang, string Name)? displayAnchoredAction;

    private string AnchoredDisplayName(AnchoredBinding binding)
    {
        if (displayAnchoredAction is not { } cur || cur.Id != binding.ActionId || cur.Emote != binding.IsEmote || cur.Lang != CurrentLanguage)
            displayAnchoredAction = (binding.ActionId, binding.IsEmote, CurrentLanguage, actions.DisplayName(binding.ActionId, binding.IsEmote));
        return displayAnchoredAction.Value.Name;
    }

    private void StartPublication(Func<CancellationToken, Task<LocalizedText>> operation, LocalizedText status)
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
            if (!config.MusicFiles.Contains(track.Id, StringComparer.OrdinalIgnoreCase)) config.MusicFiles.Add(track.Id);
            RebuildFolderChoices(LibraryFolders.Singles);
            filter = "";
            RefreshTracks();
            SelectImportedTrack(track);
            Save();
            libraryStatus = L("library.imported", track.Title);
        }
        catch (Exception ex) { libraryStatus = Report(ex); }
    }

    private void ImportFolder(string path)
    {
        if (import is not null)
            return;
        libraryStatus = L("library.scanning");
        var task = Task.Run(() => local.ImportFolder(path, lifetime), lifetime);
        import = FinishFolderImport(task, path);
    }

    private async Task<LocalizedText> FinishFolderImport(Task<(int Added, bool LimitReached)> task, string path)
    {
        var result = await task.ConfigureAwait(false);
        pendingFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return LocalizedText.FromFunc(() => result.LimitReached
            ? T("library.added_count", result.Added) + T("library.limit_reached")
            : T("library.added_count", result.Added));
    }

    private string? pendingFolder;

    private void ReloadLibrary()
    {
        var files = config.MusicFiles.ToArray();
        var folders = config.MusicFolders.ToArray();
        var storage = config.MusicCacheFolder;
        libraryStatus = L("library.loading");
        import = Task.Run(() =>
        {
            var failed = local.Reload(files, folders, storage, lifetime);
            return failed == 0 ? LocalizedText.Empty : L("library.loaded_partial", failed);
        }, lifetime);
    }

    private void RefreshTracks()
    {
        var matches = local.SearchAsync(filter.Trim(), lifetime).GetAwaiter().GetResult();
        tracks = OrderedLibrary(matches);
        page = 0;
        resetLibraryScroll = true;
        revealSelection = false;
        if (localSelection != null && !tracks.Contains(localSelection))
        {
            if (selected == localSelection) selected = null;
            localSelection = null;
        }
    }

    private bool Save()
    {
        try { save(); return true; }
        catch (Exception ex) { settingsStatus = Report(ex); return false; }
    }

    private LocalizedText ReadResult<T>(Task<T> task, Func<T, LocalizedText> result)
    {
        try { return result(task.GetAwaiter().GetResult()); }
        catch (OperationCanceledException) { return L("common.cancelled"); }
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

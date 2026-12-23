using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using DJstudio.Core.Lyrics;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private const string LyricImportPopup = "导入歌词文件##DJstudioLyricImport";
    private const string LyricPastePopup = "粘贴纯歌词##DJstudioLyricPaste";
    private const string LyricTemplate = "[00:00.00]\n";

    private bool focusLyricEditor;
    private LyricDocument lyricDoc = LyricDocument.Parse(LyricTemplate);
    private string lyricEditorText = "";
    private string lyricEditorFileName = "";
    private string? lyricEditorSavedPath;
    private string? lyricEditorSourcePath;
    private bool lyricEditorDirty;
    private bool lyricEditorLiveSync = true;
    private bool lyricEditorAutoScroll = true;
    private bool lyricEditorRawMode;
    private bool lyricTimelinePickMode;
    private bool lyricTimelineRightDragging;
    private int lyricSelectedRow;
    private int editingTimeRow = -1;
    private string editingTimeText = "";
    private int pendingFocusLyricRow = -1;
    private bool pendingScrollToSelectedRow;
    private string lyricEditorStatus = "";
    private string? lyricEditorParseError;
    private TimedLyrics? lyricEditorParsed;
    private int lyricEditorLastLine = -1;
    private int lyricImportTab;
    private string lyricImportFilter = "";
    private string lyricPasteBuffer = "";
    private bool openLyricImportPopup;
    private bool openLyricPastePopup;
    private IReadOnlyList<LyricFileEntry> downloadedLyrics = [];
    private IReadOnlyList<LyricFileEntry> savedLyrics = [];
    private Task<(Track Track, string? Text, string? Error)>? lyricFetchTask;
    private CancellationTokenSource? lyricFetchCancel;
    private SongCaption? lyricPreviewCaption;
    private (string Title, CaptionMode Mode, bool StripArtist) lyricPreviewKey;

    private readonly record struct LyricPlaybackContext(
        Track? Track,
        string Title,
        string ModeLabel,
        double? Position,
        double? Duration,
        bool Playing,
        bool CanTogglePause,
        Action? TogglePause,
        bool CanSeek,
        Action<double>? Seek,
        double? LoopStart,
        double? LoopEnd);

    private sealed class LyricEditorWindow : Window
    {
        private readonly StudioWindow owner;

        public LyricEditorWindow(StudioWindow owner) : base("实时歌词编辑器###DJstudioLyricEditor")
        {
            this.owner = owner;
            Size = new Vector2(1140, 700);
            SizeCondition = ImGuiCond.FirstUseEver;
            SizeConstraints = new WindowSizeConstraints
            {
                MinimumSize = new Vector2(880, 660),
                MaximumSize = new Vector2(float.MaxValue),
            };
            Flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
            AllowClickthrough = AllowPinning = AllowBackgroundBlur = false;
            DisableFadeInFadeOut = true;
        }

        public override void PreDraw()
        {
            Push();
            if (!owner.focusLyricEditor) return;
            owner.focusLyricEditor = false;
            ImGui.SetNextWindowCollapsed(false);
            ImGui.SetNextWindowFocus();
        }

        public override void PostDraw() => Pop();

        public override void OnClose() => owner.OnLyricEditorClosed();

        public override void Draw() => owner.DrawLyricEditor();
    }

    private void OpenLyricEditor()
    {
        LyricEditor.IsOpen = true;
        focusLyricEditor = true;
        if (lyricEditorText.Length == 0 && !lyricEditorDirty)
            TryLoadInitialLyric();
        SyncLyricEditorLive();
    }

    private void CloseLyricEditor()
    {
        LyricEditor.IsOpen = false;
        OnLyricEditorClosed();
    }

    private void OnLyricEditorClosed()
    {
        CancelLyricFetch();
        editingTimeRow = -1;
        lyricTimelineRightDragging = false;
        titles.ClearLiveLyrics();
    }

    private void DisposeLyricEditor()
    {
        CancelLyricFetch();
        titles.ClearLiveLyrics();
    }

    private void CancelLyricFetch()
    {
        if (lyricFetchCancel != null)
        {
            lyricFetchCancel.Cancel();
            lyricFetchCancel.Dispose();
            lyricFetchCancel = null;
        }
        lyricFetchTask = null;
    }

    private void PollLyricEditor()
    {
        if (lyricFetchTask is not { IsCompleted: true } task) return;
        lyricFetchTask = null;
        var cancelled = lyricFetchCancel?.IsCancellationRequested == true;
        lyricFetchCancel?.Dispose();
        lyricFetchCancel = null;
        if (cancelled) return;
        try
        {
            var (track, text, error) = task.GetAwaiter().GetResult();
            if (error != null)
            {
                lyricEditorStatus = $"读取在线歌词失败：{error}";
                return;
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                lyricEditorStatus = $"「{SongName(track)}」未找到在线歌词，可点左侧「新建」或「粘贴纯歌词」开始编辑。";
                return;
            }
            ApplyLoadedLyric(text, SongName(track), savedPath: null, sourcePath: null, $"已载入在线歌词：{SongName(track)}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { lyricEditorStatus = $"读取歌词失败：{ex.Message}"; }
    }

    private LyricPlaybackContext GetLyricPlaybackContext()
    {
        var snap = state;
        var localPos = playback.LocalPosition(out var mode);
        if (mode == PlaybackMode.Pulsar)
        {
            if (pulsar.External is { Path.Length: > 0 } ext)
            {
                var track = new Track("local", ext.Path, ext.Title, "");
                var canCtrl = !pulsar.Busy && ext.Duration > 0;
                return new(
                    track,
                    ext.Title.Length > 0 ? ext.Title : SongName(track),
                    "Pulsar · Beefweb",
                    ext.Position,
                    ext.Duration > 0 ? ext.Duration : null,
                    ext.Playing,
                    canCtrl,
                    canCtrl ? () => pulsar.Control(ext.Playing ? "pause" : "play", ext.Epoch) : null,
                    canCtrl,
                    canCtrl ? sec => pulsar.Control("seek", ext.Epoch, sec) : null,
                    null,
                    null);
            }
            if (localPos != null)
            {
                var runId = snap?.RunId ?? localPos.Id;
                var canPause = snap?.CanPause ?? true;
                return new(
                    localPos.Track,
                    SongName(localPos.Track),
                    localPos.Playing ? "Pulsar · 队列" : "Pulsar · 已暂停",
                    localPos.Seconds,
                    localPos.Duration > 0 ? localPos.Duration : null,
                    localPos.Playing,
                    canPause,
                    canPause ? () => playback.TogglePause(runId) : null,
                    localPos.CanSeek && localPos.Duration > 0,
                    localPos.CanSeek ? sec => _ = playback.SeekAsync(localPos.Id, sec) : null,
                    null,
                    null);
            }
        }
        else
        {
            if (music.Current is { Track: { } gameTrack } game)
            {
                return new(
                    gameTrack,
                    SongName(gameTrack),
                    "锚定替换 · 角色音乐",
                    game.Position,
                    game.Timing?.Duration,
                    true,
                    false,
                    null,
                    false,
                    null,
                    game.Timing?.LoopStart,
                    game.Timing?.LoopEnd);
            }
            if (localPos != null)
            {
                var runId = snap?.RunId ?? localPos.Id;
                var canPause = snap?.CanPause ?? true;
                return new(
                    localPos.Track,
                    SongName(localPos.Track),
                    localPos.Playing ? "本地预听" : "本地预听 · 已暂停",
                    localPos.Seconds,
                    localPos.Duration > 0 ? localPos.Duration : null,
                    localPos.Playing,
                    canPause,
                    canPause ? () => playback.TogglePause(runId) : null,
                    localPos.CanSeek && localPos.Duration > 0,
                    localPos.CanSeek ? sec => _ = playback.SeekAsync(localPos.Id, sec) : null,
                    null,
                    null);
            }
        }

        var fallback = snap?.Current ?? selected;
        return new(
            fallback,
            fallback != null ? SongName(fallback) : "暂未播放",
            fallback != null ? "未播放" : "空闲",
            null,
            null,
            false,
            false,
            null,
            false,
            null,
            null,
            null);
    }

    private void TryLoadInitialLyric()
    {
        var ctx = GetLyricPlaybackContext();
        if (ctx.Track != null && TryLoadTrackLocalLyric(ctx.Track, out var status))
        {
            lyricEditorStatus = status;
            return;
        }
        if (config.CommonLyricFile.Length > 0 && File.Exists(config.CommonLyricFile))
        {
            LoadLyricFileIntoEditor(config.CommonLyricFile, Path.GetFileNameWithoutExtension(config.CommonLyricFile),
                LyricStorage.IsInsideLyricsDirectory(config.MusicCacheFolder, config.CommonLyricFile),
                "已自动载入当前公共歌词。");
            return;
        }
        if (lyricDoc.Rows.Count == 0)
            lyricDoc.Rows.Add(new LyricRow(0, ""));
    }

    private bool TryLoadTrackLocalLyric(Track track, out string message)
    {
        var key = config.BindingKey(track);
        if (config.LyricFiles.TryGetValue(key, out var bound) && File.Exists(bound))
        {
            LoadLyricFileIntoEditor(bound, Path.GetFileNameWithoutExtension(bound),
                LyricStorage.IsInsideLyricsDirectory(config.MusicCacheFolder, bound),
                $"已载入「{SongName(track)}」已绑定的歌词。");
            message = lyricEditorStatus;
            return true;
        }
        if (track.Online == null)
        {
            var sidecar = Path.ChangeExtension(track.Id, ".lrc");
            if (!string.IsNullOrWhiteSpace(sidecar) && File.Exists(sidecar))
            {
                LoadLyricFileIntoEditor(sidecar, SongName(track),
                    LyricStorage.IsInsideLyricsDirectory(config.MusicCacheFolder, sidecar),
                    $"已载入「{SongName(track)}」同名歌词文件。");
                message = lyricEditorStatus;
                return true;
            }
        }
        else if (!string.IsNullOrWhiteSpace(config.MusicCacheFolder))
        {
            try
            {
                var existing = MusicDownload.FindExisting(track, config.MusicCacheFolder);
                var dlLrc = existing != null ? Path.ChangeExtension(existing, ".lrc") : null;
                if (dlLrc != null && File.Exists(dlLrc))
                {
                    LoadLyricFileIntoEditor(dlLrc, SongName(track), isSavedInLyricsDir: false,
                        $"已载入已下载歌曲「{SongName(track)}」的歌词文件。");
                    message = lyricEditorStatus;
                    return true;
                }
            }
            catch (Exception) { }
        }
        message = "";
        return false;
    }

    private void LoadCurrentTrackLyrics()
    {
        CancelLyricFetch();
        var ctx = GetLyricPlaybackContext();
        var track = ctx.Track;
        if (track == null)
        {
            if (config.CommonLyricFile.Length > 0 && File.Exists(config.CommonLyricFile))
            {
                LoadLyricFileIntoEditor(config.CommonLyricFile, Path.GetFileNameWithoutExtension(config.CommonLyricFile),
                    LyricStorage.IsInsideLyricsDirectory(config.MusicCacheFolder, config.CommonLyricFile),
                    "已载入公共歌词文件。");
                return;
            }
            lyricEditorStatus = "当前没有正在播放或选中的曲目。";
            return;
        }
        if (TryLoadTrackLocalLyric(track, out _)) return;
        if (track.Online != null)
        {
            lyricFetchCancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            var token = lyricFetchCancel.Token;
            lyricEditorStatus = $"正在获取「{SongName(track)}」的在线歌词…";
            lyricFetchTask = Task.Run(async () =>
            {
                try
                {
                    var text = await sources.GetLyricsAsync(track, token).ConfigureAwait(false);
                    return (track, text, (string?)null);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { return (track, (string?)null, ex.Message); }
            }, token);
            return;
        }
        if (config.CommonLyricFile.Length > 0 && File.Exists(config.CommonLyricFile))
        {
            LoadLyricFileIntoEditor(config.CommonLyricFile, Path.GetFileNameWithoutExtension(config.CommonLyricFile),
                LyricStorage.IsInsideLyricsDirectory(config.MusicCacheFolder, config.CommonLyricFile),
                $"「{SongName(track)}」无本地歌词，已载入公共歌词。");
            return;
        }
        lyricEditorStatus = $"未找到「{SongName(track)}」的歌词文件，可从本地导入、粘贴纯歌词或新建。";
    }

    private void LoadLyricFileIntoEditor(string path, string suggestedName, bool isSavedInLyricsDir, string? customStatus = null)
    {
        CancelLyricFetch();
        try
        {
            var text = LyricStorage.LoadText(path);
            var cleanName = LyricStorage.SanitizeFileName(suggestedName);
            ApplyLoadedLyric(text, cleanName,
                savedPath: isSavedInLyricsDir ? Path.GetFullPath(path) : null,
                sourcePath: isSavedInLyricsDir ? null : Path.GetFullPath(path),
                customStatus ?? $"已导入：{Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            lyricEditorStatus = $"导入失败：{ex.Message}";
        }
    }

    private void ApplyLoadedLyric(string text, string fileName, string? savedPath, string? sourcePath, string status)
    {
        lyricEditorText = LyricStorage.NormalizeLineEndings(text);
        lyricDoc = LyricDocument.Parse(lyricEditorText);
        if (lyricDoc.Rows.Count == 0) lyricDoc.Rows.Add(new LyricRow(0, ""));
        lyricEditorFileName = fileName;
        lyricEditorSavedPath = savedPath;
        lyricEditorSourcePath = sourcePath;
        lyricEditorDirty = false;
        lyricEditorLastLine = -1;
        lyricSelectedRow = 0;
        editingTimeRow = -1;
        lyricEditorStatus = status;
        ParseAndSyncLyricEditor(preserveValidOnFailure: false);
    }

    private void MarkDocumentEdited(bool resetTimeEdit = false)
    {
        if (resetTimeEdit) editingTimeRow = -1;
        if (lyricDoc.Rows.Count == 0) lyricDoc.Rows.Add(new LyricRow(null, ""));
        lyricSelectedRow = Math.Clamp(lyricSelectedRow, 0, lyricDoc.Rows.Count - 1);
        lyricEditorText = lyricDoc.ToLrc();
        lyricEditorDirty = true;
        ParseAndSyncLyricEditor();
    }

    private void RefreshLyricImportLists()
    {
        downloadedLyrics = LyricStorage.ListDownloadedLyrics(config.MusicCacheFolder);
        savedLyrics = LyricStorage.ListSavedLyrics(config.MusicCacheFolder);
    }

    private void ParseAndSyncLyricEditor(bool preserveValidOnFailure = true)
    {
        if (TimedLyrics.TryParse(lyricEditorText, out var parsed, out var error))
        {
            lyricEditorParsed = parsed;
            lyricEditorParseError = null;
        }
        else
        {
            lyricEditorParseError = error;
            if (!preserveValidOnFailure) lyricEditorParsed = null;
        }
        SyncLyricEditorLive();
    }

    private void SyncLyricEditorLive()
    {
        if (!LyricEditor.IsOpen || !lyricEditorLiveSync || lyricEditorParsed == null)
        {
            titles.ClearLiveLyrics();
            return;
        }
        titles.SetLiveLyrics(lyricEditorSavedPath, lyricEditorSourcePath, lyricEditorParsed);
    }

    private string? SaveEditedLyrics(out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(config.MusicCacheFolder))
        {
            error = "请先选择 DJstudio 文件夹，再保存编辑后的歌词。";
            return null;
        }
        try
        {
            if (!lyricEditorRawMode)
                lyricEditorText = lyricDoc.ToLrc();
            var previousSaved = lyricEditorSavedPath;
            var previousSource = lyricEditorSourcePath;
            var savedPath = LyricStorage.Save(config.MusicCacheFolder, lyricEditorFileName, lyricEditorText);
            lyricEditorFileName = Path.GetFileNameWithoutExtension(savedPath);
            lyricEditorSavedPath = savedPath;
            lyricEditorSourcePath = null;
            lyricEditorDirty = false;

            var bindingsMigrated = MigrateLyricBindings(previousSource, savedPath) |
                                   MigrateLyricBindings(previousSaved, savedPath);
            if (bindingsMigrated) SaveLyricBindings();
            titles.NotifyFileChanged(savedPath);
            ParseAndSyncLyricEditor(preserveValidOnFailure: false);
            return savedPath;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private bool MigrateLyricBindings(string? oldPath, string newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
            return false;
        var changed = false;
        foreach (var pair in config.LyricFiles.ToArray())
        {
            if (string.Equals(pair.Value, oldPath, StringComparison.OrdinalIgnoreCase))
            {
                config.LyricFiles[pair.Key] = newPath;
                changed = true;
            }
        }
        if (config.CommonLyricFile.Length > 0 &&
            string.Equals(config.CommonLyricFile, oldPath, StringComparison.OrdinalIgnoreCase))
        {
            config.CommonLyricFile = newPath;
            changed = true;
        }
        return changed;
    }

    private bool IsActivePathBoundTo(string? path, Track? track, out bool isCommon, out bool isTrackBound)
    {
        isCommon = false;
        isTrackBound = false;
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (config.CommonLyricFile.Length > 0 &&
            string.Equals(config.CommonLyricFile, path, StringComparison.OrdinalIgnoreCase))
            isCommon = true;
        if (track != null && config.LyricFiles.TryGetValue(config.BindingKey(track), out var bound) &&
            string.Equals(bound, path, StringComparison.OrdinalIgnoreCase))
            isTrackBound = true;
        return isCommon || isTrackBound;
    }

    private void SetRowTimestampMs(int index, int? ms, bool clearTimeEdit = true)
    {
        if (lyricDoc.Rows.Count == 0) lyricDoc.Rows.Add(new LyricRow(null, ""));
        index = Math.Clamp(index, 0, lyricDoc.Rows.Count - 1);
        lyricDoc.Rows[index].TimeMs = ms.HasValue ? Math.Max(0, ms.Value) : null;
        lyricSelectedRow = index;
        MarkDocumentEdited(resetTimeEdit: clearTimeEdit);
    }

    private void StampSelectedRowAndAdvance(double seconds)
    {
        if (lyricDoc.Rows.Count == 0) lyricDoc.Rows.Add(new LyricRow(null, ""));
        lyricSelectedRow = Math.Clamp(lyricSelectedRow, 0, lyricDoc.Rows.Count - 1);
        var ms = (int)Math.Max(0, Math.Round(seconds * 1000.0));
        lyricDoc.Rows[lyricSelectedRow].TimeMs = ms;
        if (lyricSelectedRow + 1 < lyricDoc.Rows.Count)
            lyricSelectedRow++;
        else
        {
            lyricDoc.Rows.Add(new LyricRow(null, ""));
            lyricSelectedRow = lyricDoc.Rows.Count - 1;
        }
        pendingScrollToSelectedRow = true;
        MarkDocumentEdited(resetTimeEdit: true);
    }

    private void DrawLyricEditor()
    {
        if (lyricDoc.Rows.Count == 0) lyricDoc.Rows.Add(new LyricRow(null, ""));
        lyricSelectedRow = Math.Clamp(lyricSelectedRow, 0, lyricDoc.Rows.Count - 1);

        var ctx = GetLyricPlaybackContext();
        var activePath = lyricEditorSavedPath ?? lyricEditorSourcePath;
        IsActivePathBoundTo(activePath, ctx.Track, out var isCommonBound, out var isTrackBound);
        var isLiveMatching = lyricEditorLiveSync && lyricEditorParsed != null && titles.IsLiveActive;
        var activeRow = lyricDoc.FindActiveRowIndex(ctx.Position, config.LyricAdvanceMs);

        // Four-zone layout matching DJstudio's main window chrome (NoTitleBar + 6px rounded panel grid).
        var size = ImGui.GetContentRegionAvail();
        var start = ImGui.GetCursorScreenPos();
        var gap = MathF.Round(6 * G);
        var topH = MathF.Round(MathF.Max(44 * G, ImGui.GetFrameHeight() + 14 * G));
        var bottomH = MathF.Round(MathF.Max(112 * G, ImGui.GetFrameHeight() + 88 * G));
        var midY = topH + 2 * gap;
        var midH = MathF.Max(160 * G, size.Y - topH - bottomH - 4 * gap);
        var bottomY = midY + midH + gap;
        var sideW = MathF.Round(232 * G);
        var centerW = MathF.Max(320 * G, size.X - sideW - 3 * gap);

        var topMin = start + new Vector2(gap, gap);
        var topMax = start + new Vector2(size.X - gap, gap + topH);
        var bottomMin = start + new Vector2(gap, bottomY);
        var bottomMax = start + new Vector2(size.X - gap, bottomY + bottomH);

        // Draw top & bottom floating panels directly on the root window so their empty space drags the window cleanly.
        DrawPanel(topMin, topMax, Panel);
        DrawPanel(bottomMin, bottomMax, Card);

        // Zone 1: Custom Top Header Bar (replaces native ImGui title bar).
        DrawLyricTopBar(topMin, topMax, isLiveMatching, isTrackBound, isCommonBound);

        // Zone 2 & Zone 3: Left Control Sidebar (Panel) + Center Lyric Workspace (Card).
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 11) * G);
        ImGui.SetCursorScreenPos(start + new Vector2(gap, midY));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, Panel);
        var sideVisible = ImGui.BeginChild("##LyricSidebarZone", new Vector2(sideW, midH), true);
        ImGui.PopStyleColor();
        if (sideVisible) DrawLyricSidebarZone(ctx);
        ImGui.EndChild();

        ImGui.SetCursorScreenPos(start + new Vector2(sideW + 2 * gap, midY));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, Card);
        var workVisible = ImGui.BeginChild("##LyricWorkspaceZone", new Vector2(centerW, midH), true,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleColor();
        if (workVisible) DrawLyricWorkspaceZone(ctx, activeRow);
        ImGui.EndChild();
        ImGui.PopStyleVar();

        // Zone 4: Docked Bottom Timeline & Playback Bar (mirrors main window bottom player).
        DrawLyricBottomTimelineZone(bottomMin, bottomMax, sideW, gap, ctx, activeRow);

        // Open and draw popups at the root ID stack so triggers from child zones always match.
        if (openLyricImportPopup)
        {
            openLyricImportPopup = false;
            ImGui.OpenPopup(LyricImportPopup);
        }
        if (openLyricPastePopup)
        {
            openLyricPastePopup = false;
            ImGui.OpenPopup(LyricPastePopup);
        }
        DrawLyricImportPopup();
        DrawLyricPastePopup();
    }

    private void DrawLyricTopBar(Vector2 min, Vector2 max, bool isLiveMatching, bool isTrackBound, bool isCommonBound)
    {
        var draw = ImGui.GetWindowDrawList();
        var height = max.Y - min.Y;
        var midY = min.Y + height * 0.5f;
        var hasFolder = !string.IsNullOrWhiteSpace(config.MusicCacheFolder);

        // Brand equalizer + title (mirrors StudioLayout.DrawNavigation).
        Bars(draw, new Vector2(min.X + 20 * G, midY), 0.92f);
        var titleX = min.X + 40 * G;
        Label(draw, new Vector2(titleX, midY), 116 * G, "实时歌词编辑器", Ink);

        // Subtle vertical divider between brand and file controls.
        var divX = min.X + 162 * G;
        draw.AddLine(new Vector2(divX, min.Y + 10 * G), new Vector2(divX, max.Y - 10 * G), ImGui.GetColorU32(Edge));

        // File name input + .lrc + status badges.
        var frameH = ImGui.GetFrameHeight();
        var inputY = midY - frameH * 0.5f;
        var x = divX + 12 * G;
        Label(draw, new Vector2(x, midY), 40 * G, "文件", Muted);
        x += 34 * G;

        var nameW = Math.Clamp((max.X - min.X) * 0.22f, 145 * G, 220 * G);
        ImGui.SetCursorScreenPos(new Vector2(x, inputY));
        ImGui.SetNextItemWidth(nameW);
        if (ImGui.InputTextWithHint("##LyricFileName", "保存的歌词文件名", ref lyricEditorFileName, 128))
            lyricEditorDirty = true;
        x += nameW + 5 * G;

        Label(draw, new Vector2(x, midY), 28 * G, ".lrc", Muted);
        x += 32 * G;

        // Status badge area (stops cleanly before the close button).
        var rightLimit = max.X - 42 * G;
        if (!hasFolder)
        {
            var warnText = "未选择 DJstudio 文件夹";
            var warnW = MathF.Min(ImGui.CalcTextSize(warnText).X + 4 * G, MathF.Max(60 * G, rightLimit - x - 86 * G));
            Label(draw, new Vector2(x, midY), warnW, warnText, Warning);
            x += warnW + 6 * G;
            if (x + 76 * G < rightLimit)
            {
                ImGui.SetCursorScreenPos(new Vector2(x, inputY));
                if (ImGui.Button("选择文件夹", new Vector2(76 * G, frameH))) PickStorage();
            }
        }
        else if (x + 48 * G < rightLimit)
        {
            var destHint = Path.Combine(MusicStorage.LyricsDirectory(config.MusicCacheFolder),
                LyricStorage.SanitizeFileName(lyricEditorFileName) + ".lrc");
            var badge = lyricEditorDirty ? "● 未保存" : lyricEditorSavedPath != null ? "已保存" : "草稿";
            var badgeCol = lyricEditorDirty ? Warning : Highlight;
            var badgeW = ImGui.CalcTextSize(badge).X + 14 * G;
            var pillMin = new Vector2(x, midY - 11 * G);
            var pillMax = new Vector2(MathF.Min(x + badgeW, rightLimit), midY + 11 * G);
            draw.AddRectFilled(pillMin, pillMax, ImGui.GetColorU32(Tint), 4 * G);
            draw.AddRect(pillMin, pillMax, ImGui.GetColorU32(WithAlpha(badgeCol, 0.45f)), 4 * G);
            Label(draw, new Vector2(pillMin.X + 7 * G, midY), MathF.Max(12 * G, pillMax.X - pillMin.X - 14 * G), badge, badgeCol);
            ImGui.SetCursorScreenPos(pillMin);
            ImGui.Dummy(pillMax - pillMin);
            Hint($"保存位置：{destHint}");
            x = pillMax.X + 8 * G;

            string? subBadge = isLiveMatching ? "实时生效中"
                : isTrackBound ? "已绑定当前曲目"
                : isCommonBound ? "已设为公共歌词"
                : null;
            if (subBadge != null && x + 60 * G < rightLimit)
            {
                var subW = MathF.Min(ImGui.CalcTextSize(subBadge).X + 14 * G, rightLimit - x);
                var subMin = new Vector2(x, midY - 11 * G);
                var subMax = new Vector2(x + subW, midY + 11 * G);
                var subCol = isLiveMatching ? Highlight : Muted;
                draw.AddRectFilled(subMin, subMax, ImGui.GetColorU32(isLiveMatching ? WithAlpha(Accent, 0.26f) : Card), 4 * G);
                draw.AddRect(subMin, subMax, ImGui.GetColorU32(WithAlpha(subCol, 0.45f)), 4 * G);
                Label(draw, new Vector2(subMin.X + 7 * G, midY), MathF.Max(12 * G, subW - 14 * G), subBadge, subCol);
            }
        }

        // Custom close button (mirrors StudioLayout.DrawQueue top-right close button).
        ImGui.SetCursorScreenPos(new Vector2(max.X - 36 * G, midY - 15 * G));
        if (IconButton("关闭歌词编辑器", FontAwesomeIcon.Times, "关闭实时歌词编辑器", 30))
            CloseLyricEditor();
    }

    private bool SidebarAction(string id, string label, FontAwesomeIcon icon, string hint, bool enabled = true)
    {
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, 30 * G);
        ImGui.BeginDisabled(!enabled);
        var clicked = ImGui.InvisibleButton(id, size);
        var hovered = enabled && ImGui.IsItemHovered();
        var active = enabled && ImGui.IsItemActive();
        if (hovered || active)
        {
            var fill = active ? AccentActive : Hover;
            ImGui.GetWindowDrawList().AddRectFilled(pos, pos + size, ImGui.GetColorU32(fill), CardRadius);
        }
        var color = !enabled ? WithAlpha(Muted, 0.45f) : hovered ? Ink : Ink;
        var iconColor = !enabled ? WithAlpha(Muted, 0.45f) : hovered ? Highlight : Muted;
        Icon(icon, pos + new Vector2(16 * G, size.Y * 0.5f), iconColor);
        Label(pos + new Vector2(33 * G, size.Y * 0.5f), MathF.Max(20 * G, size.X - 38 * G), label, color);
        ImGui.EndDisabled();
        Hint(hint);
        return clicked;
    }

    private void DrawLyricSidebarZone(LyricPlaybackContext ctx)
    {
        // Section 1: Lyric sources (styled like main window's DrawNavigation).
        ImGui.TextDisabled("  歌词来源");
        if (SidebarAction("##SrcDownloaded", "导入下载 / 已编辑", FontAwesomeIcon.Download,
            "从 DJstudio/Downloads 导入已下载音乐的 .lrc，或打开 DJstudio/Lyrics 里编辑过的歌词。"))
        {
            RefreshLyricImportLists();
            lyricImportFilter = "";
            openLyricImportPopup = true;
        }
        if (SidebarAction("##SrcLocal", "从本地选择 .lrc", FontAwesomeIcon.FolderOpen,
            "从本机任意目录选择 .lrc 歌词文件导入编辑。"))
        {
            dialogs.OpenFileDialog("选择要编辑的 .lrc 歌词文件", ".lrc", (ok, path) =>
            {
                if (!ok || string.IsNullOrWhiteSpace(path)) return;
                LoadLyricFileIntoEditor(path, Path.GetFileNameWithoutExtension(path),
                    LyricStorage.IsInsideLyricsDirectory(config.MusicCacheFolder, path));
            });
        }
        if (SidebarAction("##SrcCurrent", lyricFetchTask != null ? "正在读取歌词…" : "载入当前曲目", FontAwesomeIcon.Music,
            ctx.Track != null ? $"载入「{SongName(ctx.Track)}」的绑定歌词、同名文件或在线歌词。" : "载入当前曲目或公共歌词。",
            enabled: lyricFetchTask == null))
            LoadCurrentTrackLyrics();
        if (SidebarAction("##SrcPaste", "粘贴纯歌词", FontAwesomeIcon.Clipboard,
            "批量粘贴不带时间戳的纯文本歌词，再配合时间轴逐行打点。"))
        {
            lyricPasteBuffer = "";
            openLyricPastePopup = true;
        }
        if (SidebarAction("##SrcNew", "新建空白歌词", FontAwesomeIcon.Plus,
            "清空当前编辑内容，新建一份空白歌词。"))
            ApplyLoadedLyric(LyricTemplate, ctx.Track != null ? LyricStorage.SanitizeFileName(SongName(ctx.Track)) : "新歌词",
                savedPath: null, sourcePath: null, "已新建空白歌词，请直接输入歌词并在侧边栏或时间轴选时间。");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Section 2: Timing & sorting tools.
        ImGui.TextDisabled("  时间整理");
        var availW = ImGui.GetContentRegionAvail().X;
        var btnGap = 3 * G;
        var shiftW = MathF.Floor((availW - 3 * btnGap) / 4f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(2 * G, ImGui.GetStyle().FramePadding.Y));
        if (ImGui.Button("-0.5s", new Vector2(shiftW, 0))) ShiftEditor(-500);
        Hint("全曲时间戳整体提前 0.5 秒");
        ImGui.SameLine(0, btnGap);
        if (ImGui.Button("-0.1s", new Vector2(shiftW, 0))) ShiftEditor(-100);
        Hint("全曲时间戳整体提前 0.1 秒");
        ImGui.SameLine(0, btnGap);
        if (ImGui.Button("+0.1s", new Vector2(shiftW, 0))) ShiftEditor(100);
        Hint("全曲时间戳整体延后 0.1 秒");
        ImGui.SameLine(0, btnGap);
        if (ImGui.Button("+0.5s", new Vector2(availW - 3 * (shiftW + btnGap), 0))) ShiftEditor(500);
        Hint("全曲时间戳整体延后 0.5 秒");
        ImGui.PopStyleVar();

        if (SidebarAction("##SortByTime", "按时间戳排序", FontAwesomeIcon.SortAmountDown,
            "按侧边栏时间戳升序整理所有歌词行，未设时间的行排在末尾。"))
        {
            if (lyricEditorRawMode)
            {
                lyricEditorText = LyricStorage.SortByTimestamp(lyricEditorText);
                lyricDoc = LyricDocument.Parse(lyricEditorText);
                if (lyricDoc.Rows.Count == 0) lyricDoc.Rows.Add(new LyricRow(null, ""));
                lyricEditorDirty = true;
                ParseAndSyncLyricEditor();
            }
            else
            {
                lyricDoc.SortByTimestamp();
                MarkDocumentEdited(resetTimeEdit: true);
            }
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Section 3: Sync options & Save/Bind actions.
        ImGui.TextDisabled("  同步与保存");
        if (ImGui.Checkbox("编辑时实时生效", ref lyricEditorLiveSync))
            SyncLyricEditorLive();
        Hint("当编辑的歌词已绑定到当前播放曲目或公共歌词时，改动会实时同步到插件与 Honorific 称号。");
        ImGui.Checkbox("自动跟随播放", ref lyricEditorAutoScroll);
        Hint("播放时自动滚动到当前演唱的歌词行。");

        ImGui.Spacing();
        var hasFolder = !string.IsNullOrWhiteSpace(config.MusicCacheFolder);
        var canSave = hasFolder && lyricEditorText.Length > 0;
        var bindTarget = ctx.Track ?? selected ?? state?.Current;

        ImGui.BeginDisabled(!canSave);
        if (ImGui.Button("保存歌词", new Vector2(availW, 0)))
        {
            var path = SaveEditedLyrics(out var err);
            if (err != null) lyricEditorStatus = $"保存失败：{err}";
            else if (path != null)
            {
                var bound = IsActivePathBoundTo(path, ctx.Track, out _, out _);
                lyricEditorStatus = bound
                    ? $"已保存到 {Path.GetFileName(path)}，已同步生效。"
                    : $"已保存到 {Path.GetFileName(path)}（未绑定，可点下方按钮绑定到曲目或公共歌词）。";
            }
        }
        Hint("保存到 DJstudio/Lyrics 目录；已绑定该歌词的曲目或公共歌词将立即生效。");

        ImGui.BeginDisabled(bindTarget == null);
        if (Primary("保存并绑定当前曲目", availW) && bindTarget != null)
        {
            var path = SaveEditedLyrics(out var err);
            if (err != null) lyricEditorStatus = $"保存失败：{err}";
            else if (path != null)
            {
                config.LyricFiles[config.BindingKey(bindTarget)] = path;
                SaveLyricBindings();
                titles.NotifyFileChanged(path);
                SyncLyricEditorLive();
                lyricEditorStatus = $"已保存并绑定到「{SongName(bindTarget)}」：{Path.GetFileName(path)}";
            }
        }
        ImGui.EndDisabled();
        Hint(bindTarget != null ? $"保存到 DJstudio/Lyrics 并绑定到「{SongName(bindTarget)}」。" : "请先播放或选中一首歌曲。");

        if (ImGui.Button("保存并设为公共歌词", new Vector2(availW, 0)))
        {
            var path = SaveEditedLyrics(out var err);
            if (err != null) lyricEditorStatus = $"保存失败：{err}";
            else if (path != null)
            {
                config.CommonLyricFile = path;
                SaveLyricBindings();
                titles.NotifyFileChanged(path);
                SyncLyricEditorLive();
                lyricEditorStatus = $"已保存并设为公共歌词：{Path.GetFileName(path)}";
            }
        }
        Hint("保存到 DJstudio/Lyrics 并设为公共歌词，立即对所有未单独绑定的曲目生效。");
        ImGui.EndDisabled();
    }

    private void DrawLyricWorkspaceZone(LyricPlaybackContext ctx, int activeRow)
    {
        // Workspace top header: section title + count + Visual/Raw view toggle.
        var availW = ImGui.GetContentRegionAvail().X;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(lyricEditorRawMode ? "LRC 源码编辑" : "逐行歌词编辑");
        ImGui.SameLine(0, 10 * G);
        var timedCount = lyricDoc.TimedRowCount();
        if (lyricEditorParseError != null && timedCount == 0)
            ImGui.TextColored(Warning, $"尚未设置时间戳 · 共 {lyricDoc.Rows.Count} 行");
        else
            ImGui.TextDisabled($"{timedCount} / {lyricDoc.Rows.Count} 行已设时间 · 选中第 {lyricSelectedRow + 1:00} 行");

        var toggleW = 104 * G;
        if (availW > 260 * G)
            ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - toggleW);
        else
            ImGui.SameLine();

        if (!lyricEditorRawMode)
        {
            if (Primary("逐行", 48 * G)) { }
            ImGui.SameLine(0, 4 * G);
            if (ImGui.Button("源码", new Vector2(48 * G, 0)))
            {
                lyricEditorText = lyricDoc.ToLrc();
                editingTimeRow = -1;
                lyricEditorRawMode = true;
            }
        }
        else
        {
            if (ImGui.Button("逐行", new Vector2(48 * G, 0)))
            {
                lyricDoc = LyricDocument.Parse(lyricEditorText);
                if (lyricDoc.Rows.Count == 0) lyricDoc.Rows.Add(new LyricRow(null, ""));
                lyricSelectedRow = Math.Clamp(lyricSelectedRow, 0, lyricDoc.Rows.Count - 1);
                editingTimeRow = -1;
                lyricEditorRawMode = false;
            }
            ImGui.SameLine(0, 4 * G);
            if (Primary("源码", 48 * G)) { }
        }
        Hint("在「逐行（侧边栏时间戳 + 纯歌词）」与「LRC 源码」视图之间切换。");

        ImGui.Separator();

        var boxMin = ImGui.GetCursorScreenPos();
        var boxSize = new Vector2(
            MathF.Floor(ImGui.GetContentRegionAvail().X),
            MathF.Floor(MathF.Max(100 * G, ImGui.GetContentRegionAvail().Y)));
        var boxMax = boxMin + boxSize;
        if (lyricEditorRawMode)
            DrawRawLrcEditor(boxMin, boxMax);
        else
            DrawVisualLyricRows(ctx, activeRow, boxMin, boxMax);
    }

    private void DrawLyricBottomTimelineZone(Vector2 min, Vector2 max, float sideW, float gap, LyricPlaybackContext ctx, int activeRow)
    {
        var draw = ImGui.GetWindowDrawList();
        var padX = 14 * G;
        var padY = 9 * G;
        var innerMin = min + new Vector2(padX, padY);
        var innerMax = max - new Vector2(padX, padY);
        var innerW = MathF.Max(160 * G, innerMax.X - innerMin.X);
        var innerH = innerMax.Y - innerMin.Y;

        var maxLyricSec = lyricDoc.MaxTimestampMs() / 1000.0;
        var timelineDuration = ctx.Duration is > 0 and double songDur
            ? Math.Max(songDur, maxLyricSec > songDur ? maxLyricSec + 5.0 : songDur)
            : Math.Max(180.0, maxLyricSec + 15.0);

        // Align the bottom divider with the fixed left sidebar so controls never squeeze.
        var sepX = min.X + sideW + gap * 0.5f;
        var leftBlockW = MathF.Max(180 * G, sepX - innerMin.X - 6 * G);
        var coverSize = 50 * G;
        var coverPos = new Vector2(innerMin.X, innerMin.Y + 4 * G);
        if (ctx.Track != null && state?.Current == ctx.Track && (IsOpen || Mini.IsOpen))
            cover.DrawTo(draw, coverPos, coverSize);
        else
        {
            DrawPanel(draw, coverPos, coverPos + new Vector2(coverSize), Tint);
            Bars(draw, coverPos + new Vector2(coverSize * 0.5f), 1.15f);
        }

        var infoX = coverPos.X + coverSize + 10 * G;
        var infoW = MathF.Max(60 * G, leftBlockW - coverSize - 14 * G);
        Label(draw, new Vector2(infoX, coverPos.Y + 14 * G), infoW, ctx.Title, Ink);
        Label(draw, new Vector2(infoX, coverPos.Y + 35 * G), infoW, ctx.ModeLabel, Muted);

        // Play/pause + tap-and-next compact controls at the bottom-left under cover/title.
        var frameH = ImGui.GetFrameHeight();
        var ctrlY = innerMax.Y - MathF.Max(28 * G, frameH);
        var paused = !ctx.Playing;
        var playHint = ctx.CanTogglePause
            ? (paused ? "继续播放" : "暂停播放")
            : ctx.Position.HasValue ? "当前音源不支持在编辑器中暂停/继续" : "当前未在播放";
        ImGui.SetCursorScreenPos(new Vector2(innerMin.X, ctrlY + (MathF.Max(28 * G, frameH) - 28 * G) * 0.5f));
        if (IconButton("歌词播放暂停", paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, playHint, 28,
            primary: ctx.Playing, enabled: ctx.CanTogglePause, round: true))
            ctx.TogglePause?.Invoke();

        ImGui.SetCursorScreenPos(new Vector2(innerMin.X + 34 * G, innerMax.Y - frameH));
        ImGui.BeginDisabled(!ctx.Position.HasValue);
        if (Primary($"打点第 {lyricSelectedRow + 1:00} 行并下一行", MathF.Max(110 * G, leftBlockW - 38 * G)) && ctx.Position.HasValue)
            StampSelectedRowAndAdvance(ctx.Position.Value);
        ImGui.EndDisabled();
        Hint("将当前播放进度写入选中行的侧边时间戳，并自动选中下一行。");

        // Subtle vertical divider aligned with the sidebar/workspace split.
        draw.AddLine(new Vector2(sepX, innerMin.Y + 2 * G), new Vector2(sepX, innerMax.Y - 2 * G), ImGui.GetColorU32(Edge));

        // Right block: Live Honorific Preview + Interactive Synced Timeline + Mode & Status strip.
        var rightX = sepX + 12 * G;
        var rightW = MathF.Max(160 * G, innerMax.X - rightX);

        // Top strip of right block: Live Honorific preview pill + exact clock.
        var previewTitle = ctx.Track != null ? ctx.Track.Title
            : lyricEditorFileName.Length > 0 ? lyricEditorFileName : "示例歌曲";
        var stripArtist = ctx.Track?.Online == null;
        var previewKey = (previewTitle, config.TitleMode, stripArtist);
        if (lyricPreviewCaption == null || lyricPreviewKey != previewKey)
        {
            lyricPreviewCaption = new SongCaption(previewTitle, config.TitleMode, stripArtist);
            lyricPreviewKey = previewKey;
        }
        var previewText = lyricPreviewCaption.Render(lyricEditorParsed, ctx.Position, config.LyricAdvanceMs);
        var previewLabel = $"实时称号：{previewText}";

        var posText = ctx.Position.HasValue ? LyricDocument.FormatSidebarTime((int)Math.Round(ctx.Position.Value * 1000)) : "--:--.--";
        var durText = ctx.Duration.HasValue ? MusicTimelineView.Clock(ctx.Duration) : $"{MusicTimelineView.Clock(timelineDuration)}*";
        var clockText = $"{posText} / {durText}";
        var clockW = ImGui.CalcTextSize(clockText).X + 4 * G;
        var topStripH = 22 * G;
        var topMidY = innerMin.Y + topStripH * 0.5f;
        var pillW = MathF.Min(MathF.Max(140 * G, rightW - clockW - 14 * G), ImGui.CalcTextSize(previewLabel).X + 18 * G);
        var pillMin = new Vector2(rightX, innerMin.Y);
        var pillMax = new Vector2(rightX + pillW, innerMin.Y + topStripH);
        draw.AddRectFilled(pillMin, pillMax, ImGui.GetColorU32(Tint), 4 * G);
        draw.AddRect(pillMin, pillMax, ImGui.GetColorU32(WithAlpha(Highlight, 0.45f)), 4 * G);
        Label(draw, new Vector2(pillMin.X + 8 * G, topMidY), MathF.Max(20 * G, pillW - 16 * G), previewLabel, Highlight);
        Label(draw, new Vector2(rightX + rightW - clockW, topMidY), clockW, clockText, ctx.Position.HasValue ? Ink : Muted);

        // Middle interactive timeline canvas.
        var trackOrigin = new Vector2(rightX, innerMin.Y + topStripH + 4 * G);
        var trackH = MathF.Max(42 * G, innerH - topStripH - 32 * G);
        var railY = trackOrigin.Y + 15 * G;
        var railHalfH = 2.5f * G;
        var pickByLeft = lyricTimelinePickMode || !ctx.CanSeek;
        var displayPos = ctx.Position;

        ImGui.SetCursorScreenPos(trackOrigin);
        ImGui.InvisibleButton("##LyricTimelineCanvas", new Vector2(rightW, trackH));
        var hovered = ImGui.IsItemHovered() && !AnyComboVisible && !IsContextMenuOpen;
        var leftActive = ImGui.IsItemActive() && ImGui.IsMouseDown(ImGuiMouseButton.Left);
        var hoverSec = Math.Clamp((ImGui.GetMousePos().X - trackOrigin.X) / rightW, 0.0, 1.0) * timelineDuration;

        if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            lyricTimelineRightDragging = true;
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Right))
            lyricTimelineRightDragging = false;

        if (leftActive)
        {
            if (pickByLeft)
                SetRowTimestampMs(lyricSelectedRow, (int)Math.Round(hoverSec * 1000.0));
            else
                displayPos = hoverSec;
        }
        if (!pickByLeft && ImGui.IsItemDeactivated() && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            ctx.Seek?.Invoke(hoverSec);

        if (lyricTimelineRightDragging)
        {
            if (!pickByLeft)
                SetRowTimestampMs(lyricSelectedRow, (int)Math.Round(hoverSec * 1000.0));
            else if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right) && ctx.CanSeek)
                ctx.Seek?.Invoke(hoverSec);
        }

        float X(double sec) => trackOrigin.X + rightW * (float)Math.Clamp(sec / timelineDuration, 0.0, 1.0);

        // Rail background.
        draw.AddRectFilled(new Vector2(trackOrigin.X, railY - railHalfH), new Vector2(trackOrigin.X + rightW, railY + railHalfH),
            ImGui.GetColorU32(Edge), railHalfH);

        // Anchored SCD loop range indicator.
        if (ctx.LoopStart is double ls && ctx.LoopEnd is double le && le > ls)
            draw.AddLine(new Vector2(X(ls), railY - 6 * G), new Vector2(X(le), railY - 6 * G),
                ImGui.GetColorU32(WithAlpha(AccentHover, 0.85f)), 2 * G);

        // Live progress fill.
        if (displayPos is double p && double.IsFinite(p) && p >= 0)
            draw.AddRectFilled(new Vector2(trackOrigin.X, railY - railHalfH), new Vector2(X(p), railY + railHalfH),
                ImGui.GetColorU32(Accent), railHalfH);

        // Lyric cue ticks on the timeline.
        int hoveredMarkerRow = -1;
        var bestMarkerDist = 7 * G;
        var mouseX = ImGui.GetMousePos().X;
        for (var i = 0; i < lyricDoc.Rows.Count; i++)
        {
            if (lyricDoc.Rows[i].TimeMs is not int ms) continue;
            var mx = X(ms / 1000.0);
            if (hovered)
            {
                var dist = MathF.Abs(mouseX - mx);
                if (dist < bestMarkerDist)
                {
                    bestMarkerDist = dist;
                    hoveredMarkerRow = i;
                }
            }
            if (i == lyricSelectedRow) continue;
            var isSinging = i == activeRow;
            var col = isSinging ? Highlight : WithAlpha(Highlight, 0.50f);
            var topY = railY - (isSinging ? 9 : 6) * G;
            var botY = railY + (isSinging ? 7 : 5) * G;
            draw.AddLine(new Vector2(mx, topY), new Vector2(mx, botY), ImGui.GetColorU32(col), isSinging ? 2.0f * G : 1.2f * G);
            if (isSinging)
                draw.AddCircleFilled(new Vector2(mx, topY), 2.5f * G, ImGui.GetColorU32(Highlight));
        }

        // Selected row amber diamond pin.
        if (lyricSelectedRow >= 0 && lyricSelectedRow < lyricDoc.Rows.Count && lyricDoc.Rows[lyricSelectedRow].TimeMs is int selMs)
        {
            var sx = X(selMs / 1000.0);
            var pinCol = ImGui.GetColorU32(Warning);
            draw.AddLine(new Vector2(sx, railY - 10 * G), new Vector2(sx, railY + 7 * G), pinCol, 2.0f * G);
            var d = 4.2f * G;
            var cy = railY - 10 * G;
            draw.AddQuadFilled(
                new Vector2(sx, cy - d),
                new Vector2(sx + d, cy),
                new Vector2(sx, cy + d),
                new Vector2(sx - d, cy),
                pinCol);
        }

        // Live playhead needle.
        if (displayPos is double p2 && double.IsFinite(p2) && p2 >= 0)
        {
            var px = X(p2);
            draw.AddRectFilled(new Vector2(px - 1.2f * G, railY - 7 * G), new Vector2(px + 1.2f * G, railY + 7 * G),
                ImGui.GetColorU32(Ink), 1 * G);
        }

        // Hover crosshair & tooltip.
        if (hovered || leftActive || lyricTimelineRightDragging)
        {
            var hx = X(hoverSec);
            var hoverCol = (pickByLeft || lyricTimelineRightDragging) ? WithAlpha(Warning, 0.75f) : WithAlpha(Ink, 0.45f);
            draw.AddLine(new Vector2(hx, trackOrigin.Y + 1 * G), new Vector2(hx, railY + 9 * G), ImGui.GetColorU32(hoverCol), 1.2f * G);

            var tip = new StringBuilder();
            var hoverFmt = LyricDocument.FormatSidebarTime((int)Math.Round(hoverSec * 1000.0));
            tip.Append($"时间 {hoverFmt}");
            if (hoveredMarkerRow >= 0)
            {
                var mr = lyricDoc.Rows[hoveredMarkerRow];
                var preview = string.IsNullOrWhiteSpace(mr.Text) ? "（间奏）" : mr.Text;
                tip.Append($"\n标记 · 第 {hoveredMarkerRow + 1:00} 行 [{LyricDocument.FormatSidebarTime(mr.TimeMs)}] {preview}");
            }
            if (ctx.CanSeek)
            {
                if (pickByLeft)
                    tip.Append($"\n左键点击 / 拖动：将第 {lyricSelectedRow + 1:00} 行设为 {hoverFmt}\n右键点击：跳播到此处试听");
                else
                    tip.Append($"\n左键拖动：跳转到 {hoverFmt}\n右键点击 / 拖动：将第 {lyricSelectedRow + 1:00} 行设为 {hoverFmt}");
            }
            else
            {
                tip.Append($"\n左键点击 / 拖动：将第 {lyricSelectedRow + 1:00} 行设为 {hoverFmt}");
            }
            ShowTooltip(tip.ToString());
        }

        // Time ruler underneath rail.
        var rulerCol = ImGui.GetColorU32(Muted);
        var endLabel = MusicTimelineView.Clock(timelineDuration);
        var labelW = ImGui.CalcTextSize(endLabel).X;
        var minStep = Math.Max(1.0, (labelW + 30 * G) / rightW * timelineDuration);
        double step = Math.Ceiling(minStep);
        ReadOnlySpan<int> steps = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800];
        foreach (var candidate in steps) if (candidate >= minStep) { step = candidate; break; }
        for (var i = 0; i * step / 5.0 < timelineDuration; i++)
        {
            var t = i * step / 5.0;
            var tx = X(t);
            var major = i % 5 == 0;
            draw.AddLine(new Vector2(tx, railY + 7 * G), new Vector2(tx, railY + (major ? 11 : 9) * G), rulerCol);
            if (major && tx + labelW * 1.6f < trackOrigin.X + rightW)
                draw.AddText(new Vector2(Math.Max(trackOrigin.X, tx - labelW * 0.5f), railY + 12 * G), rulerCol, MusicTimelineView.Clock(t));
        }
        draw.AddText(new Vector2(trackOrigin.X + rightW - labelW, railY + 12 * G), rulerCol, endLabel);

        // Bottom strip of right block: timeline click mode switch + status message.
        var modeRowY = innerMax.Y - frameH;
        var statusStartX = rightX;
        ImGui.SetCursorScreenPos(new Vector2(rightX, modeRowY));
        if (ctx.CanSeek)
        {
            var modeLabel = lyricTimelinePickMode ? "时间轴左键：选时间戳" : "时间轴左键：跳播";
            var modeW = ImGui.CalcTextSize(modeLabel).X + 18 * G;
            if (lyricTimelinePickMode)
            {
                if (Primary(modeLabel, modeW)) lyricTimelinePickMode = false;
            }
            else
            {
                if (ImGui.Button(modeLabel, new Vector2(modeW, 0))) lyricTimelinePickMode = true;
            }
            Hint(lyricTimelinePickMode
                ? "当前左键点击/拖动时间轴直接修改选中行时间戳（右键可跳播试听）。点击切回跳播模式。"
                : "当前左键拖动时间轴跳播，右键点击/拖动直接修改选中行时间戳。点击切换为左键选时间戳。");
            statusStartX = rightX + modeW + 10 * G;
        }
        else
        {
            var autoHint = $"点击 / 拖动时间轴直接设第 {lyricSelectedRow + 1:00} 行时间";
            var hintW = ImGui.CalcTextSize(autoHint).X + 6 * G;
            Label(draw, new Vector2(rightX, modeRowY + frameH * 0.5f), MathF.Min(hintW, rightW), autoHint, Warning);
            statusStartX = rightX + hintW + 10 * G;
        }

        var statusAvailW = innerMax.X - statusStartX;
        if (statusAvailW > 40 * G)
        {
            var msg = lyricEditorStatus.Length > 0
                ? lyricEditorStatus
                : ctx.CanSeek ? "提示：右键时间轴也可直接为选中行选时间戳" : "";
            if (msg.Length > 0)
            {
                Label(draw, new Vector2(statusStartX, modeRowY + frameH * 0.5f), statusAvailW, msg, Muted);
                ImGui.SetCursorScreenPos(new Vector2(statusStartX, modeRowY));
                ImGui.Dummy(new Vector2(statusAvailW, frameH));
                Hint(msg);
            }
        }
    }

    private static bool CenteredTextButton(string id, string text, Vector2 size, Vector4 textColor, Vector4? idleBg = null)
    {
        var pos = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var bg = active ? Accent : hovered ? Hover : idleBg ?? Vector4.Zero;
        var draw = ImGui.GetWindowDrawList();
        if (bg.W > 0.001f)
            draw.AddRectFilled(pos, pos + size, ImGui.GetColorU32(bg), 4 * G);
        var textSize = ImGui.CalcTextSize(text);
        var textPos = new Vector2(
            MathF.Round(pos.X + (size.X - textSize.X) * 0.5f),
            MathF.Round(pos.Y + (size.Y - textSize.Y) * 0.5f));
        draw.AddText(textPos, ImGui.GetColorU32(textColor), text);
        return clicked;
    }

    private static bool CompactIconButton(string id, FontAwesomeIcon icon, Vector2 size, string hint, bool enabled = true, bool raisedBg = true)
    {
        var pos = ImGui.GetCursorScreenPos();
        ImGui.BeginDisabled(!enabled);
        var clicked = ImGui.InvisibleButton(id, size);
        var hovered = enabled && ImGui.IsItemHovered();
        var active = enabled && ImGui.IsItemActive();
        var bg = !enabled ? (raisedBg ? WithAlpha(Raised, 0.45f) : Vector4.Zero)
            : active ? Accent : hovered ? Hover : (raisedBg ? Raised : Vector4.Zero);
        var draw = ImGui.GetWindowDrawList();
        if (bg.W > 0.001f)
            draw.AddRectFilled(pos, pos + size, ImGui.GetColorU32(bg), 4 * G);
        var iconColor = !enabled ? WithAlpha(Muted, 0.45f) : hovered ? Ink : (raisedBg ? Ink : Muted);
        Icon(draw, icon, pos + size * 0.5f, iconColor);
        ImGui.EndDisabled();
        Hint(hint);
        return clicked;
    }

    private void DrawVisualLyricRows(LyricPlaybackContext ctx, int activeRow, Vector2 boxMin, Vector2 boxMax)
    {
        var frameH = ImGui.GetFrameHeight();
        var numX = 8 * G;
        var numW = 26 * G;
        var tsX = numX + numW + 4 * G;
        var tsW = 76 * G;
        var minusX = tsX + tsW + 4 * G;
        var nudgeW = 24 * G;
        var plusX = minusX + nudgeW + 3 * G;
        var stampX = plusX + nudgeW + 4 * G;
        var stampW = frameH;
        var sidebarW = MathF.Round(stampX + stampW + 10 * G);
        var headerH = MathF.Round(28 * G);
        var boxW = MathF.Max(160 * G, boxMax.X - boxMin.X);
        var boxH = MathF.Max(headerH + 40 * G, boxMax.Y - boxMin.Y);
        var actionsSpan = frameH * 3 + 6 * G;

        // Single unified card container: header + scrollable rows share one border and one sidebar seam.
        var parentDraw = ImGui.GetWindowDrawList();
        parentDraw.AddRectFilled(boxMin, boxMax, ImGui.GetColorU32(Card), CardRadius);
        parentDraw.AddRectFilled(boxMin, new Vector2(boxMin.X + sidebarW, boxMax.Y), ImGui.GetColorU32(Panel), CardRadius, ImDrawFlags.RoundCornersLeft);
        parentDraw.AddRectFilled(new Vector2(boxMin.X + sidebarW, boxMin.Y), new Vector2(boxMax.X, boxMin.Y + headerH), ImGui.GetColorU32(Raised), CardRadius, ImDrawFlags.RoundCornersTopRight);
        parentDraw.AddLine(new Vector2(boxMin.X, boxMin.Y + headerH), new Vector2(boxMax.X, boxMin.Y + headerH), ImGui.GetColorU32(Edge));
        parentDraw.AddLine(new Vector2(boxMin.X + sidebarW, boxMin.Y), new Vector2(boxMin.X + sidebarW, boxMax.Y), ImGui.GetColorU32(Edge));
        parentDraw.AddRect(boxMin, boxMax, ImGui.GetColorU32(Edge), CardRadius);

        var hdrMidY = boxMin.Y + headerH * 0.5f;
        var hashW = ImGui.CalcTextSize("#").X;
        Label(parentDraw, new Vector2(MathF.Round(boxMin.X + numX + (numW - hashW) * 0.5f), hdrMidY), 20 * G, "#", Muted);
        Label(parentDraw, new Vector2(boxMin.X + tsX, hdrMidY), sidebarW - tsX - 6 * G, "时间戳（侧边栏）", Highlight);
        Label(parentDraw, new Vector2(boxMin.X + sidebarW + 10 * G, hdrMidY), MathF.Max(60 * G, boxW - sidebarW - actionsSpan - 32 * G), "歌词内容（直接输入，按回车下一行）", Ink);
        var opsW = ImGui.CalcTextSize("操作").X;
        Label(parentDraw, new Vector2(MathF.Round(boxMax.X - 10 * G - (actionsSpan + opsW) * 0.5f), hdrMidY), opsW + 6 * G, "操作", Muted);

        // Borderless transparent scroll region seamlessly inside the unified container.
        ImGui.SetCursorScreenPos(new Vector2(boxMin.X + 1, boxMin.Y + headerH + 1));
        var scrollW = MathF.Max(40 * G, boxW - 2);
        var scrollH = MathF.Max(40 * G, boxH - headerH - 2);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        if (ImGui.BeginChild("##LyricRowsScroll", new Vector2(scrollW, scrollH), false))
        {
            var winPos = ImGui.GetWindowPos();
            var winSize = ImGui.GetWindowSize();
            var draw = ImGui.GetWindowDrawList();

            var scrollNow = lyricEditorAutoScroll && activeRow >= 0 && activeRow != lyricEditorLastLine;
            lyricEditorLastLine = activeRow;

            var rowHeight = frameH + 6 * G;
            var contentW = ImGui.GetContentRegionAvail().X;
            var rightPad = 10 * G;
            var lyricStartX = boxMin.X + sidebarW + 10 * G;
            var rightEdgeX = winPos.X + contentW - rightPad;
            var lyricInputW = MathF.Max(100 * G, rightEdgeX - lyricStartX - actionsSpan - 6 * G);

            int insertAfter = -1;
            int deleteAt = -1;

            for (var i = 0; i < lyricDoc.Rows.Count; i++)
            {
                var row = lyricDoc.Rows[i];
                var isSinging = i == activeRow;
                var isSelected = i == lyricSelectedRow;
                var rowStart = ImGui.GetCursorScreenPos();
                var rowMin = new Vector2(winPos.X, rowStart.Y);
                var rowMax = new Vector2(winPos.X + winSize.X, rowStart.Y + rowHeight);

                if (isSinging)
                {
                    draw.AddRectFilled(rowMin, rowMax, ImGui.GetColorU32(WithAlpha(Accent, 0.24f)));
                    draw.AddRectFilled(rowMin, new Vector2(rowMin.X + 3 * G, rowMax.Y), ImGui.GetColorU32(Highlight));
                }
                else if (isSelected)
                {
                    draw.AddRectFilled(rowMin, rowMax, ImGui.GetColorU32(WithAlpha(Tint, 0.55f)));
                    draw.AddRectFilled(rowMin, new Vector2(rowMin.X + 3 * G, rowMax.Y), ImGui.GetColorU32(Warning));
                }
                draw.AddLine(new Vector2(boxMin.X + sidebarW, rowMin.Y), new Vector2(boxMin.X + sidebarW, rowMax.Y), ImGui.GetColorU32(Edge));
                draw.AddLine(new Vector2(rowMin.X, rowMax.Y), new Vector2(rowMax.X, rowMax.Y), ImGui.GetColorU32(WithAlpha(Edge, 0.45f)));

                ImGui.PushID(i);
                var innerY = MathF.Round(rowStart.Y + 3 * G);

                // Left Sidebar: Row # + Timestamp Input + Nudge -/+ + Live Stamp (all exact height & centered).
                ImGui.SetCursorScreenPos(new Vector2(boxMin.X + numX, innerY));
                if (isSinging)
                {
                    if (CompactIconButton("##num", FontAwesomeIcon.Play, new Vector2(numW, frameH),
                        $"第 {i + 1:00} 行（正在演唱）· 点击选中此行。", enabled: true, raisedBg: false))
                        lyricSelectedRow = i;
                }
                else
                {
                    if (CenteredTextButton("##num", $"{i + 1:00}", new Vector2(numW, frameH), isSelected ? Warning : Muted))
                        lyricSelectedRow = i;
                    Hint($"第 {i + 1:00} 行 · 点击选中此行，随后可在底部时间轴直接选点设定时间戳。");
                }

                ImGui.SetCursorScreenPos(new Vector2(boxMin.X + tsX, innerY));
                ImGui.SetNextItemWidth(tsW);
                var timeBuf = editingTimeRow == i ? editingTimeText : LyricDocument.FormatSidebarTime(row.TimeMs);
                var beforeBuf = timeBuf;
                ImGui.InputTextWithHint("##ts", "--:--.--", ref timeBuf, 16);
                if (ImGui.IsItemActive() || ImGui.IsItemFocused())
                    lyricSelectedRow = i;
                if (timeBuf != beforeBuf)
                {
                    editingTimeRow = i;
                    editingTimeText = timeBuf;
                    if (LyricDocument.TryParseTimestampInput(timeBuf, out var parsedMs))
                    {
                        row.TimeMs = parsedMs;
                        MarkDocumentEdited(resetTimeEdit: false);
                    }
                }
                if (ImGui.IsItemDeactivated())
                {
                    if (editingTimeRow == i && !LyricDocument.TryParseTimestampInput(editingTimeText, out _))
                        lyricEditorStatus = "时间戳格式示例：01:23.45、1:23 或 83.5（留空清除时间）。";
                    editingTimeRow = -1;
                }
                Hint("侧边时间戳：可直接输入 01:23.45 / 83.5，留空清除，或在底部时间轴直接选点。");

                ImGui.SetCursorScreenPos(new Vector2(boxMin.X + minusX, innerY));
                if (CompactIconButton("##minus", FontAwesomeIcon.Minus, new Vector2(nudgeW, frameH),
                    "本行提前 0.1 秒", enabled: row.TimeMs.HasValue, raisedBg: true) && row.TimeMs.HasValue)
                    SetRowTimestampMs(i, Math.Max(0, row.TimeMs.Value - 100));

                ImGui.SetCursorScreenPos(new Vector2(boxMin.X + plusX, innerY));
                if (CompactIconButton("##plus", FontAwesomeIcon.Plus, new Vector2(nudgeW, frameH),
                    "本行延后 0.1 秒", enabled: row.TimeMs.HasValue, raisedBg: true) && row.TimeMs.HasValue)
                    SetRowTimestampMs(i, row.TimeMs.Value + 100);

                ImGui.SetCursorScreenPos(new Vector2(boxMin.X + stampX, innerY));
                if (CompactIconButton("##stamp", FontAwesomeIcon.Clock, new Vector2(stampW, frameH),
                    ctx.Position.HasValue ? $"将第 {i + 1:00} 行时间戳设为当前播放进度 ({LyricDocument.FormatSidebarTime((int)Math.Round(ctx.Position.Value * 1000))})" : "当前未在播放",
                    enabled: ctx.Position.HasValue, raisedBg: true) && ctx.Position.HasValue)
                    SetRowTimestampMs(i, (int)Math.Round(ctx.Position.Value * 1000.0));

                // Right Main Area: Pure Lyric Text Input.
                ImGui.SetCursorScreenPos(new Vector2(lyricStartX, innerY));
                ImGui.SetNextItemWidth(lyricInputW);
                if (pendingFocusLyricRow == i)
                {
                    ImGui.SetKeyboardFocusHere();
                    pendingFocusLyricRow = -1;
                }
                var lyricBuf = row.Text;
                var beforeLyric = lyricBuf;
                var enterPressed = ImGui.InputTextWithHint("##lyric", "直接输入歌词（留空为间奏）", ref lyricBuf, 512, ImGuiInputTextFlags.EnterReturnsTrue);
                if (ImGui.IsItemActive() || ImGui.IsItemFocused())
                    lyricSelectedRow = i;
                if (lyricBuf != beforeLyric)
                {
                    row.Text = lyricBuf;
                    MarkDocumentEdited();
                }
                if (enterPressed)
                {
                    if (i + 1 < lyricDoc.Rows.Count)
                    {
                        lyricSelectedRow = i + 1;
                        pendingFocusLyricRow = i + 1;
                    }
                    else
                    {
                        insertAfter = i;
                    }
                }

                // Far-Right Row Actions: Seek / Insert / Delete (exact same height & alignment).
                var actX = lyricStartX + lyricInputW + 6 * G;
                ImGui.SetCursorScreenPos(new Vector2(actX, innerY));
                if (CompactIconButton("##seek", FontAwesomeIcon.Play, new Vector2(frameH, frameH),
                    row.TimeMs.HasValue && ctx.CanSeek ? $"跳播到 {LyricDocument.FormatSidebarTime(row.TimeMs)}" : "设好时间戳且支持跳播时可用",
                    enabled: row.TimeMs.HasValue && ctx.CanSeek, raisedBg: false) && row.TimeMs.HasValue)
                {
                    lyricSelectedRow = i;
                    ctx.Seek?.Invoke(row.TimeMs.Value / 1000.0);
                }
                ImGui.SetCursorScreenPos(new Vector2(actX + frameH + 3 * G, innerY));
                if (CompactIconButton("##insert", FontAwesomeIcon.Plus, new Vector2(frameH, frameH), "在下方插入一行", enabled: true, raisedBg: false))
                    insertAfter = i;
                ImGui.SetCursorScreenPos(new Vector2(actX + (frameH + 3 * G) * 2, innerY));
                if (CompactIconButton("##delete", FontAwesomeIcon.Times, new Vector2(frameH, frameH), "删除此行", enabled: true, raisedBg: false))
                    deleteAt = i;

                if (isSinging && scrollNow)
                    ImGui.SetScrollHereY(0.45f);
                else if (isSelected && pendingScrollToSelectedRow)
                {
                    ImGui.SetScrollHereY(0.45f);
                    pendingScrollToSelectedRow = false;
                }

                ImGui.PopID();
                ImGui.SetCursorScreenPos(new Vector2(rowStart.X, rowStart.Y + rowHeight));
            }

            if (insertAfter >= 0)
            {
                var nextIndex = insertAfter + 1;
                lyricDoc.Rows.Insert(nextIndex, new LyricRow(null, ""));
                lyricSelectedRow = nextIndex;
                pendingFocusLyricRow = nextIndex;
                pendingScrollToSelectedRow = true;
                MarkDocumentEdited(resetTimeEdit: true);
            }
            else if (deleteAt >= 0)
            {
                if (lyricDoc.Rows.Count <= 1)
                {
                    lyricDoc.Rows[0].TimeMs = null;
                    lyricDoc.Rows[0].Text = "";
                }
                else
                {
                    lyricDoc.Rows.RemoveAt(deleteAt);
                }
                lyricSelectedRow = Math.Clamp(deleteAt, 0, lyricDoc.Rows.Count - 1);
                MarkDocumentEdited(resetTimeEdit: true);
            }

            ImGui.SetCursorScreenPos(new Vector2(lyricStartX, ImGui.GetCursorScreenPos().Y + 4 * G));
            if (ImGui.Button("+ 添加一行歌词", new Vector2(MathF.Max(120 * G, rightEdgeX - lyricStartX), 0)))
            {
                lyricDoc.Rows.Add(new LyricRow(null, ""));
                lyricSelectedRow = lyricDoc.Rows.Count - 1;
                pendingFocusLyricRow = lyricSelectedRow;
                pendingScrollToSelectedRow = true;
                MarkDocumentEdited(resetTimeEdit: true);
            }
            ImGui.Dummy(new Vector2(0, 4 * G));
        }
        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
    }

    private void DrawRawLrcEditor(Vector2 boxMin, Vector2 boxMax)
    {
        var boxW = MathF.Max(160 * G, boxMax.X - boxMin.X);
        var boxH = MathF.Max(80 * G, boxMax.Y - boxMin.Y);
        var parentDraw = ImGui.GetWindowDrawList();
        parentDraw.AddRectFilled(boxMin, boxMax, ImGui.GetColorU32(Panel), CardRadius);
        parentDraw.AddRect(boxMin, boxMax, ImGui.GetColorU32(Edge), CardRadius);

        ImGui.SetCursorScreenPos(new Vector2(boxMin.X + 1, boxMin.Y + 1));
        var innerSize = new Vector2(MathF.Max(40 * G, boxW - 2), MathF.Max(40 * G, boxH - 2));
        var bufSize = Math.Clamp(Encoding.UTF8.GetByteCount(lyricEditorText) + 32768, 65536, LyricStorage.MaxBytes);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, Vector4.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(10, 8) * G);
        var edited = ImGui.InputTextMultiline("##LrcSourceInput", ref lyricEditorText, bufSize, innerSize, ImGuiInputTextFlags.AllowTabInput);
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
        if (edited)
        {
            lyricEditorText = LyricStorage.NormalizeLineEndings(lyricEditorText);
            lyricDoc = LyricDocument.Parse(lyricEditorText);
            if (lyricDoc.Rows.Count == 0) lyricDoc.Rows.Add(new LyricRow(null, ""));
            lyricSelectedRow = Math.Clamp(lyricSelectedRow, 0, lyricDoc.Rows.Count - 1);
            lyricEditorDirty = true;
            ParseAndSyncLyricEditor();
        }
    }

    private void ShiftEditor(int deltaMs)
    {
        if (lyricEditorRawMode)
        {
            lyricEditorText = LyricStorage.ShiftTimestamps(lyricEditorText, deltaMs);
            lyricDoc = LyricDocument.Parse(lyricEditorText);
            if (lyricDoc.Rows.Count == 0) lyricDoc.Rows.Add(new LyricRow(null, ""));
            lyricEditorDirty = true;
            ParseAndSyncLyricEditor();
            return;
        }
        lyricDoc.ShiftAll(deltaMs);
        MarkDocumentEdited(resetTimeEdit: true);
    }

    private void DrawLyricPastePopup()
    {
        ImGui.SetNextWindowSize(new Vector2(460 * G, 340 * G), ImGuiCond.FirstUseEver);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 10) * G);
        var open = ImGui.BeginPopup(LyricPastePopup);
        ImGui.PopStyleVar();
        if (!open) return;

        ImGui.TextColored(Highlight, "粘贴纯文本歌词（每行一句，无需时间戳）");
        ImGui.TextDisabled("导入后可在侧边栏或底部时间轴为每句指定时间。");
        var inputH = MathF.Max(140 * G, ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing() * 1.3f);
        ImGui.InputTextMultiline("##LyricPasteInput", ref lyricPasteBuffer, 262144, new Vector2(-1, inputH));

        var hasText = !string.IsNullOrWhiteSpace(lyricPasteBuffer);
        ImGui.BeginDisabled(!hasText);
        if (Primary("替换当前内容"))
        {
            var next = LyricDocument.FromPlainText(lyricPasteBuffer);
            if (next.Rows.Count > 0)
            {
                lyricDoc = next;
                lyricSelectedRow = 0;
                lyricEditorRawMode = false;
                lyricEditorStatus = $"已导入 {next.Rows.Count} 行纯歌词，请在时间轴或侧边栏设置时间戳。";
                MarkDocumentEdited(resetTimeEdit: true);
            }
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("追加到末尾"))
        {
            var hadOnlyEmpty = lyricDoc.Rows.Count == 1 && !lyricDoc.Rows[0].TimeMs.HasValue && lyricDoc.Rows[0].Text.Length == 0;
            if (hadOnlyEmpty) lyricDoc.Rows.Clear();
            var added = LyricDocument.AppendPlainText(lyricDoc, lyricPasteBuffer);
            if (added > 0)
            {
                lyricEditorRawMode = false;
                lyricEditorStatus = $"已追加 {added} 行纯歌词。";
                MarkDocumentEdited(resetTimeEdit: true);
            }
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("取消")) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void DrawLyricImportPopup()
    {
        ImGui.SetNextWindowSize(new Vector2(460 * G, 340 * G), ImGuiCond.FirstUseEver);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 10) * G);
        var open = ImGui.BeginPopup(LyricImportPopup);
        ImGui.PopStyleVar();
        if (!open) return;

        if (string.IsNullOrWhiteSpace(config.MusicCacheFolder))
        {
            ImGui.TextColored(Warning, "尚未选择 DJstudio 文件夹。");
            ImGui.TextWrapped("请先选择 DJstudio 文件夹，才能扫描已下载音乐的歌词和已编辑保存的歌词。");
            if (Primary("选择 DJstudio 文件夹"))
            {
                ImGui.CloseCurrentPopup();
                PickStorage();
            }
            ImGui.SameLine();
            if (ImGui.Button("关闭")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        if (lyricImportTab == 0)
        {
            if (Primary($"下载音乐歌词 ({downloadedLyrics.Count})")) lyricImportTab = 0;
            ImGui.SameLine();
            if (ImGui.Button($"已编辑歌词 ({savedLyrics.Count})")) lyricImportTab = 1;
        }
        else
        {
            if (ImGui.Button($"下载音乐歌词 ({downloadedLyrics.Count})")) lyricImportTab = 0;
            ImGui.SameLine();
            if (Primary($"已编辑歌词 ({savedLyrics.Count})")) lyricImportTab = 1;
        }
        ImGui.SameLine();
        if (IconButton("刷新歌词列表", FontAwesomeIcon.SyncAlt, "重新扫描歌词目录", ImGui.GetFrameHeight() / G))
            RefreshLyricImportLists();

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##LyricImportFilter", "搜索歌名或文件名", ref lyricImportFilter, 128);
        ImGui.Separator();

        var sourceList = lyricImportTab == 0 ? downloadedLyrics : savedLyrics;
        var keyword = lyricImportFilter.Trim();
        var listHeight = MathF.Max(120 * G, ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing());
        if (ImGui.BeginChild("##LyricImportList", new Vector2(0, listHeight)))
        {
            var shown = 0;
            for (var i = 0; i < sourceList.Count; i++)
            {
                var entry = sourceList[i];
                if (keyword.Length > 0 &&
                    !entry.DisplayName.Contains(keyword, StringComparison.OrdinalIgnoreCase) &&
                    !entry.Group.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    continue;
                shown++;
                ImGui.PushID(i);
                var label = lyricImportTab == 0
                    ? $"{ImGuiLabel(entry.DisplayName)}  [{ImGuiLabel(entry.Group)}]"
                    : ImGuiLabel(entry.DisplayName);
                if (ImGui.Selectable(label))
                {
                    LoadLyricFileIntoEditor(entry.Path, entry.DisplayName, isSavedInLyricsDir: lyricImportTab == 1);
                    ImGui.CloseCurrentPopup();
                }
                Hint(entry.Path);
                ImGui.PopID();
            }
            if (shown == 0)
            {
                ImGui.TextDisabled(lyricImportTab == 0
                    ? "下载目录中未找到 .lrc 歌词文件（下载有歌词的在线歌曲时会自动保存同名 .lrc）。"
                    : "DJstudio/Lyrics 目录中暂无已编辑保存的歌词。");
            }
        }
        ImGui.EndChild();

        if (ImGui.Button("关闭")) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }
}

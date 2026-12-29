using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using DJstudio.Core;
using DJstudio.Core.Lyrics;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private static string LyricImportPopup() => $"{T("editor.import_popup")}###DJstudioLyricImport";
    private static string LyricPastePopup() => $"{T("editor.paste_popup")}###DJstudioLyricPaste";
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
    private LocalizedText lyricEditorStatus;
    private string? lyricEditorParseError;
    private string lyricParseLang = "";
    private TimedLyrics? lyricEditorParsed;
    private int lyricEditorLastLine = -1;
    private int lyricImportTab;
    private string lyricImportFilter = "";
    private string lyricPasteBuffer = "";
    private bool openLyricImportPopup;
    private bool openLyricPastePopup;
    private string lyricImportLang = "";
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

        public LyricEditorWindow(StudioWindow owner) : base($"{T("window.lyric_editor")}###DJstudioLyricEditor")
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
            WindowName = $"{T("window.lyric_editor")}###DJstudioLyricEditor";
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
                lyricEditorStatus = L("editor.fetch_failed", error);
                return;
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                lyricEditorStatus = L("editor.fetch_empty", SongName(track));
                return;
            }
            ApplyLoadedLyric(text, SongName(track), savedPath: null, sourcePath: null, L("editor.loaded_online", SongName(track)));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { lyricEditorStatus = L("editor.read_failed", ex.Message); }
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
                    T("player.pulsar_beefweb"),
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
                    T(localPos.Playing ? "editor.mode_pulsar_playing" : "editor.mode_pulsar_paused"),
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
                    T("editor.mode_anchored"),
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
                    T(localPos.Playing ? "editor.mode_local_playing" : "editor.mode_local_paused"),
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

        var fallback = snap?.External == true ? null : snap?.Current ?? selected;
        return new(
            fallback,
            fallback != null ? SongName(fallback) : T("common.not_playing"),
            fallback != null ? T("common.not_playing_short") : T("common.idle"),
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
                L("editor.loaded_common_auto"));
            return;
        }
        if (lyricDoc.Rows.Count == 0)
            lyricDoc.Rows.Add(new LyricRow(0, ""));
    }

    private bool TryLoadTrackLocalLyric(Track track, out LocalizedText message)
    {
        var key = config.BindingKey(track);
        if (config.LyricFiles.TryGetValue(key, out var bound) && File.Exists(bound))
        {
            LoadLyricFileIntoEditor(bound, Path.GetFileNameWithoutExtension(bound),
                LyricStorage.IsInsideLyricsDirectory(config.MusicCacheFolder, bound),
                L("editor.loaded_bound", SongName(track)));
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
                    L("editor.loaded_sidecar", SongName(track)));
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
                        L("editor.loaded_downloaded", SongName(track)));
                    message = lyricEditorStatus;
                    return true;
                }
            }
            catch (Exception) { }
        }
        message = LocalizedText.Empty;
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
                    L("editor.loaded_common"));
                return;
            }
            lyricEditorStatus = L("editor.no_active_track");
            return;
        }
        if (TryLoadTrackLocalLyric(track, out _)) return;
        if (track.Online != null)
        {
            lyricFetchCancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            var token = lyricFetchCancel.Token;
            lyricEditorStatus = L("editor.fetching_online", SongName(track));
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
                L("editor.loaded_common_fallback", SongName(track)));
            return;
        }
        lyricEditorStatus = L("editor.not_found_track", SongName(track));
    }

    private void LoadLyricFileIntoEditor(string path, string suggestedName, bool isSavedInLyricsDir, LocalizedText customStatus = default)
    {
        CancelLyricFetch();
        try
        {
            var text = LyricStorage.LoadText(path);
            var cleanName = LyricStorage.SanitizeFileName(suggestedName);
            ApplyLoadedLyric(text, cleanName,
                savedPath: isSavedInLyricsDir ? Path.GetFullPath(path) : null,
                sourcePath: isSavedInLyricsDir ? null : Path.GetFullPath(path),
                customStatus.IsEmpty ? L("editor.imported_file", Path.GetFileName(path)) : customStatus);
        }
        catch (Exception ex)
        {
            lyricEditorStatus = L("editor.import_failed", ex.Message);
        }
    }

    private void ApplyLoadedLyric(string text, string fileName, string? savedPath, string? sourcePath, LocalizedText status)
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
        lyricImportLang = CurrentLanguage;
        downloadedLyrics = LyricStorage.ListDownloadedLyrics(config.MusicCacheFolder);
        savedLyrics = LyricStorage.ListSavedLyrics(config.MusicCacheFolder);
    }

    private void ParseAndSyncLyricEditor(bool preserveValidOnFailure = true)
    {
        lyricParseLang = CurrentLanguage;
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

    private string? SaveEditedLyrics(out LocalizedText error)
    {
        error = LocalizedText.Empty;
        if (string.IsNullOrWhiteSpace(config.MusicCacheFolder))
        {
            error = L("editor.need_folder");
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
            ImGui.OpenPopup(LyricImportPopup());
        }
        if (openLyricPastePopup)
        {
            openLyricPastePopup = false;
            ImGui.OpenPopup(LyricPastePopup());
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
        var editorTitle = T("window.lyric_editor");
        var editorTitleW = MathF.Min(180 * G, MathF.Ceiling(ImGui.CalcTextSize(editorTitle).X + 4 * G));
        Label(draw, new Vector2(titleX, midY), editorTitleW, editorTitle, Ink);

        // Subtle vertical divider between brand and file controls.
        var divX = titleX + editorTitleW + 8 * G;
        draw.AddLine(new Vector2(divX, min.Y + 10 * G), new Vector2(divX, max.Y - 10 * G), ImGui.GetColorU32(Edge));

        // File name input + .lrc + status badges.
        var frameH = ImGui.GetFrameHeight();
        var inputY = midY - frameH * 0.5f;
        var x = divX + 12 * G;
        var fileLbl = T("editor.file_label");
        var fileLblW = MathF.Ceiling(ImGui.CalcTextSize(fileLbl).X + 4 * G);
        Label(draw, new Vector2(x, midY), fileLblW, fileLbl, Muted);
        x += fileLblW + 4 * G;

        var nameW = Math.Clamp((max.X - min.X) * 0.22f, 145 * G, 220 * G);
        ImGui.SetCursorScreenPos(new Vector2(x, inputY));
        ImGui.SetNextItemWidth(nameW);
        if (ImGui.InputTextWithHint("##LyricFileName", T("editor.filename_hint"), ref lyricEditorFileName, 128))
            lyricEditorDirty = true;
        x += nameW + 5 * G;

        Label(draw, new Vector2(x, midY), 28 * G, ".lrc", Muted);
        x += 32 * G;

        // Status badge area (stops cleanly before the close button).
        var rightLimit = max.X - 42 * G;
        if (!hasFolder)
        {
            var pickLbl = T("editor.pick_folder_btn");
            var pickW = MathF.Max(76 * G, MathF.Ceiling(ImGui.CalcTextSize(pickLbl).X + 16 * G));
            var warnText = T("editor.no_folder_warn");
            var warnW = MathF.Min(ImGui.CalcTextSize(warnText).X + 4 * G, MathF.Max(60 * G, rightLimit - x - pickW - 10 * G));
            Label(draw, new Vector2(x, midY), warnW, warnText, Warning);
            x += warnW + 6 * G;
            if (x + pickW < rightLimit)
            {
                ImGui.SetCursorScreenPos(new Vector2(x, inputY));
                if (ImGui.Button($"{pickLbl}##pick_dir_hdr", new Vector2(pickW, frameH))) PickStorage();
            }
        }
        else if (x + 48 * G < rightLimit)
        {
            var destHint = Path.Combine(MusicStorage.LyricsDirectory(config.MusicCacheFolder),
                LyricStorage.SanitizeFileName(lyricEditorFileName) + ".lrc");
            var badge = T(lyricEditorDirty ? "editor.badge_unsaved" : lyricEditorSavedPath != null ? "editor.badge_saved" : "editor.badge_draft");
            var badgeCol = lyricEditorDirty ? Warning : Highlight;
            var badgeW = ImGui.CalcTextSize(badge).X + 14 * G;
            var pillMin = new Vector2(x, midY - 11 * G);
            var pillMax = new Vector2(MathF.Min(x + badgeW, rightLimit), midY + 11 * G);
            draw.AddRectFilled(pillMin, pillMax, ImGui.GetColorU32(Tint), 4 * G);
            draw.AddRect(pillMin, pillMax, ImGui.GetColorU32(WithAlpha(badgeCol, 0.45f)), 4 * G);
            Label(draw, new Vector2(pillMin.X + 7 * G, midY), MathF.Max(12 * G, pillMax.X - pillMin.X - 14 * G), badge, badgeCol);
            ImGui.SetCursorScreenPos(pillMin);
            ImGui.Dummy(pillMax - pillMin);
            Hint(T("editor.save_dest_hint", destHint));
            x = pillMax.X + 8 * G;

            string? subBadge = isLiveMatching ? T("editor.badge_live")
                : isTrackBound ? T("editor.badge_track_bound")
                : isCommonBound ? T("editor.badge_common_bound")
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
        if (IconButton("close_lyric_editor", FontAwesomeIcon.Times, T("editor.close_tip"), 30))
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
        ImGui.TextDisabled(T("editor.sec_source"));
        if (SidebarAction("##SrcDownloaded", T("editor.src_downloaded"), FontAwesomeIcon.Download,
            T("editor.src_downloaded_tip")))
        {
            RefreshLyricImportLists();
            lyricImportFilter = "";
            openLyricImportPopup = true;
        }
        if (SidebarAction("##SrcLocal", T("editor.src_local"), FontAwesomeIcon.FolderOpen,
            T("editor.src_local_tip")))
        {
            dialogs.OpenFileDialog(T("editor.src_local_dialog"), ".lrc", (ok, path) =>
            {
                if (!ok || string.IsNullOrWhiteSpace(path)) return;
                LoadLyricFileIntoEditor(path, Path.GetFileNameWithoutExtension(path),
                    LyricStorage.IsInsideLyricsDirectory(config.MusicCacheFolder, path));
            });
        }
        if (SidebarAction("##SrcCurrent", T(lyricFetchTask != null ? "editor.src_loading" : "editor.src_current"), FontAwesomeIcon.Music,
            ctx.Track != null ? T("editor.src_current_tip_track", SongName(ctx.Track)) : T("editor.src_current_tip_none"),
            enabled: lyricFetchTask == null))
            LoadCurrentTrackLyrics();
        if (SidebarAction("##SrcPaste", T("editor.src_paste"), FontAwesomeIcon.Clipboard,
            T("editor.src_paste_tip")))
        {
            lyricPasteBuffer = "";
            openLyricPastePopup = true;
        }
        if (SidebarAction("##SrcNew", T("editor.src_new"), FontAwesomeIcon.Plus,
            T("editor.src_new_tip")))
            ApplyLoadedLyric(LyricTemplate, ctx.Track != null ? LyricStorage.SanitizeFileName(SongName(ctx.Track)) : T("editor.new_default_name"),
                savedPath: null, sourcePath: null, L("editor.new_created"));

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Section 2: Timing & sorting tools.
        ImGui.TextDisabled(T("editor.sec_timing"));
        var availW = ImGui.GetContentRegionAvail().X;
        var btnGap = 3 * G;
        var shiftW = MathF.Floor((availW - 3 * btnGap) / 4f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(2 * G, ImGui.GetStyle().FramePadding.Y));
        if (ImGui.Button("-0.5s##shift_m500", new Vector2(shiftW, 0))) ShiftEditor(-500);
        Hint(T("editor.shift_m500"));
        ImGui.SameLine(0, btnGap);
        if (ImGui.Button("-0.1s##shift_m100", new Vector2(shiftW, 0))) ShiftEditor(-100);
        Hint(T("editor.shift_m100"));
        ImGui.SameLine(0, btnGap);
        if (ImGui.Button("+0.1s##shift_p100", new Vector2(shiftW, 0))) ShiftEditor(100);
        Hint(T("editor.shift_p100"));
        ImGui.SameLine(0, btnGap);
        if (ImGui.Button("+0.5s##shift_p500", new Vector2(availW - 3 * (shiftW + btnGap), 0))) ShiftEditor(500);
        Hint(T("editor.shift_p500"));
        ImGui.PopStyleVar();

        if (SidebarAction("##SortByTime", T("editor.sort_time"), FontAwesomeIcon.SortAmountDown,
            T("editor.sort_time_tip")))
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
        ImGui.TextDisabled(T("editor.sec_sync_save"));
        if (ImGui.Checkbox($"{T("editor.chk_live_sync")}##live_sync", ref lyricEditorLiveSync))
            SyncLyricEditorLive();
        Hint(T("editor.chk_live_sync_tip"));
        ImGui.Checkbox($"{T("editor.chk_auto_scroll")}##auto_scroll", ref lyricEditorAutoScroll);
        Hint(T("editor.chk_auto_scroll_tip"));

        ImGui.Spacing();
        var hasFolder = !string.IsNullOrWhiteSpace(config.MusicCacheFolder);
        var canSave = hasFolder && lyricEditorText.Length > 0;
        var bindTarget = ctx.Track ?? selected ?? state?.Current;

        ImGui.BeginDisabled(!canSave);
        if (ImGui.Button($"{T("editor.save_btn")}##save_lrc", new Vector2(availW, 0)))
        {
            var path = SaveEditedLyrics(out var err);
            if (!err.IsEmpty) lyricEditorStatus = L("editor.save_failed", err);
            else if (path != null)
            {
                var bound = IsActivePathBoundTo(path, ctx.Track, out _, out _);
                lyricEditorStatus = L(bound ? "editor.saved_live" : "editor.saved_unbound", Path.GetFileName(path));
            }
        }
        Hint(T("editor.save_tip"));

        ImGui.BeginDisabled(bindTarget == null);
        if (Primary($"{T("editor.save_bind_track")}##save_bind_track", availW) && bindTarget != null)
        {
            var path = SaveEditedLyrics(out var err);
            if (!err.IsEmpty) lyricEditorStatus = L("editor.save_failed", err);
            else if (path != null)
            {
                config.LyricFiles[config.BindingKey(bindTarget)] = path;
                SaveLyricBindings();
                titles.NotifyFileChanged(path);
                SyncLyricEditorLive();
                lyricEditorStatus = L("editor.saved_bound_track", SongName(bindTarget), Path.GetFileName(path));
            }
        }
        ImGui.EndDisabled();
        Hint(bindTarget != null ? T("editor.save_bind_track_tip", SongName(bindTarget)) : T("editor.need_track_first"));

        if (ImGui.Button($"{T("editor.save_bind_common")}##save_bind_common", new Vector2(availW, 0)))
        {
            var path = SaveEditedLyrics(out var err);
            if (!err.IsEmpty) lyricEditorStatus = L("editor.save_failed", err);
            else if (path != null)
            {
                config.CommonLyricFile = path;
                SaveLyricBindings();
                titles.NotifyFileChanged(path);
                SyncLyricEditorLive();
                lyricEditorStatus = L("editor.saved_common", Path.GetFileName(path));
            }
        }
        Hint(T("editor.save_bind_common_tip"));
        ImGui.EndDisabled();
    }

    private void DrawLyricWorkspaceZone(LyricPlaybackContext ctx, int activeRow)
    {
        // Workspace top header: section title + count + Visual/Raw view toggle.
        var availW = ImGui.GetContentRegionAvail().X;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(T(lyricEditorRawMode ? "editor.view_raw" : "editor.view_rows"));
        ImGui.SameLine(0, 10 * G);
        var timedCount = lyricDoc.TimedRowCount();
        if (lyricEditorParseError != null && lyricParseLang != CurrentLanguage)
            ParseAndSyncLyricEditor();
        if (lyricEditorParseError != null && timedCount == 0)
            ImGui.TextColored(Warning, T("editor.no_timestamps_warn", lyricDoc.Rows.Count));
        else
            ImGui.TextDisabled(T("editor.rows_summary", timedCount, lyricDoc.Rows.Count, lyricSelectedRow + 1));

        var rowsLbl = T("editor.tab_rows");
        var rawLbl = T("editor.tab_raw");
        var rowsBtnW = MathF.Max(48 * G, MathF.Ceiling(ImGui.CalcTextSize(rowsLbl).X + 16 * G));
        var rawBtnW = MathF.Max(48 * G, MathF.Ceiling(ImGui.CalcTextSize(rawLbl).X + 16 * G));
        var toggleW = rowsBtnW + rawBtnW + 8 * G;
        if (availW > 260 * G)
            ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - toggleW);
        else
            ImGui.SameLine();

        if (!lyricEditorRawMode)
        {
            if (Primary($"{rowsLbl}##view_rows", rowsBtnW)) { }
            ImGui.SameLine(0, 4 * G);
            if (ImGui.Button($"{rawLbl}##view_raw", new Vector2(rawBtnW, 0)))
            {
                lyricEditorText = lyricDoc.ToLrc();
                editingTimeRow = -1;
                lyricEditorRawMode = true;
            }
        }
        else
        {
            if (ImGui.Button($"{rowsLbl}##view_rows", new Vector2(rowsBtnW, 0)))
            {
                lyricDoc = LyricDocument.Parse(lyricEditorText);
                if (lyricDoc.Rows.Count == 0) lyricDoc.Rows.Add(new LyricRow(null, ""));
                lyricSelectedRow = Math.Clamp(lyricSelectedRow, 0, lyricDoc.Rows.Count - 1);
                editingTimeRow = -1;
                lyricEditorRawMode = false;
            }
            ImGui.SameLine(0, 4 * G);
            if (Primary($"{rawLbl}##view_raw", rawBtnW)) { }
        }
        Hint(T("editor.tab_toggle_tip"));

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
            ? T(paused ? "player.btn_resume" : "player.btn_pause")
            : T(ctx.Position.HasValue ? "editor.no_pause_support" : "editor.not_playing_now");
        ImGui.SetCursorScreenPos(new Vector2(innerMin.X, ctrlY + (MathF.Max(28 * G, frameH) - 28 * G) * 0.5f));
        if (IconButton("lyric_play_pause", paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, playHint, 28,
            primary: ctx.Playing, enabled: ctx.CanTogglePause, round: true))
            ctx.TogglePause?.Invoke();

        ImGui.SetCursorScreenPos(new Vector2(innerMin.X + 34 * G, innerMax.Y - frameH));
        ImGui.BeginDisabled(!ctx.Position.HasValue);
        if (Primary($"{T("editor.stamp_next", lyricSelectedRow + 1)}##stamp_next", MathF.Max(110 * G, leftBlockW - 38 * G)) && ctx.Position.HasValue)
            StampSelectedRowAndAdvance(ctx.Position.Value);
        ImGui.EndDisabled();
        Hint(T("editor.stamp_next_tip"));

        // Subtle vertical divider aligned with the sidebar/workspace split.
        draw.AddLine(new Vector2(sepX, innerMin.Y + 2 * G), new Vector2(sepX, innerMax.Y - 2 * G), ImGui.GetColorU32(Edge));

        // Right block: Live Honorific Preview + Interactive Synced Timeline + Mode & Status strip.
        var rightX = sepX + 12 * G;
        var rightW = MathF.Max(160 * G, innerMax.X - rightX);

        // Top strip of right block: Live Honorific preview pill + exact clock.
        var previewTitle = ctx.Track != null ? ctx.Track.Title
            : lyricEditorFileName.Length > 0 ? lyricEditorFileName : T("editor.sample_song");
        var stripArtist = ctx.Track?.Online == null;
        var previewKey = (previewTitle, config.TitleMode, stripArtist);
        if (lyricPreviewCaption == null || lyricPreviewKey != previewKey)
        {
            lyricPreviewCaption = new SongCaption(previewTitle, config.TitleMode, stripArtist);
            lyricPreviewKey = previewKey;
        }
        var previewText = lyricPreviewCaption.Render(lyricEditorParsed, ctx.Position, config.LyricAdvanceMs);
        var previewLabel = T("editor.live_title_preview", previewText);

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
            tip.Append(T("editor.tl_time", hoverFmt));
            if (hoveredMarkerRow >= 0)
            {
                var mr = lyricDoc.Rows[hoveredMarkerRow];
                var preview = string.IsNullOrWhiteSpace(mr.Text) ? T("editor.interlude") : mr.Text;
                tip.Append('\n').Append(T("editor.tl_marker", hoveredMarkerRow + 1, LyricDocument.FormatSidebarTime(mr.TimeMs), preview));
            }
            if (ctx.CanSeek)
            {
                tip.Append('\n').Append(T(pickByLeft ? "editor.tl_tip_pick" : "editor.tl_tip_seek", lyricSelectedRow + 1, hoverFmt));
            }
            else
            {
                tip.Append('\n').Append(T("editor.tl_tip_pick_only", lyricSelectedRow + 1, hoverFmt));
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
            var modeLabel = T(lyricTimelinePickMode ? "editor.tl_mode_pick" : "editor.tl_mode_seek");
            var modeW = ImGui.CalcTextSize(modeLabel).X + 18 * G;
            if (lyricTimelinePickMode)
            {
                if (Primary($"{modeLabel}##tl_mode_btn", modeW)) lyricTimelinePickMode = false;
            }
            else
            {
                if (ImGui.Button($"{modeLabel}##tl_mode_btn", new Vector2(modeW, 0))) lyricTimelinePickMode = true;
            }
            Hint(T(lyricTimelinePickMode ? "editor.tl_mode_pick_tip" : "editor.tl_mode_seek_tip"));
            statusStartX = rightX + modeW + 10 * G;
        }
        else
        {
            var autoHint = T("editor.tl_auto_hint", lyricSelectedRow + 1);
            var hintW = ImGui.CalcTextSize(autoHint).X + 6 * G;
            Label(draw, new Vector2(rightX, modeRowY + frameH * 0.5f), MathF.Min(hintW, rightW), autoHint, Warning);
            statusStartX = rightX + hintW + 10 * G;
        }

        var statusAvailW = innerMax.X - statusStartX;
        if (statusAvailW > 40 * G)
        {
            var msg = !lyricEditorStatus.IsEmpty
                ? lyricEditorStatus.Resolve()
                : ctx.CanSeek ? T("editor.tl_right_hint") : "";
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
        Label(parentDraw, new Vector2(boxMin.X + tsX, hdrMidY), sidebarW - tsX - 6 * G, T("editor.col_ts"), Highlight);
        Label(parentDraw, new Vector2(boxMin.X + sidebarW + 10 * G, hdrMidY), MathF.Max(60 * G, boxW - sidebarW - actionsSpan - 32 * G), T("editor.col_lyric"), Ink);
        var opsLbl = T("editor.col_ops");
        var opsW = ImGui.CalcTextSize(opsLbl).X;
        Label(parentDraw, new Vector2(MathF.Round(boxMax.X - 10 * G - (actionsSpan + opsW) * 0.5f), hdrMidY), opsW + 6 * G, opsLbl, Muted);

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
                        T("editor.row_singing_tip", i + 1), enabled: true, raisedBg: false))
                        lyricSelectedRow = i;
                }
                else
                {
                    if (CenteredTextButton("##num", $"{i + 1:00}", new Vector2(numW, frameH), isSelected ? Warning : Muted))
                        lyricSelectedRow = i;
                    Hint(T("editor.row_select_tip", i + 1));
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
                        lyricEditorStatus = L("editor.ts_format_err");
                    editingTimeRow = -1;
                }
                Hint(T("editor.ts_input_tip"));

                ImGui.SetCursorScreenPos(new Vector2(boxMin.X + minusX, innerY));
                if (CompactIconButton("##minus", FontAwesomeIcon.Minus, new Vector2(nudgeW, frameH),
                    T("editor.row_minus100"), enabled: row.TimeMs.HasValue, raisedBg: true) && row.TimeMs.HasValue)
                    SetRowTimestampMs(i, Math.Max(0, row.TimeMs.Value - 100));

                ImGui.SetCursorScreenPos(new Vector2(boxMin.X + plusX, innerY));
                if (CompactIconButton("##plus", FontAwesomeIcon.Plus, new Vector2(nudgeW, frameH),
                    T("editor.row_plus100"), enabled: row.TimeMs.HasValue, raisedBg: true) && row.TimeMs.HasValue)
                    SetRowTimestampMs(i, row.TimeMs.Value + 100);

                ImGui.SetCursorScreenPos(new Vector2(boxMin.X + stampX, innerY));
                if (CompactIconButton("##stamp", FontAwesomeIcon.Clock, new Vector2(stampW, frameH),
                    ctx.Position.HasValue ? T("editor.row_stamp_now", i + 1, LyricDocument.FormatSidebarTime((int)Math.Round(ctx.Position.Value * 1000))) : T("editor.not_playing_now"),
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
                var enterPressed = ImGui.InputTextWithHint("##lyric", T("editor.row_lyric_hint"), ref lyricBuf, 512, ImGuiInputTextFlags.EnterReturnsTrue);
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
                    row.TimeMs.HasValue && ctx.CanSeek ? T("editor.row_seek_to", LyricDocument.FormatSidebarTime(row.TimeMs)) : T("editor.row_seek_disabled"),
                    enabled: row.TimeMs.HasValue && ctx.CanSeek, raisedBg: false) && row.TimeMs.HasValue)
                {
                    lyricSelectedRow = i;
                    ctx.Seek?.Invoke(row.TimeMs.Value / 1000.0);
                }
                ImGui.SetCursorScreenPos(new Vector2(actX + frameH + 3 * G, innerY));
                if (CompactIconButton("##insert", FontAwesomeIcon.Plus, new Vector2(frameH, frameH), T("editor.row_insert_below"), enabled: true, raisedBg: false))
                    insertAfter = i;
                ImGui.SetCursorScreenPos(new Vector2(actX + (frameH + 3 * G) * 2, innerY));
                if (CompactIconButton("##delete", FontAwesomeIcon.Times, new Vector2(frameH, frameH), T("editor.row_delete"), enabled: true, raisedBg: false))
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
            if (ImGui.Button($"{T("editor.add_row_btn")}##add_lyric_row", new Vector2(MathF.Max(120 * G, rightEdgeX - lyricStartX), 0)))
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
        var open = ImGui.BeginPopup(LyricPastePopup());
        ImGui.PopStyleVar();
        if (!open) return;

        ImGui.TextColored(Highlight, T("editor.paste_title"));
        ImGui.TextDisabled(T("editor.paste_sub"));
        var inputH = MathF.Max(140 * G, ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing() * 1.3f);
        ImGui.InputTextMultiline("##LyricPasteInput", ref lyricPasteBuffer, 262144, new Vector2(-1, inputH));

        var hasText = !string.IsNullOrWhiteSpace(lyricPasteBuffer);
        ImGui.BeginDisabled(!hasText);
        if (Primary($"{T("editor.paste_replace")}##paste_replace"))
        {
            var next = LyricDocument.FromPlainText(lyricPasteBuffer);
            if (next.Rows.Count > 0)
            {
                lyricDoc = next;
                lyricSelectedRow = 0;
                lyricEditorRawMode = false;
                lyricEditorStatus = L("editor.paste_replaced", next.Rows.Count);
                MarkDocumentEdited(resetTimeEdit: true);
            }
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button($"{T("editor.paste_append")}##paste_append"))
        {
            var hadOnlyEmpty = lyricDoc.Rows.Count == 1 && !lyricDoc.Rows[0].TimeMs.HasValue && lyricDoc.Rows[0].Text.Length == 0;
            if (hadOnlyEmpty) lyricDoc.Rows.Clear();
            var added = LyricDocument.AppendPlainText(lyricDoc, lyricPasteBuffer);
            if (added > 0)
            {
                lyricEditorRawMode = false;
                lyricEditorStatus = L("editor.paste_appended", added);
                MarkDocumentEdited(resetTimeEdit: true);
            }
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button($"{T("common.cancel")}##paste_cancel")) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void DrawLyricImportPopup()
    {
        ImGui.SetNextWindowSize(new Vector2(460 * G, 340 * G), ImGuiCond.FirstUseEver);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 10) * G);
        var open = ImGui.BeginPopup(LyricImportPopup());
        ImGui.PopStyleVar();
        if (!open) return;
        if (lyricImportLang != CurrentLanguage) RefreshLyricImportLists();

        if (string.IsNullOrWhiteSpace(config.MusicCacheFolder))
        {
            ImGui.TextColored(Warning, T("editor.import_no_folder"));
            ImGui.TextWrapped(T("editor.import_no_folder_desc"));
            if (Primary($"{T("storage.select_folder")}##imp_pick_dir"))
            {
                ImGui.CloseCurrentPopup();
                PickStorage();
            }
            ImGui.SameLine();
            if (ImGui.Button($"{T("common.close")}##imp_close_nodir")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        if (lyricImportTab == 0)
        {
            if (Primary($"{T("editor.tab_dl_lyrics", downloadedLyrics.Count)}##tab_dl_lyrics")) lyricImportTab = 0;
            ImGui.SameLine();
            if (ImGui.Button($"{T("editor.tab_saved_lyrics", savedLyrics.Count)}##tab_saved_lyrics")) lyricImportTab = 1;
        }
        else
        {
            if (ImGui.Button($"{T("editor.tab_dl_lyrics", downloadedLyrics.Count)}##tab_dl_lyrics")) lyricImportTab = 0;
            ImGui.SameLine();
            if (Primary($"{T("editor.tab_saved_lyrics", savedLyrics.Count)}##tab_saved_lyrics")) lyricImportTab = 1;
        }
        ImGui.SameLine();
        if (IconButton("refresh_lyric_list", FontAwesomeIcon.SyncAlt, T("editor.rescan_lyrics_tip"), ImGui.GetFrameHeight() / G))
            RefreshLyricImportLists();

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##LyricImportFilter", T("editor.filter_lyrics_hint"), ref lyricImportFilter, 128);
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
                ImGui.TextDisabled(T(lyricImportTab == 0 ? "editor.no_dl_lyrics" : "editor.no_saved_lyrics"));
            }
        }
        ImGui.EndChild();

        if (ImGui.Button($"{T("common.close")}##imp_close")) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }
}

using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using DJstudio.Core;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private LibraryFolders libraryFolders = null!;
    private string[] folderNames = [];
    private string folderNamesLang = "";
    private int folderIndex;
    private bool resetLibraryScroll;
    private bool revealSelection;
    private sealed record DownloadRequest(Track Track, long? Intent, bool Checked = false)
    {
        public bool CheckOnly => Intent.HasValue && !Checked;
    }

    private DownloadRequest? pendingDownload;
    private DownloadRequest? downloadPrompt;
    private bool pickingStorage;
    private Task<(DownloadRequest Request, string? Path)>? download;
    private CancellationTokenSource? downloadCancel;
    private Track? downloaded;
    private string downloadGroup = LibraryFolders.Gd;
    private LocalizedText downloadStatus;

    private void RebuildFolderChoices(string key)
    {
        libraryFolders = new LibraryFolders(config.MusicFolders, config.MusicFiles, config.MusicCacheFolder);
        folderNames = libraryFolders.Groups.Select(g => ImGuiLabel(g.Name)).ToArray();
        folderNamesLang = CurrentLanguage;
        folderIndex = libraryFolders.IndexOf(key);
        config.MusicFolderView = libraryFolders.Groups[folderIndex].Key;
    }

    private void SelectFolder(string key)
    {
        folderIndex = libraryFolders.IndexOf(key);
        config.MusicFolderView = libraryFolders.Groups[folderIndex].Key;
        filter = "";
        if (import == null) libraryStatus = "";
        RefreshTracks();
        Save();
    }

    private void SelectImportedTrack(Track track)
    {
        localSelection = selected = track;
        actionTrack = null;
        for (var i = 0; i < tracks.Count; i++)
            if (tracks[i] == track)
            {
                page = i / PageSize;
                revealSelection = true;
                break;
            }
    }

    private void DrawFolderFilter()
    {
        if (folderNamesLang != CurrentLanguage) RebuildFolderChoices(config.MusicFolderView);
        var width = ImGui.GetContentRegionAvail().X;
        if (Combo("##library_folder", ref folderIndex, folderNames, width * .40f)) SelectFolder(libraryFolders.Groups[folderIndex].Key);
        var group = libraryFolders.Groups[folderIndex];
        Hint(group.Directory.Length > 0 ? group.Directory : group.Name);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
        if (ImGui.InputTextWithHint("##trackSearch", T("library.search_hint"), ref filter, 512)) RefreshTracks();
        ImGui.SameLine();
        if (IconButton("rescan_lib", FontAwesomeIcon.SyncAlt, T("library.rescan_tip"), ImGui.GetFrameHeight() / G,
            enabled: import == null && download == null)) ReloadLibrary();
    }

    private void DrawEmptyFolder()
    {
        if (import != null) return;
        if (filter.Length > 0) ImGui.TextDisabled(T("library.no_match"));
        else if (libraryFolders.Groups[folderIndex].Key is LibraryFolders.Gd or LibraryFolders.Other)
        {
            if (config.MusicCacheFolder.Length == 0)
            {
                if (ImGui.Button($"{T("storage.select_folder")}##pick_storage_empty")) PickStorage();
            }
            else ImGui.TextDisabled(T("library.no_downloads"));
        }
        else ImGui.TextDisabled(T("library.empty_tip"));
    }

    private void PickStorage()
    {
        if (pickingStorage) return;
        pickingStorage = true;
        dialogs.OpenFolderDialog(T("storage.pick_dialog"), (ok, path) =>
        {
            pickingStorage = false;
            if (!ok || string.IsNullOrWhiteSpace(path) || import != null || download != null)
            {
                pendingDownload = null;
                return;
            }
            config.MusicCacheFolder = path;
            downloaded = null;
            downloadStatus = "";
            recentSelection = null;
            RebuildFolderChoices(config.MusicFolderView);
            ApplyCacheSettings();
            ReloadLibrary();
        });
    }

    // Called from different lists and menus. Capture intent here, before any dialog or I/O.
    private void RequestDownload(Track track, bool playAfter)
    {
        if (track.Online == null || lifetime.IsCancellationRequested) return;
        if (!playAfter && (download != null || import != null)) return;
        downloadPrompt = null;
        pendingDownload = new(track, playAfter ? playback.IntentVersion : null);
    }

    private void DrawDownloadPopup()
    {
        var popup = $"{T("storage.confirm_dl_title")}###DJstudioDownload";
        // A new double-click supersedes an earlier one even if neither has reached playback yet.
        // Wait for the folder picker's library rebuild before importing a file into the new catalog.
        if (download != null || import != null || pickingStorage) return;
        if (pendingDownload is { } request)
        {
            if (request.Intent is long version && playback.IntentVersion != version)
            {
                pendingDownload = null;
                return;
            }
            if (string.IsNullOrWhiteSpace(config.MusicCacheFolder))
            {
                PickStorage();
                return;
            }
            pendingDownload = null;
            if (request.CheckOnly)
            {
                StartDownload(request);
                return;
            }
            downloadPrompt = request;
            ImGui.OpenPopup(popup);
        }
        if (downloadPrompt is not { } prompt) return;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 12) * G);
        var open = ImGui.BeginPopup(popup);
        ImGui.PopStyleVar();
        if (!open)
        {
            downloadPrompt = null;
            return;
        }
        var track = prompt.Track;
        var gd = track.SourceId == OnlineSource.BuiltInId;
        ImGui.PushTextWrapPos(360 * G);
        ImGui.TextUnformatted(track.Title);
        ImGui.TextDisabled(MusicStorage.DownloadDirectory(config.MusicCacheFolder, gd));
        ImGui.TextColored(Warning, T(gd ? "storage.dl_gd_warn" : "storage.dl_other_warn"));
        ImGui.PopTextWrapPos();
        var cancel = ImGui.Button($"{T("common.cancel")}##cancel_dl_popup") || prompt.Intent is long expected && playback.IntentVersion != expected;
        ImGui.SameLine();
        if (cancel || Primary($"{T(prompt.Intent.HasValue ? "storage.dl_confirm_play" : "storage.dl_confirm_only")}##ok_dl_popup"))
        {
            if (!cancel) StartDownload(prompt);
            downloadPrompt = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawDownloadStatus()
    {
        var width = ImGui.GetContentRegionAvail().X;
        var height = ImGui.GetFontSize();
        var statusText = downloadStatus.Resolve();
        Label(ImGui.GetCursorScreenPos() + new Vector2(0, height / 2), width, statusText, Muted);
        ImGui.Dummy(new Vector2(width, height));
        Hint(statusText);
        if (download != null)
        {
            if (ImGui.SmallButton($"{T("storage.cancel_dl")}##cancel_dl"))
            {
                pendingDownload = null;
                downloadCancel?.Cancel();
            }
            return;
        }
        if (downloaded != null)
        {
            if (ImGui.SmallButton($"{T("storage.view_downloads")}##view_dl"))
            {
                SelectFolder(downloadGroup);
                SelectImportedTrack(downloaded);
                currentPage = Page.Local;
                downloadStatus = LocalizedText.Empty;
                return;
            }
            ImGui.SameLine();
        }
        if (ImGui.SmallButton($"{T("common.close")}##close_dl_status")) downloadStatus = LocalizedText.Empty;
    }

    private void StartDownload(DownloadRequest request)
    {
        var folder = config.MusicCacheFolder;
        var track = request.Track;
        downloaded = null;
        downloadGroup = track.SourceId == OnlineSource.BuiltInId ? LibraryFolders.Gd : LibraryFolders.Other;
        downloadCancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = downloadCancel.Token;
        downloadStatus = L(request.CheckOnly ? "storage.checking_dl" : "storage.downloading", track.Title);
        download = Task.Run(async () =>
        {
            var path = request.CheckOnly ? MusicDownload.FindExisting(track, folder, token)
                : await MusicDownload.SaveAsync(sources, track, folder, token).ConfigureAwait(false);
            return (request, path);
        }, token);
    }

    private void PollDownload()
    {
        if (download is not { IsCompleted: true } job) return;
        download = null;
        // SaveAsync returns committed audio even when sidecar work was cancelled.
        var cancelled = downloadCancel?.IsCancellationRequested != false;
        downloadCancel?.Dispose();
        downloadCancel = null;
        downloadStatus = ReadResult(job, result =>
        {
            var (request, path) = result;
            if (request.CheckOnly && cancelled) return L("common.cancelled");
            if (request.CheckOnly && pendingDownload != null) return LocalizedText.Empty;
            if (path == null)
            {
                pendingDownload = request with { Checked = true };
                return LocalizedText.Empty;
            }
            downloaded = local.ImportFile(path);
            LinkDownloadLyrics(request.Track, downloaded);
            var previous = page;
            RefreshTracks();
            page = Math.Min(previous, Math.Max(0, (tracks.Count - 1) / PageSize));
            if (!cancelled && pendingDownload == null && request.Intent is long version && !lifetime.IsCancellationRequested &&
                playback.TryPlayNow(downloaded, version)) return L("storage.playing_local", downloaded.Title);
            return L("storage.saved_track", downloaded.Title);
        });
    }

    private void CancelDownload()
    {
        pendingDownload = downloadPrompt = null;
        downloadCancel?.Cancel();
        downloadCancel?.Dispose();
        downloadCancel = null;
    }
}

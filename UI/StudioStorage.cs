using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using DJstudio.Core.Sources;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private LibraryFolders libraryFolders = null!;
    private string[] folderNames = [];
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
    private string downloadStatus = "";

    private void RebuildFolderChoices(string key)
    {
        libraryFolders = new LibraryFolders(config.MusicFolders, config.MusicFiles, config.MusicCacheFolder);
        folderNames = libraryFolders.Groups.Select(g => ImGuiLabel(g.Name)).ToArray();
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
        var width = ImGui.GetContentRegionAvail().X;
        if (Combo("##曲库目录", ref folderIndex, folderNames, width * .40f)) SelectFolder(libraryFolders.Groups[folderIndex].Key);
        var group = libraryFolders.Groups[folderIndex];
        Hint(group.Directory.Length > 0 ? group.Directory : group.Name);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
        if (ImGui.InputTextWithHint("##trackSearch", "搜索歌名或路径", ref filter, 512)) RefreshTracks();
        ImGui.SameLine();
        if (IconButton("重新扫描", FontAwesomeIcon.SyncAlt, "刷新曲库与下载目录", ImGui.GetFrameHeight() / G,
            enabled: import == null && download == null)) ReloadLibrary();
    }

    private void DrawEmptyFolder()
    {
        if (import != null) return;
        if (filter.Length > 0) ImGui.TextDisabled("当前文件夹没有匹配的曲目。");
        else if (libraryFolders.Groups[folderIndex].Key is LibraryFolders.Gd or LibraryFolders.Other)
        {
            if (config.MusicCacheFolder.Length == 0)
            {
                if (ImGui.Button("选择 DJstudio 文件夹")) PickStorage();
            }
            else ImGui.TextDisabled("暂无已下载的歌曲。");
        }
        else ImGui.TextDisabled("导入文件或扫描文件夹，将在曲库中分别显示。");
    }

    private void PickStorage()
    {
        if (pickingStorage) return;
        pickingStorage = true;
        dialogs.OpenFolderDialog("选择 DJstudio 文件夹或其上级目录", (ok, path) =>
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
        const string popup = "确认下载##DJstudio";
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
        ImGui.TextColored(Warning, gd
            ? "GD 音乐台公开条款禁止下载。仅在另获音源及权利人明确授权时保存。"
            : "请确认音源和权利人允许下载音频、歌词与封面。");
        ImGui.PopTextWrapPos();
        var cancel = ImGui.Button("取消") || prompt.Intent is long expected && playback.IntentVersion != expected;
        ImGui.SameLine();
        if (cancel || Primary(prompt.Intent.HasValue ? "已获授权，下载并播放" : "已获授权，下载"))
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
        Label(ImGui.GetCursorScreenPos() + new Vector2(0, height / 2), width, downloadStatus, Muted);
        ImGui.Dummy(new Vector2(width, height));
        Hint(downloadStatus);
        if (download != null)
        {
            if (ImGui.SmallButton("取消下载"))
            {
                pendingDownload = null;
                downloadCancel?.Cancel();
            }
            return;
        }
        if (downloaded != null)
        {
            if (ImGui.SmallButton("查看下载"))
            {
                SelectFolder(downloadGroup);
                SelectImportedTrack(downloaded);
                currentPage = Page.Local;
                downloadStatus = "";
                return;
            }
            ImGui.SameLine();
        }
        if (ImGui.SmallButton("关闭##下载提示")) downloadStatus = "";
    }

    private void StartDownload(DownloadRequest request)
    {
        var folder = config.MusicCacheFolder;
        var track = request.Track;
        downloaded = null;
        downloadGroup = track.SourceId == OnlineSource.BuiltInId ? LibraryFolders.Gd : LibraryFolders.Other;
        downloadCancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = downloadCancel.Token;
        downloadStatus = request.CheckOnly ? $"查找下载 · {track.Title}" : $"正在下载 · {track.Title}";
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
            if (request.CheckOnly && cancelled) return "操作已取消。";
            if (request.CheckOnly && pendingDownload != null) return "";
            if (path == null)
            {
                pendingDownload = request with { Checked = true };
                return "";
            }
            downloaded = local.ImportFile(path);
            LinkDownloadLyrics(request.Track, downloaded);
            var previous = page;
            RefreshTracks();
            page = Math.Min(previous, Math.Max(0, (tracks.Count - 1) / PageSize));
            if (!cancelled && pendingDownload == null && request.Intent is long version && !lifetime.IsCancellationRequested &&
                playback.TryPlayNow(downloaded, version)) return $"播放本地 · {downloaded.Title}";
            return $"已保存 · {downloaded.Title}";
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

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
    private Task<string>? download;
    private CancellationTokenSource? downloadCancel;
    private Track? downloadTrack;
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
        ImGui.SetNextItemWidth(width * .40f);
        if (Combo("##曲库目录", ref folderIndex, folderNames)) SelectFolder(libraryFolders.Groups[folderIndex].Key);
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
        dialogs.OpenFolderDialog("选择 DJstudio 文件夹或其上级目录", (ok, path) =>
        {
            if (!ok || string.IsNullOrWhiteSpace(path) || import != null || download != null) return;
            config.MusicCacheFolder = path;
            downloaded = null;
            downloadStatus = "";
            recentSelection = null;
            RebuildFolderChoices(config.MusicFolderView);
            ApplyCacheSettings();
            ReloadLibrary();
        });
    }

    private bool DrawDownload(Track? choice)
    {
        ImGui.SameLine();
        var enabled = choice?.Online != null && import == null && download == null;
        var wide = ImGui.GetContentRegionAvail().X >= ImGui.CalcTextSize("下载").X + 2 * ImGui.GetStyle().FramePadding.X;
        ImGui.BeginDisabled(!enabled);
        var click = wide ? ImGui.Button("下载") : IconButton("下载", FontAwesomeIcon.Download, "下载歌曲", ImGui.GetFrameHeight() / G);
        ImGui.EndDisabled();
        if (config.MusicCacheFolder.Length == 0) Hint("请先选择 DJstudio 文件夹，再点下载确认保存。");
        if (click && choice != null)
        {
            if (config.MusicCacheFolder.Length == 0) PickStorage();
            else
            {
                downloadTrack = choice;
                ImGui.OpenPopup("确认下载##DJstudio");
            }
        }
        if (ImGui.BeginPopup("确认下载##DJstudio"))
        {
            if (downloadTrack is { } track)
            {
                var gd = track.SourceId == OnlineSource.BuiltInId;
                ImGui.PushTextWrapPos(360 * G);
                ImGui.TextUnformatted(track.Title);
                ImGui.TextDisabled(MusicStorage.DownloadDirectory(config.MusicCacheFolder, gd));
                ImGui.TextColored(Warning, gd
                    ? "GD 音乐台公开条款禁止下载。仅在另获音源及权利人明确授权时保存。"
                    : "请确认音源和权利人允许下载音频、歌词与封面。");
                ImGui.PopTextWrapPos();
                if (ImGui.Button("取消")) ImGui.CloseCurrentPopup();
                ImGui.SameLine();
                if (Primary("已获授权，下载"))
                {
                    StartDownload(track);
                    ImGui.CloseCurrentPopup();
                }
            }
            ImGui.EndPopup();
        }
        if (download == null && downloadStatus.Length == 0) return false;
        if (download != null)
        {
            if (ImGui.SmallButton("取消下载")) downloadCancel?.Cancel();
        }
        else if (downloaded != null)
        {
            if (ImGui.SmallButton("查看下载"))
            {
                SelectFolder(downloadGroup);
                SelectImportedTrack(downloaded);
                currentPage = Page.Local;
                downloadStatus = "";
                return true;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("关闭提示")) downloadStatus = "";
        }
        else if (ImGui.SmallButton("关闭提示")) downloadStatus = "";
        ImGui.SameLine();
        var width = ImGui.GetContentRegionAvail().X;
        Label(ImGui.GetCursorScreenPos() + new Vector2(0, ImGui.GetFontSize() / 2), width, downloadStatus, Muted);
        ImGui.Dummy(new Vector2(width, ImGui.GetFontSize()));
        Hint(downloadStatus);
        return true;
    }

    private void StartDownload(Track track)
    {
        var folder = config.MusicCacheFolder;
        if (download != null || import != null || folder.Length == 0) return;
        downloaded = null;
        downloadGroup = track.SourceId == OnlineSource.BuiltInId ? LibraryFolders.Gd : LibraryFolders.Other;
        downloadCancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = downloadCancel.Token;
        downloadStatus = $"正在下载 · {track.Title}";
        download = Task.Run(() => MusicDownload.SaveAsync(sources, track, folder, token), token);
    }

    private void PollDownload()
    {
        if (download is not { IsCompleted: true } job) return;
        download = null;
        downloadCancel?.Dispose();
        downloadCancel = null;
        downloadStatus = ReadResult(job, path =>
        {
            downloaded = local.ImportFile(path);
            var previous = page;
            RefreshTracks();
            page = Math.Min(previous, Math.Max(0, (tracks.Count - 1) / PageSize));
            return $"已保存 · {downloaded.Title}";
        });
    }

    private void CancelDownload()
    {
        downloadCancel?.Cancel();
        downloadCancel?.Dispose();
        downloadCancel = null;
    }
}

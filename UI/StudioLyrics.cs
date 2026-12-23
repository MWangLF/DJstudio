using Dalamud.Bindings.ImGui;
using DJstudio.Core.Sources;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private void DrawLyricBindings()
    {
        ImGui.Separator();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Highlight, "歌词绑定");
        ImGui.SameLine();
        if (Primary("实时编辑歌词")) OpenLyricEditor();
        Hint("打开二级歌词编辑窗口，支持导入下载歌词或本地 .lrc，修改后保存到 DJstudio 文件夹并实时生效。");
        var song = selected ?? state.Current;
        if (song != null)
        {
            var key = config.BindingKey(song);
            var bound = config.LyricFiles.TryGetValue(key, out var path);
            if (ImGui.Button(bound ? "取消绑定" : "绑定歌词")) EditLyricBinding(key, bound);
            ImGui.SameLine();
            ImGui.TextUnformatted($"{(selected != null ? "已选" : "正在播放")} · {song.Title}");
            if (bound) Hint(path!);
        }
        else ImGui.TextDisabled("右键任意歌曲可单独绑定 LRC 歌词。");
        var common = config.CommonLyricFile.Length > 0;
        if (ImGui.Button(common ? "取消公共绑定" : "公共绑定")) EditLyricBinding(null, common);
        ImGui.SameLine();
        ImGui.TextUnformatted(common ? Path.GetFileName(config.CommonLyricFile) : "未设置公共歌词");
        if (common) Hint(config.CommonLyricFile);
        ImGui.TextDisabled("单曲绑定优先，其余歌曲使用公共歌词。取消公共绑定后恢复同名或在线歌词。");
        ImGui.Separator();
    }

    private void EditLyricBinding(string? key, bool remove)
    {
        if (remove)
        {
            if (key == null) config.CommonLyricFile = "";
            else config.LyricFiles.Remove(key);
            SaveLyricBindings();
            return;
        }
        // The file dialog can outlive the original row, selection and playback session.
        dialogs.OpenFileDialog(key == null ? "选择公共歌词" : "选择单曲歌词", ".lrc", (ok, path) =>
        {
            if (!ok || !path.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase)) return;
            if (key == null) config.CommonLyricFile = path;
            else config.LyricFiles[key] = path;
            SaveLyricBindings();
        });
    }

    private void LinkDownloadLyrics(Track onlineTrack, Track localTrack)
    {
        // The downloaded file and its online recording share a binding, unless the user already
        // assigned an independent local LRC before the file was associated with this recording.
        if (config.LyricFiles.ContainsKey(localTrack.Id) || config.BindingKey(localTrack) == onlineTrack.LyricKey) return;
        config.DownloadLyricKeys[localTrack.Id] = onlineTrack.LyricKey;
        Save();
    }

    private void SaveLyricBindings()
    {
        cache.SetManualLyrics(config.LyricFiles.Keys);
        titles.Reload();
        Save();
    }
}

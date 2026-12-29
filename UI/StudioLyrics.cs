using Dalamud.Bindings.ImGui;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private void DrawLyricBindings()
    {
        ImGui.Separator();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Highlight, T("lyrics.bindings_title"));
        ImGui.SameLine();
        if (Primary($"{T("lyrics.open_editor_btn")}##open_lyric_editor")) OpenLyricEditor();
        Hint(T("lyrics.open_editor_hint"));
        var song = selected ?? state.Current;
        if (song != null)
        {
            var key = config.BindingKey(song);
            var bound = config.LyricFiles.TryGetValue(key, out var path);
            if (ImGui.Button($"{T(bound ? "menu.unbind_lyrics" : "menu.bind_lyrics")}##bind_track")) EditLyricBinding(key, bound);
            ImGui.SameLine();
            ImGui.TextUnformatted($"{T(selected != null ? "lyrics.selected_prefix" : "common.playing")} · {song.Title}");
            if (bound) Hint(path!);
        }
        else ImGui.TextDisabled(T("lyrics.right_click_bind_tip"));
        var common = config.CommonLyricFile.Length > 0;
        if (ImGui.Button($"{T(common ? "lyrics.common_unbind" : "lyrics.common_bind")}##bind_common")) EditLyricBinding(null, common);
        ImGui.SameLine();
        ImGui.TextUnformatted(common ? Path.GetFileName(config.CommonLyricFile) : T("lyrics.common_none"));
        if (common) Hint(config.CommonLyricFile);
        ImGui.TextDisabled(T("lyrics.common_note"));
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
        dialogs.OpenFileDialog(T(key == null ? "lyrics.dialog_common" : "lyrics.dialog_track"), ".lrc", (ok, path) =>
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
        ResetLyricPreviewSelection();
        Save();
    }
}

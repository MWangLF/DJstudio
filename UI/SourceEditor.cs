using Dalamud.Bindings.ImGui;
using DJstudio.Core;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;

namespace DJstudio.UI;

internal sealed class SourceEditor(Configuration config, Action changed)
{
    private OnlineSource? draft;
    private bool showUrls;
    private LocalizedText error;

    public void Draw()
    {
        ImGui.PushID(nameof(SourceEditor));
        ImGui.PushTextWrapPos();
        if (draft is { } source)
            DrawEditor(source);
        else
            DrawList();
        ImGui.PopTextWrapPos();
        ImGui.PopID();
    }

    private static void ContinueRow(string label, bool toggle = false)
    {
        var style = ImGui.GetStyle();
        var extra = toggle ? ImGui.GetFrameHeight() + style.ItemInnerSpacing.X : 2 * style.FramePadding.X;
        var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        if (ImGui.GetItemRectMax().X + style.ItemSpacing.X + ImGui.CalcTextSize(label).X + extra <= right)
            ImGui.SameLine();
    }

    private void DrawList()
    {
        if (ImGui.Button($"{T("source.add_btn")}##add_source"))
            Edit(new OnlineSource());
        ImGui.TextDisabled(T("source.fallback_note"));
        ImGui.Separator();
        DrawDefault(OnlineSource.BuiltIn);
        ContinueRow(OnlineSource.BuiltIn.Name);
        ImGui.TextUnformatted(OnlineSource.BuiltIn.Name);
        StudioStyle.Hint(T("source.gd_hint", OnlineSource.GdInternationalSite, OnlineSource.GdDeveloperApi));

        for (var i = 0; i < config.MusicSources.Count; i++)
        {
            var source = config.MusicSources[i];
            ImGui.PushID(source.Id);
            ImGui.Separator();
            ImGui.TextUnformatted($"{source.Name} · {(source.GdCompatible ? "GD" : "JSON GET")}");
            DrawDefault(source);
            var enableLbl = T("common.enable");
            ContinueRow(enableLbl, toggle: true);
            var enabled = source.Enabled;
            if (ImGui.Checkbox($"{enableLbl}##enable", ref enabled))
            {
                source.Enabled = enabled;
                Commit();
            }
            var editLbl = T("common.edit");
            ContinueRow(editLbl);
            if (ImGui.Button($"{editLbl}##edit"))
                Edit(source with { });
            var delLbl = T("common.delete");
            ContinueRow(delLbl);
            if (ImGui.Button($"{delLbl}##del"))
                ImGui.OpenPopup("confirm_delete_src");
            if (ImGui.BeginPopup("confirm_delete_src"))
            {
                ImGui.PushTextWrapPos(ImGui.GetFontSize() * 20);
                ImGui.TextUnformatted(T("source.delete_confirm", source.Name));
                ImGui.PopTextWrapPos();
                if (ImGui.Button($"{T("common.cancel")}##cancel_del"))
                    ImGui.CloseCurrentPopup();
                ImGui.SameLine();
                if (ImGui.Button($"{T("source.delete_ok")}##ok_del"))
                {
                    config.MusicSources.RemoveAt(i--);
                    ImGui.CloseCurrentPopup();
                    Commit();
                }
                ImGui.EndPopup();
            }
            ImGui.PopID();
        }
    }

    private void DrawDefault(OnlineSource source)
    {
        var selected = config.DefaultMusicSource == source.Id;
        ImGui.BeginDisabled(!source.Enabled);
        if (ImGui.RadioButton($"{T("common.default")}##default", selected) && !selected)
        {
            config.DefaultMusicSource = source.Id;
            changed();
        }
        ImGui.EndDisabled();
    }

    private void Edit(OnlineSource source)
    {
        draft = source;
        showUrls = !config.MusicSources.Any(s => s.Id == source.Id);
        error = "";
    }

    private void DrawEditor(OnlineSource source)
    {
        if (ImGui.RadioButton($"{T("source.gd_compat")}##gd_compat", source.GdCompatible))
            source.GdCompatible = true;
        var customLbl = T("source.custom_json");
        ContinueRow(customLbl, toggle: true);
        if (ImGui.RadioButton($"{customLbl}##custom_json", !source.GdCompatible))
            source.GdCompatible = false;
        var showLbl = T("source.show_urls");
        ContinueRow(showLbl, toggle: true);
        ImGui.Checkbox($"{showLbl}##show_urls", ref showUrls);
        ImGui.TextDisabled(T("source.no_secrets"));

        source.Name = Field("name", T("source.field_name"), source.Name, T("source.field_name_hint"));
        source.Platform = Field("platform", T("source.field_platform"), source.Platform, "netease");
        if (source.GdCompatible)
        {
            source.Endpoint = Field("endpoint", T("source.field_endpoint"), source.Endpoint, OnlineSource.GdInternationalSite, true);
            ImGui.TextDisabled(T("source.gd_auto_hint"));
        }
        else
        {
            ImGui.TextWrapped(T("source.tpl_hint"));
            source.SearchUrl = Field("search_url", T("source.field_search_url"), source.SearchUrl, "https://example.com/search?q={query}&page={page}&limit={count}", true);
            source.AudioUrl = Field("audio_url", T("source.field_audio_url"), source.AudioUrl, T("source.field_audio_url_hint"), true);
            source.LyricsUrl = Field("lyrics_url", T("source.field_lyrics_url"), source.LyricsUrl, T("source.field_lyrics_url_hint"), true);
            ImGui.TextWrapped(T("source.path_hint"));
            source.ItemsPath = Field("items", T("source.field_items"), source.ItemsPath, T("source.field_items_hint"));
            source.IdPath = Field("id", T("source.field_id"), source.IdPath, "id");
            source.TitlePath = Field("title", T("source.field_title"), source.TitlePath, "title");
            source.ArtistPath = Field("artist", T("source.field_artist"), source.ArtistPath, "artists.0.name");
            source.AlbumPath = Field("album", T("source.field_album"), source.AlbumPath, "album.name");
            source.CoverPath = Field("cover", T("source.field_cover"), source.CoverPath, T("source.field_cover_hint"));
            source.DirectUrlPath = Field("direct_url", T("source.field_direct_url"), source.DirectUrlPath, T("source.field_direct_url_hint"));
            source.LyricIdPath = Field("lyric_id", T("source.field_lyric_id"), source.LyricIdPath, "lyricId");
            source.AudioPath = Field("audio_path", T("source.field_audio_path"), source.AudioPath, T("source.field_audio_path_hint"));
            source.LyricsPath = Field("lyrics_path", T("source.field_lyrics_path"), source.LyricsPath, T("source.field_lyrics_path_hint"));
        }

        if (!error.IsEmpty)
            ImGui.TextWrapped(error.Resolve());
        if (ImGui.Button($"{T("source.save_btn")}##save_src"))
            Save(source);
        var cancelLbl = T("common.cancel");
        ContinueRow(cancelLbl);
        if (ImGui.Button($"{cancelLbl}##cancel_src"))
            draft = null;
    }

    private string Field(string id, string label, string value, string hint, bool url = false)
    {
        var labelWidth = MathF.Max(ImGui.CalcTextSize(T("source.field_name")).X, ImGui.CalcTextSize(T("source.field_direct_url")).X)
            + ImGui.GetStyle().ItemSpacing.X + 4f * StudioStyle.G;
        var inline = ImGui.GetContentRegionAvail().X >= labelWidth + ImGui.GetFontSize() * 9;
        var inputX = ImGui.GetCursorPosX() + labelWidth;
        if (inline) ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        if (inline) ImGui.SameLine(inputX);
        ImGui.SetNextItemWidth(-1);
        var flags = url && !showUrls ? ImGuiInputTextFlags.Password : ImGuiInputTextFlags.None;
        if (ImGui.InputTextWithHint($"##{id}", hint, ref value, url ? 4096 : 256, flags))
            error = "";
        return value;
    }

    private void Save(OnlineSource source)
    {
        try { source.Validate(); }
        catch (Exception ex)
        {
            error = ex.Message.Contains("://") ? L("source.err_url") : LocalizedText.FromLiteral(ex.Message);
            return;
        }

        source.Name = source.Name.Trim();
        if (config.MusicSources.Prepend(OnlineSource.BuiltIn).Any(item => item.Id != source.Id &&
                string.Equals(item.Name, source.Name, StringComparison.OrdinalIgnoreCase)))
        {
            error = L("source.err_duplicate");
            return;
        }
        var index = config.MusicSources.FindIndex(item => item.Id == source.Id);
        if (index < 0)
            config.MusicSources.Add(source);
        else
            config.MusicSources[index] = source;
        draft = null;
        Commit();
    }

    private void Commit()
    {
        if (!config.MusicSources.Any(item => item.Enabled && item.Id == config.DefaultMusicSource))
            config.DefaultMusicSource = OnlineSource.BuiltIn.Id;
        changed();
    }
}

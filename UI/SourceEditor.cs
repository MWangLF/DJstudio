using Dalamud.Bindings.ImGui;
using DJstudio.Core.Sources;

namespace DJstudio.UI;

internal sealed class SourceEditor(Configuration config, Action changed)
{
    private OnlineSource? draft;
    private bool showUrls;
    private string error = "";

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
        if (ImGui.Button("新增音源"))
            Edit(new OnlineSource());
        ImGui.TextDisabled("停用或删除默认音源后，将切回内置 GD。");
        ImGui.Separator();
        DrawDefault(OnlineSource.BuiltIn);
        ContinueRow(OnlineSource.BuiltIn.Name);
        ImGui.TextUnformatted(OnlineSource.BuiltIn.Name);
        StudioStyle.Hint($"国际站  {OnlineSource.GdInternationalSite}\n开发者接口  {OnlineSource.GdDeveloperApi}");

        for (var i = 0; i < config.MusicSources.Count; i++)
        {
            var source = config.MusicSources[i];
            ImGui.PushID(source.Id);
            ImGui.Separator();
            ImGui.TextUnformatted($"{source.Name} · {(source.GdCompatible ? "GD" : "JSON GET")}");
            DrawDefault(source);
            ContinueRow("启用", toggle: true);
            var enabled = source.Enabled;
            if (ImGui.Checkbox("启用", ref enabled))
            {
                source.Enabled = enabled;
                Commit();
            }
            ContinueRow("编辑");
            if (ImGui.Button("编辑"))
                Edit(source with { });
            ContinueRow("删除");
            if (ImGui.Button("删除"))
                ImGui.OpenPopup("确认删除");
            if (ImGui.BeginPopup("确认删除"))
            {
                ImGui.PushTextWrapPos(ImGui.GetFontSize() * 20);
                ImGui.TextUnformatted($"删除音源「{source.Name}」？");
                ImGui.PopTextWrapPos();
                if (ImGui.Button("取消"))
                    ImGui.CloseCurrentPopup();
                ImGui.SameLine();
                if (ImGui.Button("确认删除"))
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
        if (ImGui.RadioButton("默认", selected) && !selected)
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
        if (ImGui.RadioButton("GD 兼容", source.GdCompatible))
            source.GdCompatible = true;
        ContinueRow("自定义 JSON GET", toggle: true);
        if (ImGui.RadioButton("自定义 JSON GET", !source.GdCompatible))
            source.GdCompatible = false;
        ContinueRow("显示地址", toggle: true);
        ImGui.Checkbox("显示地址", ref showUrls);
        ImGui.TextDisabled("请勿填写密钥或令牌。");

        source.Name = Field("音源名称", source.Name, "用于音源列表");
        source.Platform = Field("平台", source.Platform, "netease");
        if (source.GdCompatible)
        {
            source.Endpoint = Field("接口地址", source.Endpoint, OnlineSource.GdInternationalSite, true);
            ImGui.TextDisabled("填写 GD 国际站首页时，自动使用该站公布的开发者接口。");
        }
        else
        {
            ImGui.TextWrapped("地址模板支持 {query} {page} {count} {source} {id} {lyricId} {br}");
            source.SearchUrl = Field("搜索地址", source.SearchUrl, "https://example.com/search?q={query}&page={page}&limit={count}", true);
            source.AudioUrl = Field("音频地址", source.AudioUrl, "留空时使用搜索结果中的音频直链", true);
            source.LyricsUrl = Field("歌词地址", source.LyricsUrl, "可选，留空不请求歌词", true);
            ImGui.TextWrapped("路径用点分隔，数字表示数组索引。歌曲字段相对于每条搜索结果填写。");
            source.ItemsPath = Field("结果列表", source.ItemsPath, "如 data.items，根数组留空");
            source.IdPath = Field("歌曲 ID", source.IdPath, "id");
            source.TitlePath = Field("歌名", source.TitlePath, "title");
            source.ArtistPath = Field("歌手", source.ArtistPath, "artists.0.name");
            source.AlbumPath = Field("专辑", source.AlbumPath, "album.name");
            source.CoverPath = Field("封面直链", source.CoverPath, "可选，如 album.coverUrl");
            source.DirectUrlPath = Field("音频直链", source.DirectUrlPath, "搜索结果中的直链字段，如 url");
            source.LyricIdPath = Field("歌词 ID", source.LyricIdPath, "lyricId");
            source.AudioPath = Field("音频响应", source.AudioPath, "音频接口返回的直链路径，如 data.url");
            source.LyricsPath = Field("歌词响应", source.LyricsPath, "如 data.lyric，返回歌词原文时留空");
        }

        if (error.Length > 0)
            ImGui.TextWrapped(error);
        if (ImGui.Button("保存音源"))
            Save(source);
        ContinueRow("取消");
        if (ImGui.Button("取消"))
            draft = null;
    }

    private string Field(string label, string value, string hint, bool url = false)
    {
        var labelWidth = ImGui.CalcTextSize("音源名称").X + ImGui.GetStyle().ItemSpacing.X;
        var inline = ImGui.GetContentRegionAvail().X >= labelWidth + ImGui.GetFontSize() * 9;
        var inputX = ImGui.GetCursorPosX() + labelWidth;
        if (inline) ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        if (inline) ImGui.SameLine(inputX);
        ImGui.SetNextItemWidth(-1);
        var flags = url && !showUrls ? ImGuiInputTextFlags.Password : ImGuiInputTextFlags.None;
        if (ImGui.InputTextWithHint($"##{label}", hint, ref value, url ? 4096 : 256, flags))
            error = "";
        return value;
    }

    private void Save(OnlineSource source)
    {
        try { source.Validate(); }
        catch (Exception ex)
        {
            error = ex.Message.Contains("://") ? "请检查接口地址及模板参数。" : ex.Message;
            return;
        }

        source.Name = source.Name.Trim();
        if (config.MusicSources.Prepend(OnlineSource.BuiltIn).Any(item => item.Id != source.Id &&
                string.Equals(item.Name, source.Name, StringComparison.OrdinalIgnoreCase)))
        {
            error = "已有同名音源，请更换名称。";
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

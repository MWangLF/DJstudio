using System.Numerics;
using Dalamud.Bindings.ImGui;
using DJstudio.Core.Sources;

namespace DJstudio.UI;

internal sealed class OnlineSearch : IDisposable
{
    private static readonly string[] Platforms = ["netease", "joox", "bilibili"];
    private static readonly string[] PlatformNames = ["网易云音乐", "JOOX", "哔哩哔哩"];
    private static readonly int[] Bitrates = [128, 192, 320, 740, 999];
    private static readonly string[] Qualities = ["128 kbps", "192 kbps", "320 kbps", "16-bit 无损", "24-bit 无损"];
    private readonly Configuration config;
    private readonly TrackSources sources;
    private readonly MusicHttp http;
    private readonly Action save;
    private readonly CancellationToken lifetime;
    private OnlineSource[] options = [];
    private string[] names = [];
    private int sourceIndex;
    private int platformIndex;
    private int qualityIndex;
    private string query = "";
    private string submitted = "";
    private int page = 1;
    private string status = "";
    private Track? selected;
    private SearchPage? results;
    private CancellationTokenSource? cancellation;
    private Task<(SearchPage? Page, string Message)>? pending;

    public OnlineSearch(Configuration config, TrackSources sources, MusicHttp http, Action save, CancellationToken lifetime)
    {
        this.config = config;
        this.sources = sources;
        this.http = http;
        this.save = save;
        this.lifetime = lifetime;
        platformIndex = Math.Max(0, Array.IndexOf(Platforms, config.GdPlatform));
        qualityIndex = Math.Max(0, Array.IndexOf(Bitrates, config.OnlineBitrate));
        Refresh();
    }

    public void Refresh()
    {
        Reset();
        sources.ConfigureOnline(http, config.MusicSources);
        options = config.MusicSources.Where(x => x.Enabled).Prepend(OnlineSource.BuiltIn).ToArray();
        names = options.Select(x => x.Name).ToArray();
        sourceIndex = Math.Max(0, Array.FindIndex(options, x => x.Id == config.DefaultMusicSource));
    }

    public bool Draw(Action<Track?> drawActions, Action<Track?> select)
    {
        if (pending is { IsCompleted: true } task)
        {
            (results, status) = task.GetAwaiter().GetResult();
            pending = null;
            cancellation?.Dispose();
            cancellation = null;
        }
        ImGui.SetNextItemWidth(160);
        var changed = ImGui.Combo("##source", ref sourceIndex, names, names.Length);
        var option = options[sourceIndex];
        if (option.Id == OnlineSource.BuiltInId)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(135);
            if (ImGui.Combo("##platform", ref platformIndex, PlatformNames, PlatformNames.Length))
            {
                config.GdPlatform = Platforms[platformIndex];
                save();
                changed = true;
            }
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120);
        if (ImGui.Combo("##quality", ref qualityIndex, Qualities, Qualities.Length))
        {
            config.OnlineBitrate = Bitrates[qualityIndex];
            save();
            if (pending != null || (!option.GdCompatible && option.SearchUrl.Contains("{br}")))
                changed = true;
            else if (results != null)
            {
                Track Requality(Track t) => t with { Online = t.Online! with { Bitrate = Bitrates[qualityIndex] } };
                results = results with { Tracks = results.Tracks.Select(Requality).ToArray() };
                if (selected != null) select(selected = Requality(selected));
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("实际音质由音源决定。已入队的歌曲保留原音质选择。");
        ImGui.SameLine();
        var manage = ImGui.Button("管理音源");
        if (changed)
        {
            Reset();
            select(null);
        }
        if (option.Id == OnlineSource.BuiltInId)
            ImGui.TextDisabled("GD音乐台(music.gdstudio.xyz) · 仅供个人学习参考，禁止下载、传播或商用");
        else
            ImGui.TextDisabled("仅使用可信音源和已获授权的音乐。关键词将发送到所选音源。");

        var buttonRoom = ImGui.CalcTextSize("搜索取消").X + ImGui.GetFontSize() * 3;
        ImGui.SetNextItemWidth(Math.Max(100, ImGui.GetContentRegionAvail().X - buttonRoom));
        ImGui.InputTextWithHint("##onlineQuery", "搜索歌曲、歌手或专辑", ref query, 256);
        var enter = (ImGui.IsItemFocused() || ImGui.IsItemDeactivated()) && ImGui.IsKeyPressed(ImGuiKey.Enter, false);
        ImGui.SameLine();
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(query));
        if ((ImGui.Button("搜索") || enter) && !string.IsNullOrWhiteSpace(query))
        {
            select(null);
            Start(query.Trim(), 1);
        }
        ImGui.EndDisabled();
        if (pending != null)
        {
            ImGui.SameLine();
            if (ImGui.Button("取消"))
            {
                Reset();
                status = "已取消搜索";
            }
        }
        if (status.Length > 0) ImGui.TextWrapped(status);
        if (pending != null || results == null) return manage;

        ImGui.BeginDisabled(page == 1);
        if (ImGui.SmallButton("上一页"))
        {
            select(null);
            Start(submitted, page - 1);
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextUnformatted($"第 {page} 页");
        ImGui.SameLine();
        ImGui.BeginDisabled(results?.HasNext != true);
        if (ImGui.SmallButton("下一页"))
        {
            select(null);
            Start(submitted, page + 1);
        }
        ImGui.EndDisabled();
        if (results == null) return manage;
        ImGui.SameLine();
        ImGui.TextUnformatted($"{submitted} · 本页 {results.Tracks.Count} 首");
        if (results.Tracks.Count == 0) return manage;
        drawActions(selected);
        ImGui.Separator();
        if (ImGui.BeginChild("在线搜索结果", Vector2.Zero))
        {
            for (var i = 0; i < results.Tracks.Count; i++)
            {
                var song = results.Tracks[i];
                ImGui.PushID(i);
                var label = song.Detail.Length == 0 ? song.Title : $"{song.Title}   ·   {song.Detail}";
                if (ImGui.Selectable(label.Replace("##", "＃＃") + "###song", selected == song))
                    select(selected = song);
                if (ImGui.IsItemHovered())
                {
                    ImGui.BeginTooltip();
                    ImGui.TextUnformatted(song.Title);
                    ImGui.TextUnformatted(song.Detail);
                    ImGui.TextUnformatted($"{option.Name} · {song.Online?.Platform}");
                    ImGui.EndTooltip();
                }
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
        return manage;
    }

    private void Start(string keyword, int targetPage)
    {
        Reset();
        submitted = keyword;
        page = targetPage;
        var option = options[sourceIndex];
        var platform = option.Id == OnlineSource.BuiltInId ? Platforms[platformIndex] : option.Platform;
        var bitrate = Bitrates[qualityIndex];
        status = $"正在搜索第 {page} 页…";
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = cancellation.Token;
        pending = Task.Run(async () =>
        {
            try
            {
                var provider = sources.Online(option.Id);
                var data = await provider.SearchPageAsync(keyword, platform, bitrate, targetPage, token).ConfigureAwait(false);
                return (data, data.Tracks.Count == 0 ? "本页没有匹配的歌曲。" : "");
            }
            catch (OperationCanceledException) { return ((SearchPage?)null, "已取消搜索"); }
            catch (Exception ex) { return ((SearchPage?)null, $"搜索失败：{ex.Message}"); }
        });
    }

    private void Reset()
    {
        if (cancellation != null)
            _ = CancelAsync(cancellation);
        cancellation = null;
        pending = null;
        results = null;
        selected = null;
        status = "";
    }

    private static async Task CancelAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { }
        finally { source.Dispose(); }
    }

    public void Dispose() => Reset();
}

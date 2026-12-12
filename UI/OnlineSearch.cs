using System.Numerics;
using Dalamud.Bindings.ImGui;
using DJstudio.Core.Sources;

namespace DJstudio.UI;

internal sealed partial class OnlineSearch : IDisposable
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
    private bool resetScroll;
    private CancellationTokenSource? cancellation;
    private Task<(SearchPage? Page, string Message)>? pending;

    public OnlineSearch(Configuration config, TrackSources sources, MusicHttp http, Action save, Action<Track> enqueue, CancellationToken lifetime)
    {
        this.config = config;
        this.sources = sources;
        this.http = http;
        http.DirectNeteaseFallback = config.DirectNeteaseFallback;
        this.save = save;
        this.enqueue = enqueue;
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

        DrawCollectionHeader(select);
        if (showCollections)
        {
            DrawCollections(drawActions, select);
            return false;
        }
        var manage = DrawFilters(select);
        DrawQuery(select);
        if (results is { } data)
            DrawPagination(data, select);

        // Keep the shared action bar outside the scrolling list, including while a request is pending.
        var reserved = 2.8f * ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y;
        var height = Math.Max(1, ImGui.GetContentRegionAvail().Y - reserved);
        if (ImGui.BeginChild("##onlineResults", new Vector2(0, height)))
        {
            if (resetScroll)
            {
                ImGui.SetScrollY(0);
                resetScroll = false;
            }
            if (status.Length > 0)
                ImGui.TextWrapped(status);
            else if (results == null)
                ImGui.TextDisabled("输入关键词，按回车搜索。");
            else
                DrawTracks(results, select);
        }
        ImGui.EndChild();
        drawActions(selected);
        return manage;
    }

    private bool DrawFilters(Action<Track?> select)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var padding = ImGui.GetStyle().FramePadding.X * 2;
        var comboPadding = ImGui.GetFrameHeight() + padding;
        var platformWidth = ImGui.CalcTextSize(PlatformNames[0]).X + comboPadding;
        var qualityWidth = ImGui.CalcTextSize(Qualities[^1]).X + comboPadding;
        var manageWidth = ImGui.CalcTextSize("管理音源").X + padding;
        var builtIn = options[sourceIndex].Id == OnlineSource.BuiltInId;
        var sourceRoom = width - manageWidth - qualityWidth - 2 * gap - (builtIn ? platformWidth + gap : 0);
        var split = sourceRoom < ImGui.CalcTextSize(names[0]).X + comboPadding;
        var sourceWidth = split ? (builtIn ? (width - gap) / 2 : width) : sourceRoom;
        ImGui.SetNextItemWidth(Math.Max(1, sourceWidth));
        var changed = StudioStyle.Combo("##source", ref sourceIndex, names);
        var option = options[sourceIndex];
        if (ImGui.IsItemHovered())
            StudioStyle.Hint(option.Id == OnlineSource.BuiltInId ? option.Name : $"{option.Name} · {option.Platform}");
        if (builtIn && !changed)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(split ? -1 : platformWidth);
            if (StudioStyle.Combo("##platform", ref platformIndex, PlatformNames))
            {
                config.GdPlatform = Platforms[platformIndex];
                save();
                changed = true;
            }
        }
        if (!split) ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(1, ImGui.GetContentRegionAvail().X - manageWidth - gap));
        if (StudioStyle.Combo("##quality", ref qualityIndex, Qualities)) ChangeQuality(select);
        StudioStyle.Hint("实际音质由音源决定。已入队的歌曲保留原音质选择。");
        ImGui.SameLine();
        var manage = ImGui.Button("管理音源");
        if (changed)
        {
            Reset();
            select(null);
        }
        ImGui.PushTextWrapPos();
        if (option.Id == OnlineSource.BuiltInId)
        {
            ImGui.TextDisabled("GD音乐台(music.gdstudio.xyz) · 仅供个人学习参考，禁止下载、传播或商用");
            var fallback = sources.Online(option.Id).NeteaseFallbackActive;
            if (Platforms[platformIndex] == "netease" && (fallback || results?.UsedNeteaseFallback == true))
            {
                ImGui.TextColored(StudioStyle.Highlight, fallback ? "GD 国际版暂不可用，已切换至网易云备用线路。" : "当前结果来自网易云备用线路。");
                var direct = config.DirectNeteaseFallback;
                if (ImGui.Checkbox("备用线路不使用系统代理", ref direct))
                {
                    config.DirectNeteaseFallback = http.DirectNeteaseFallback = direct;
                    save();
                }
                StudioStyle.Hint("能搜到但不能播放时可尝试开启。只影响网易云备用线路，即时生效。直连时网易云能看到本机网络的出口 IP。");
            }
            else if (Platforms[platformIndex] == "netease")
                StudioStyle.Hint("GD 返回 HTTP 521～524 时，搜索关键词和歌曲编号将发送到网易云音乐公开接口。");
        }
        else
            ImGui.TextDisabled("仅使用可信音源和已获授权的音乐。关键词将发送到所选音源。");
        ImGui.PopTextWrapPos();
        return manage;
    }

    private void ChangeQuality(Action<Track?> select)
    {
        config.OnlineBitrate = Bitrates[qualityIndex];
        save();
        var option = options[sourceIndex];
        if (pending != null || (!option.GdCompatible && option.SearchUrl.Contains("{br}")))
        {
            Reset();
            if (!showCollections) select(null);
        }
        else if (results != null)
        {
            Track Requality(Track t) => t with { Online = t.Online! with { Bitrate = Bitrates[qualityIndex] } };
            results = results with { Tracks = results.Tracks.Select(Requality).ToArray() };
            if (selected != null)
            {
                selected = Requality(selected);
                if (!showCollections) select(selected);
            }
        }
    }

    private void DrawQuery(Action<Track?> select)
    {
        var searching = pending != null;
        var padding = ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetStyle().ItemSpacing.X;
        var buttonRoom = ImGui.CalcTextSize("搜索").X + padding;
        if (searching) buttonRoom += ImGui.CalcTextSize("取消").X + padding;
        ImGui.SetNextItemWidth(Math.Max(1, ImGui.GetContentRegionAvail().X - buttonRoom));
        ImGui.InputTextWithHint("##onlineQuery", "搜索歌曲、歌手或专辑", ref query, 256);
        var enter = (ImGui.IsItemFocused() || ImGui.IsItemDeactivated()) && ImGui.IsKeyPressed(ImGuiKey.Enter, false);
        var empty = string.IsNullOrWhiteSpace(query);
        ImGui.SameLine();
        ImGui.BeginDisabled(empty);
        if ((StudioStyle.Primary("搜索") || enter) && !empty)
        {
            select(null);
            Start(query.Trim(), 1);
        }
        ImGui.EndDisabled();
        if (!searching) return;
        ImGui.SameLine();
        if (ImGui.Button("取消"))
        {
            Reset();
            status = "已取消搜索";
        }
    }

    private void DrawPagination(SearchPage data, Action<Track?> select)
    {
        ImGui.BeginDisabled(page == 1);
        var previous = ImGui.SmallButton("上一页");
        ImGui.EndDisabled();
        ImGui.SameLine();
        var summary = $"第 {page} 页 · {data.Tracks.Count} 首";
        var nextWidth = ImGui.CalcTextSize("下一页").X + 2 * ImGui.GetStyle().FramePadding.X + ImGui.GetStyle().ItemSpacing.X;
        if (ImGui.CalcTextSize(summary).X + nextWidth > ImGui.GetContentRegionAvail().X)
            summary = page.ToString();
        ImGui.TextUnformatted(summary);
        ImGui.SameLine();
        ImGui.BeginDisabled(!data.HasNext);
        var next = ImGui.SmallButton("下一页");
        ImGui.EndDisabled();
        if (previous || next)
        {
            select(null);
            Start(submitted, page + (previous ? -1 : 1));
        }
        else
        {
            ImGui.SameLine();
            var width = Math.Max(0, ImGui.GetContentRegionAvail().X);
            var height = ImGui.GetTextLineHeight();
            StudioStyle.Label(ImGui.GetCursorScreenPos() + new Vector2(0, height / 2), width, submitted, StudioStyle.Muted);
            ImGui.Dummy(new Vector2(width, height));
            StudioStyle.Hint(submitted);
        }
    }

    private void DrawTracks(SearchPage data, Action<Track?> select)
    {
        for (var i = 0; i < data.Tracks.Count; i++)
        {
            var song = data.Tracks[i];
            StudioWindow.TrackRow(song, i + 1, selected == song, false, () => select(selected = song));
            if (ImGui.IsItemHovered())
                StudioStyle.Hint($"{options[sourceIndex].Name} · {song.Online?.Platform}");
        }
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
        resetScroll = true;
        selected = null;
        status = "";
    }

    private static async Task CancelAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { }
        finally { source.Dispose(); }
    }

    public void Dispose()
    {
        CancelCollection();
        Reset();
    }
}

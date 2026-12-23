using System.Numerics;
using Dalamud.Bindings.ImGui;
using DJstudio.Core;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;

namespace DJstudio.UI;

internal sealed partial class OnlineSearch : IDisposable
{
    private static readonly string[] Platforms = ["netease", "joox", "bilibili"];
    private static string[] PlatformNames() => [T("online.plat_netease"), T("online.plat_joox"), T("online.plat_bilibili")];
    private static readonly int[] Bitrates = [128, 192, 320, 740, 999];
    private static string[] Qualities() => ["128 kbps", "192 kbps", "320 kbps", T("online.q_lossless16"), T("online.q_lossless24")];
    private readonly Configuration config;
    private readonly TrackSources sources;
    private readonly MusicHttp http;
    private readonly Action save;
    private readonly CancellationToken lifetime;
    private OnlineSource[] options = [];
    private string[] names = [];
    private string namesLang = "";
    private int sourceIndex;
    private int platformIndex;
    private int qualityIndex;
    private string query = "";
    private string submitted = "";
    private int page = 1;
    private LocalizedText status;
    private Track? selected;
    private SearchPage? results;
    private bool resetScroll;
    private float resultsScrollY;
    private CancellationTokenSource? cancellation;
    private Task<(SearchPage? Page, LocalizedText Message)>? pending;

    public OnlineSearch(Configuration config, TrackSources sources, MusicHttp http, Action save, Func<Track, bool> enqueue, CancellationToken lifetime)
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
        RefreshLocalizedNames();
        sourceIndex = Math.Max(0, Array.FindIndex(options, x => x.Id == config.DefaultMusicSource));
    }

    public void RefreshLocalizedNames()
    {
        for (var i = 0; i < options.Length; i++)
            if (options[i].Id == OnlineSource.BuiltInId)
                options[i] = OnlineSource.BuiltIn;
        names = options.Select(x => x.Name).ToArray();
        namesLang = CurrentLanguage;
    }

    public bool Draw(Action<Track, int, bool, Action> drawRow, Action<Track?> select, bool morphPreview = false)
    {
        if (namesLang != CurrentLanguage) RefreshLocalizedNames();
        if (!morphPreview && pending is { IsCompleted: true } task)
        {
            (results, status) = task.GetAwaiter().GetResult();
            pending = null;
            cancellation?.Dispose();
            cancellation = null;
        }

        DrawCollectionHeader(select);
        if (showCollections)
        {
            DrawCollections(drawRow, select, morphPreview);
            return false;
        }
        var manage = DrawFilters(select);
        DrawQuery(select);
        if (results is { } data)
            DrawPagination(data, select);

        var childFlags = morphPreview ? ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav : ImGuiWindowFlags.None;
        if (ImGui.BeginChild("##onlineResults", Vector2.Zero, false, childFlags))
        {
            if (morphPreview)
                ImGui.SetScrollY(resultsScrollY);
            else if (resetScroll)
            {
                ImGui.SetScrollY(0);
                resetScroll = false;
            }
            if (!status.IsEmpty)
                ImGui.TextWrapped(status.Resolve());
            else if (results == null)
                ImGui.TextDisabled(T("online.empty_prompt"));
            else
            {
                for (var i = 0; i < results.Tracks.Count; i++)
                {
                    var song = results.Tracks[i];
                    drawRow(song, i + 1, selected == song, () => select(selected = song));
                }
            }
            if (!morphPreview) resultsScrollY = ImGui.GetScrollY();
        }
        ImGui.EndChild();
        return !morphPreview && manage;
    }

    private bool DrawFilters(Action<Track?> select)
    {
        var platformNames = PlatformNames();
        var qualities = Qualities();
        var manageLbl = T("online.manage_sources");
        var width = ImGui.GetContentRegionAvail().X;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var padding = ImGui.GetStyle().FramePadding.X * 2;
        var comboPadding = ImGui.GetFrameHeight() + padding;
        var platformWidth = platformNames.Max(p => ImGui.CalcTextSize(p).X) + comboPadding;
        var qualityWidth = qualities.Max(q => ImGui.CalcTextSize(q).X) + comboPadding;
        var manageWidth = ImGui.CalcTextSize(manageLbl).X + padding;
        var builtIn = options[sourceIndex].Id == OnlineSource.BuiltInId;
        var sourceRoom = width - manageWidth - qualityWidth - 2 * gap - (builtIn ? platformWidth + gap : 0);
        var split = sourceRoom < ImGui.CalcTextSize(names[0]).X + comboPadding;
        var sourceWidth = split ? (builtIn ? (width - gap) / 2 : width) : sourceRoom;
        var changed = StudioStyle.Combo("##source", ref sourceIndex, names, MathF.Max(1f, sourceWidth));
        var option = options[sourceIndex];
        if (ImGui.IsItemHovered())
            StudioStyle.Hint(option.Id == OnlineSource.BuiltInId ? option.Name : $"{option.Name} · {option.Platform}");
        if (builtIn && !changed)
        {
            ImGui.SameLine();
            var platWidth = split ? MathF.Max(1f, ImGui.GetContentRegionAvail().X) : platformWidth;
            if (StudioStyle.Combo("##platform", ref platformIndex, platformNames, platWidth))
            {
                config.GdPlatform = Platforms[platformIndex];
                save();
                changed = true;
            }
        }
        if (!split) ImGui.SameLine();
        if (StudioStyle.Combo("##quality", ref qualityIndex, qualities, MathF.Max(1f, ImGui.GetContentRegionAvail().X - manageWidth - gap))) ChangeQuality(select);
        StudioStyle.Hint(T("online.quality_hint"));
        ImGui.SameLine();
        var manage = ImGui.Button($"{manageLbl}##manage_sources");
        if (changed)
        {
            Reset();
            select(null);
        }
        ImGui.PushTextWrapPos();
        if (option.Id == OnlineSource.BuiltInId)
        {
            ImGui.TextDisabled(T("online.gd_terms"));
            var fallback = sources.Online(option.Id).NeteaseFallbackActive;
            if (Platforms[platformIndex] == "netease" && (fallback || results?.UsedNeteaseFallback == true))
            {
                ImGui.TextColored(StudioStyle.Highlight, T(fallback ? "online.fallback_active" : "online.fallback_result"));
                var direct = config.DirectNeteaseFallback;
                if (ImGui.Checkbox($"{T("online.direct_fallback")}##direct_fallback", ref direct))
                {
                    config.DirectNeteaseFallback = http.DirectNeteaseFallback = direct;
                    save();
                }
                StudioStyle.Hint(T("online.direct_fallback_hint"));
            }
            else if (Platforms[platformIndex] == "netease")
                StudioStyle.Hint(T("online.fallback_hint"));
        }
        else
            ImGui.TextDisabled(T("online.custom_terms"));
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
        var searchLbl = T("common.search");
        var cancelLbl = T("common.cancel");
        var padding = ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetStyle().ItemSpacing.X;
        var buttonRoom = ImGui.CalcTextSize(searchLbl).X + padding;
        if (searching) buttonRoom += ImGui.CalcTextSize(cancelLbl).X + padding;
        ImGui.SetNextItemWidth(Math.Max(1, ImGui.GetContentRegionAvail().X - buttonRoom));
        ImGui.InputTextWithHint("##onlineQuery", T("online.query_hint"), ref query, 256);
        var enter = (ImGui.IsItemFocused() || ImGui.IsItemDeactivated()) && ImGui.IsKeyPressed(ImGuiKey.Enter, false);
        var empty = string.IsNullOrWhiteSpace(query);
        ImGui.SameLine();
        ImGui.BeginDisabled(empty);
        if ((StudioStyle.Primary($"{searchLbl}##online_search_btn") || enter) && !empty)
        {
            select(null);
            Start(query.Trim(), 1);
        }
        ImGui.EndDisabled();
        if (!searching) return;
        ImGui.SameLine();
        if (ImGui.Button($"{cancelLbl}##online_cancel_btn"))
        {
            Reset();
            status = L("online.search_cancelled");
        }
    }

    private void DrawPagination(SearchPage data, Action<Track?> select)
    {
        ImGui.BeginDisabled(page == 1);
        var previous = ImGui.SmallButton($"{T("common.prev_page")}##online_prev");
        ImGui.EndDisabled();
        ImGui.SameLine();
        var summary = T("common.page_summary", page, data.Tracks.Count);
        var nextLbl = T("common.next_page");
        var nextWidth = ImGui.CalcTextSize(nextLbl).X + 2 * ImGui.GetStyle().FramePadding.X + ImGui.GetStyle().ItemSpacing.X;
        if (ImGui.CalcTextSize(summary).X + nextWidth > ImGui.GetContentRegionAvail().X)
            summary = page.ToString();
        ImGui.TextUnformatted(summary);
        ImGui.SameLine();
        ImGui.BeginDisabled(!data.HasNext);
        var next = ImGui.SmallButton($"{nextLbl}##online_next");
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

    private void Start(string keyword, int targetPage)
    {
        Reset();
        submitted = keyword;
        page = targetPage;
        var option = options[sourceIndex];
        var platform = option.Id == OnlineSource.BuiltInId ? Platforms[platformIndex] : option.Platform;
        var bitrate = Bitrates[qualityIndex];
        status = L("online.searching_page", page);
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = cancellation.Token;
        pending = Task.Run(async () =>
        {
            try
            {
                var provider = sources.Online(option.Id);
                var data = await provider.SearchPageAsync(keyword, platform, bitrate, targetPage, token).ConfigureAwait(false);
                return (data, data.Tracks.Count == 0 ? L("online.no_results") : LocalizedText.Empty);
            }
            catch (OperationCanceledException) { return ((SearchPage?)null, L("online.search_cancelled")); }
            catch (Exception ex) { return ((SearchPage?)null, L("online.search_failed", ex.Message)); }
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

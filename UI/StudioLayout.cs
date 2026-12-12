using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private enum Page { Local, Online, Recent, Actions, Lyrics, Settings }
    private static readonly (string Name, FontAwesomeIcon Icon)[] Pages =
    [
        ("本地曲库", FontAwesomeIcon.Music), ("联网搜歌", FontAwesomeIcon.Search),
        ("最近缓存", FontAwesomeIcon.History), ("动作替换", FontAwesomeIcon.Running),
        ("歌词称号", FontAwesomeIcon.CommentDots), ("设置", FontAwesomeIcon.SlidersH),
    ];
    private Page currentPage;
    private Page lastLibrary;
    private Track? recentSelection;
    private PlaybackSnapshot state = null!;

    public override void Draw()
    {
        state = playback.Snapshot();
        var size = ImGui.GetContentRegionAvail();
        var start = ImGui.GetCursorScreenPos();
        // Count each gap once, including the outer margins. Snap before positioning child windows.
        var gap = MathF.Round(6 * G);
        var playerY = size.Y - MathF.Round(88 * G);
        var panelHeight = playerY - gap;
        var available = size.X - 4 * gap;
        var nav = MathF.Round(138 * G);
        var queue = MathF.Round(Math.Clamp(available * .25f, 192 * G, 272 * G));
        var center = available - nav - queue;
        DrawPanel(start + new Vector2(gap, playerY + gap), start + size - new Vector2(gap), Card);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 12) * G);
        bool BeginPanel(string id, float x, float width, Vector4 color)
        {
            ImGui.SetCursorScreenPos(start + new Vector2(x, gap));
            ImGui.PushStyleColor(ImGuiCol.ChildBg, color);
            var visible = ImGui.BeginChild(id, new Vector2(width, panelHeight), true);
            ImGui.PopStyleColor();
            return visible;
        }
        if (BeginPanel("导航", gap, nav, Panel)) DrawNavigation();
        ImGui.EndChild();
        if (BeginPanel(Pages[(int)currentPage].Name, nav + 2 * gap, center, Card))
        {
            if (currentPage <= Page.Recent) lastLibrary = currentPage;
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(Pages[(int)currentPage].Name);
            switch (currentPage)
            {
                case Page.Local: DrawLibrary(); break;
                case Page.Online:
                    if (online.Draw(DrawTrackActions, track =>
                    {
                        if (track != null || selected?.Online != null) selected = track;
                        actionTrack = null;
                    }))
                    {
                        showSourceEditor = true;
                        currentPage = Page.Settings;
                    }
                    break;
                case Page.Recent: DrawRecent(); break;
                case Page.Actions: DrawActions(); break;
                case Page.Lyrics: DrawLyrics(); break;
                case Page.Settings: DrawSettings(); break;
            }
        }
        ImGui.EndChild();
        if (BeginPanel("队列", size.X - gap - queue, queue, Panel)) DrawQueue();
        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.SetCursorScreenPos(start + new Vector2(0, playerY));
        DrawPlayer(state, false);
    }

    private void DrawNavigation()
    {
        var pos = ImGui.GetCursorScreenPos();
        Bars(pos + new Vector2(17, 16) * G);
        Label(pos + new Vector2(38, 16) * G, 84 * G, "DJstudio", Ink);
        ImGui.Dummy(new Vector2(0, 48 * G));
        ImGui.TextDisabled("  音乐");
        Nav(Page.Local);
        Nav(Page.Online);
        Nav(Page.Recent);
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextDisabled("  角色");
        Nav(Page.Actions);
        Nav(Page.Lyrics);
        ImGui.SetCursorPosY(Math.Max(ImGui.GetCursorPosY(), ImGui.GetWindowHeight() - 54 * G));
        Nav(Page.Settings);
    }

    private void Nav(Page target)
    {
        var (text, icon) = Pages[(int)target];
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, 36 * G);
        if (ImGui.InvisibleButton(text, size)) currentPage = target;
        var active = target == currentPage;
        var hovered = ImGui.IsItemHovered();
        if (active || hovered)
        {
            var fill = ImGui.IsItemActive() ? AccentActive : active ? (hovered ? AccentHover : Accent) : Hover;
            ImGui.GetWindowDrawList().AddRectFilled(pos, pos + size, ImGui.GetColorU32(fill), CardRadius);
        }
        var color = active || hovered ? Ink : Muted;
        Icon(icon, pos + new Vector2(18, 18) * G, color);
        Label(pos + new Vector2(37, 18) * G, size.X - 37 * G, text, color);
    }

    private void DrawQueue()
    {
        var width = ImGui.GetContentRegionAvail().X;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"待播队列  {state.Upcoming.Length}");
        ImGui.SameLine(width - 52 * G);
        if (IconButton("迷你模式", FontAwesomeIcon.Compress, "切换到迷你播放器"))
        {
            IsOpen = false;
            Mini.IsOpen = true;
        }
        ImGui.SameLine(0, 1);
        if (IconButton("关闭", FontAwesomeIcon.Times, "关闭 DJstudio")) IsOpen = false;
        ImGui.Separator();
        var h = Math.Max(95 * G, ImGui.GetContentRegionAvail().Y - 162 * G);
        if (ImGui.BeginChild("待播", new Vector2(0, h)))
        {
            if (state.Upcoming.Length == 0)
            {
                ImGui.Spacing();
                ImGui.TextDisabled("暂无待播歌曲");
                ImGui.TextWrapped("选中曲目后点「加入队列」。");
            }
            // Large imported playlists may contain thousands of tracks. Submit only visible rows.
            var spacing = ImGui.GetStyle().ItemSpacing.Y;
            var stride = MathF.Floor(51 * G + spacing);
            var first = Math.Clamp((int)(ImGui.GetScrollY() / stride) - 1, 0, state.Upcoming.Length);
            var end = Math.Min(state.Upcoming.Length, first + (int)MathF.Ceiling(h / stride) + 3);
            if (first > 0) ImGui.Dummy(new Vector2(0, first * stride - spacing));
            for (var i = first; i < end; i++)
            {
                var item = state.Upcoming[i];
                var track = item.Track;
                var p = ImGui.GetCursorScreenPos();
                var w = ImGui.GetContentRegionAvail().X;
                ImGui.PushID(item.Id.ToString());
                if (ImGui.InvisibleButton("排序", new Vector2(w, 51 * G))) ImGui.OpenPopup("队列操作");
                if (ImGui.IsItemHovered()) ImGui.GetWindowDrawList().AddRectFilled(p, p + new Vector2(w, 51 * G), ImGui.GetColorU32(Raised), 5 * G);
                var numberWidth = (i < 99 ? 32 : i < 999 ? 38 : 48) * G;
                Label(p + new Vector2(1, 25) * G, numberWidth - 3 * G, $"{i + 1:00}", Muted);
                Label(p + new Vector2(numberWidth, 15 * G), w - numberWidth - 26 * G, SongName(track), Ink);
                Label(p + new Vector2(numberWidth, 37 * G), w - numberWidth - 26 * G, track.Online?.Platform ?? "本地曲库", Muted);
                Icon(FontAwesomeIcon.EllipsisH, p + new Vector2(w - 12 * G, 25 * G), Muted);
                Hint(track.Title + "\n点击排序或移除");
                if (ImGui.BeginPopup("队列操作"))
                {
                    if (ImGui.MenuItem("上移", "", false, i > 0)) playback.Move(item.Id, -1);
                    if (ImGui.MenuItem("下移", "", false, i + 1 < state.Upcoming.Length)) playback.Move(item.Id, 1);
                    if (ImGui.MenuItem("移除")) playback.Remove(item.Id);
                    ImGui.EndPopup();
                }
                ImGui.PopID();
            }
            if (end < state.Upcoming.Length) ImGui.Dummy(new Vector2(0, (state.Upcoming.Length - end) * stride - spacing));
        }
        ImGui.EndChild();
        ImGui.Separator();
        var row = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("打开歌词称号", new Vector2(width, 28 * G))) currentPage = Page.Lyrics;
        Icon(FontAwesomeIcon.CommentDots, row + new Vector2(10, 14) * G, Muted);
        Label(row + new Vector2(30, 14) * G, width - 52 * G, "歌词称号", ImGui.IsItemHovered() ? Highlight : Ink);
        Icon(FontAwesomeIcon.ChevronRight, row + new Vector2(width - 10 * G, 14 * G), Muted);
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Highlight, config.HonorificEnabled ? titles.Preview ?? "等待播放音乐" : "未启用称号联动");
        ImGui.TextDisabled(titles.Connection);
        if (titles.Superseded && ImGui.SmallButton("恢复称号同步")) titles.ResumeSync();
        if (state.Error is { Length: > 0 } error) ImGui.TextColored(Warning, error);
        else if (state.Status is { Length: > 0 } status) ImGui.TextDisabled(status);
        else if (queueStatus.Length > 0) ImGui.TextDisabled(queueStatus);
        ImGui.PopTextWrapPos();
    }

    private static (string Title, string Artist) SongInfo(Track track)
    {
        if (track.Online != null) return (track.Title, track.Detail);
        var split = track.Title.IndexOf(" - ", StringComparison.Ordinal);
        return split > 0 && split + 3 < track.Title.Length
            ? (track.Title[(split + 3)..], track.Title[..split]) : (track.Title, "");
    }

    private static string SongName(Track track) => SongInfo(track).Title;

    internal static void TrackRow(Track track, int number, bool selected, bool playing, Action choose)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(width, 33 * G);
        ImGui.PushID(number);
        if (ImGui.InvisibleButton("曲目", size)) choose();
        ImGui.PopID();
        if (!ImGui.IsItemVisible()) return;
        var draw = ImGui.GetWindowDrawList();
        if (selected || ImGui.IsItemHovered()) draw.AddRectFilled(pos, pos + size, ImGui.GetColorU32(selected ? Tint : Raised), 5 * G);
        if (selected) draw.AddRectFilled(pos + new Vector2(0, 5 * G), pos + new Vector2(3, 28) * G, ImGui.GetColorU32(Accent), G);
        var start = pos + new Vector2(0, size.Y / 2);
        if (playing) Bars(start + new Vector2(20 * G, 0), .72f);
        else Label(start + new Vector2(9 * G, 0), 47 * G, $"{number:00}", selected ? Highlight : Muted);
        var offset = (number < 1000 ? 42 : 60) * G;
        var (name, detail) = SongInfo(track);
        var format = track.Online == null ? Path.GetExtension(track.Id).TrimStart('.').ToUpperInvariant() : "";
        var available = width - offset - (format.Length > 0 ? 60 : 5) * G;
        var titleWidth = detail.Length == 0 ? available : available * .55f;
        Label(start + new Vector2(offset, 0), titleWidth, name, playing ? Highlight : Ink);
        Label(start + new Vector2(offset + titleWidth + 8 * G, 0), available - titleWidth - 8 * G, detail, Muted);
        if (format.Length > 0) Label(start + new Vector2(width - 50 * G, 0), 50 * G, format, Muted);
        Hint(track.Online == null ? track.Id : track.Title + "\n" + track.Detail);
    }

    private void DrawLibrary()
    {
        ImGui.SameLine();
        ImGui.TextDisabled($"{tracks.Count} 首");
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowWidth() - ImGui.CalcTextSize("导入文件扫描文件夹").X - 56 * G));
        ImGui.BeginDisabled(import != null);
        if (ImGui.Button("导入文件")) dialogs.OpenFileDialog("选择本地音频", FileFilter, (ok, path) => { if (ok) ImportFile(path); });
        ImGui.SameLine();
        if (ImGui.Button("扫描文件夹")) dialogs.OpenFolderDialog("选择曲库目录", (ok, path) => { if (ok) ImportFolder(path); });
        ImGui.EndDisabled();
        ImGui.Spacing();
        DrawFolderFilter();
        if (libraryStatus.Length > 0) ImGui.TextWrapped(libraryStatus);
        if (tracks.Count == 0)
        {
            DrawEmptyFolder();
            return;
        }
        var pages = (tracks.Count + PageSize - 1) / PageSize;
        if (pages > 1)
        {
            if (ImGui.SmallButton("上一页") && page > 0) page--;
            ImGui.SameLine();
            ImGui.TextDisabled($"{page + 1} / {pages}");
            ImGui.SameLine();
            if (ImGui.SmallButton("下一页") && page + 1 < pages) page++;
        }
        var origin = ImGui.GetCursorScreenPos();
        var w = ImGui.GetContentRegionAvail().X;
        Label(origin + new Vector2(12, 17) * G, 24 * G, "#", Muted);
        Label(origin + new Vector2(42, 17) * G, 68 * G, "曲名", Muted);
        Label(origin + new Vector2(w * .55f - 6 * G, 17 * G), 68 * G, "歌手", Muted);
        Label(origin + new Vector2(w - 55 * G, 17 * G), 55 * G, "格式", Muted);
        ImGui.Dummy(new Vector2(0, 28 * G));
        ImGui.Separator();
        if (ImGui.BeginChild($"本地列表{page}", new Vector2(0, -2.35f * ImGui.GetFrameHeightWithSpacing())))
        {
            if (resetLibraryScroll)
            {
                ImGui.SetScrollY(0);
                resetLibraryScroll = false;
            }
            for (var i = page * PageSize; i < Math.Min(tracks.Count, (page + 1) * PageSize); i++)
            {
                var track = tracks[i];
                TrackRow(track, i + 1, track == localSelection, track == (music.Current?.Track ?? state.Current), () =>
                {
                    localSelection = selected = track;
                    actionTrack = null;
                });
                if (revealSelection && localSelection == track)
                {
                    ImGui.SetScrollHereY(.5f);
                    revealSelection = false;
                }
            }
        }
        ImGui.EndChild();
        DrawTrackActions(localSelection);
    }

    private void DrawRecent()
    {
        ImGui.SameLine();
        if (ImGui.Button("缓存与下载设置")) { showCache = true; currentPage = Page.Settings; }
        var recent = cache.Recent;
        ImGui.TextWrapped($"{cache.Status} · {recent.Count} / {config.MusicCacheLimit} 首");
        if (recentSelection != null && !recent.Any(c => c.Track == recentSelection)) recentSelection = null;
        if (ImGui.BeginChild("最近列表", new Vector2(0, -2.35f * ImGui.GetFrameHeightWithSpacing())))
        {
            for (int i = 0; i < recent.Count; i++)
            {
                var entry = recent[i];
                var track = entry.Track;
                var words = config.LyricFiles.ContainsKey(track.LyricKey) ? "已绑定歌词" : entry.HasLyrics ? "有歌词" : "仅音频";
                TrackRow(track with { Detail = $"{words} · {track.Online?.Platform}" }, i + 1, recentSelection == track,
                    track.LyricKey == state.Current?.LyricKey, () => { selected = recentSelection = track; actionTrack = null; });
            }
        }
        ImGui.EndChild();
        DrawTrackActions(recentSelection);
    }

    private void DrawTrackActions(Track? choice)
    {
        ImGui.Separator();
        ImGui.BeginDisabled(choice == null);
        if (Primary(state.Mode == PlaybackMode.Anchored ? "替换并触发" : "播放") && choice != null)
        {
            actionTrack = null;
            playback.PlayNow(choice);
        }
        ImGui.SameLine();
        if (ImGui.Button("加入队列") && choice != null) playback.Enqueue(choice);
        ImGui.SameLine();
        if (ImGui.Button("用于动作") && choice != null)
        {
            actionTrack = selected = choice;
            currentPage = Page.Actions;
        }
        ImGui.SameLine();
        if (ImGui.Button("绑定歌词") && choice != null)
        {
            dialogs.OpenFileDialog("选择同步歌词", ".lrc", (ok, path) =>
            {
                if (!ok || !path.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase)) return;
                config.LyricFiles[choice.LyricKey] = path;
                cache.SetManualLyrics(config.LyricFiles.Keys);
                titles.Reload();
                Save();
            });
        }
        ImGui.EndDisabled();
        if (currentPage is Page.Online or Page.Recent && DrawDownload(choice)) return;
        if (choice != null && config.LyricFiles.TryGetValue(choice.LyricKey, out var file))
        {
            if (ImGui.SmallButton("解除绑定"))
            {
                config.LyricFiles.Remove(choice.LyricKey);
                cache.SetManualLyrics(config.LyricFiles.Keys);
                titles.Reload();
                Save();
            }
            ImGui.SameLine();
            ImGui.TextDisabled(Path.GetFileName(file));
            Hint(file);
        }
        else
        {
            var p = ImGui.GetCursorScreenPos();
            Label(p + new Vector2(0, 11 * G), ImGui.GetContentRegionAvail().X, choice == null ? "请选择曲目" : $"已选 · {choice.Title}", Muted);
            ImGui.Dummy(new Vector2(0, 20 * G));
        }
    }
}

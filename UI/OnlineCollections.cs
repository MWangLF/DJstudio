using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using DJstudio.Core.Sources;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class OnlineSearch
{
    private const int ListPageSize = 50;
    private static readonly string[] CollectionTypes = ["专辑", "歌单"];
    private readonly Func<Track, bool> enqueue;
    private bool showCollections;
    private int kind = (int)NeteaseKind.Playlist;
    private string address = "";
    private string listStatus = "";
    private int listPage;
    private int chosenRow = -1;
    private NeteaseCollection? collection;
    private CancellationTokenSource? listCancellation;
    private Task<(NeteaseCollection? Result, string Error)>? listJob;
    private bool resetListScroll;
    private float listsScrollY;
    private float collectionScrollY;

    private void DrawCollectionHeader(Action<Track?> select)
    {
        ImGui.SameLine();
        if (!showCollections)
        {
            if (ImGui.Button("导入专辑 / 歌单"))
            {
                showCollections = true;
                collection = null;
                chosenRow = -1;
                listStatus = "";
                select(null);
            }
            Hint("导入网易云音乐公开专辑、歌单，或打开已保存的列表。");
        }
        else
        {
            if (ImGui.Button("返回搜歌"))
            {
                CancelCollection();
                showCollections = false;
                select(selected);
            }
            if (showCollections)
            {
                ImGui.SameLine();
                ImGui.TextDisabled("网易云音乐");
            }
        }
    }

    // Complete an import even if the user opened another page or the mini player.
    public void PollCollection()
    {
        if (listJob is not { IsCompleted: true } done) return;
        listJob = null;
        listCancellation?.Dispose();
        listCancellation = null;
        var (result, error) = done.GetAwaiter().GetResult();
        listStatus = error;
        if (result == null) return;
        collection = result;
        address = "";
        chosenRow = -1;
        listPage = 0;
        resetListScroll = true;
        var saved = new SavedNeteaseList(result.Kind, result.Id, result.Name);
        var existing = config.NeteaseLists.FindIndex(item => item.Kind == saved.Kind && item.Id == saved.Id);
        if (existing >= 0 && config.NeteaseLists[existing] == saved) return;
        if (existing < 0) config.NeteaseLists.Insert(0, saved);
        else config.NeteaseLists[existing] = saved;
        save();
    }

    private void DrawCollections(Action<Track, int, bool, Action> drawRow, Action<Track?> select, bool morphPreview)
    {
        ImGui.Separator();
        if (listJob != null)
        {
            if (ImGui.Button("取消导入")) CancelCollection();
            ImGui.SameLine();
            ImGui.TextDisabled("正在读取网易云公开曲目…");
            return;
        }
        if (collection == null) DrawCollectionLibrary(morphPreview);
        else DrawCollectionTracks(collection, drawRow, select, morphPreview);
    }

    private void DrawCollectionLibrary(bool morphPreview)
    {
        Combo("##列表类型", ref kind, CollectionTypes, 87 * G);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize("导入").X - 2 * ImGui.GetStyle().FramePadding.X - ImGui.GetStyle().ItemSpacing.X);
        ImGui.InputTextWithHint("##网易云分享", "完整链接、分享文本或数字 ID", ref address, 4096);
        var enter = !morphPreview && (ImGui.IsItemFocused() || ImGui.IsItemDeactivated()) && ImGui.IsKeyPressed(ImGuiKey.Enter, false);
        ImGui.SameLine();
        var empty = string.IsNullOrWhiteSpace(address);
        ImGui.BeginDisabled(empty);
        if ((Primary("导入") || enter) && !empty) LoadCollection((NeteaseKind)kind, address);
        ImGui.EndDisabled();
        ImGui.PushTextWrapPos(0);
        ImGui.TextDisabled("链接自动识别类型。只保存公开列表的名称和编号，重新打开时更新曲目，不自动下载或播放。");
        if (listStatus.Length > 0) ImGui.TextColored(Warning, listStatus);
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        ImGui.TextUnformatted($"已导入  {config.NeteaseLists.Count}");
        ImGui.Separator();
        var childFlags = morphPreview ? ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav : ImGuiWindowFlags.None;
        if (ImGui.BeginChild("已导入列表", Vector2.Zero, false, childFlags))
        {
            if (morphPreview) ImGui.SetScrollY(listsScrollY);
            for (var i = 0; i < config.NeteaseLists.Count; i++)
            {
                var entry = config.NeteaseLists[i];
                var p = ImGui.GetCursorScreenPos();
                var width = Math.Max(1, ImGui.GetContentRegionAvail().X - 42 * G);
                var size = new Vector2(width, 34 * G);
                ImGui.PushID(i);
                if (ImGui.InvisibleButton("打开列表", size)) LoadCollection(entry.Kind, entry.Id);
                if (!morphPreview && ImGui.IsItemHovered()) ImGui.GetWindowDrawList().AddRectFilled(p, p + size, ImGui.GetColorU32(Raised), CardRadius);
                Label(p + new Vector2(6, 17) * G, 38 * G, entry.Kind == NeteaseKind.Album ? "专辑" : "歌单", Highlight);
                Label(p + new Vector2(53, 17) * G, width - 56 * G, entry.Name, Ink);
                if (!morphPreview) Hint($"{entry.Name}\n网易云音乐 · {entry.Id}");
                ImGui.SameLine();
                if (IconButton("移除", FontAwesomeIcon.TrashAlt, "只移除本地列表记录，不影响原歌单和下载文件", 33)) ImGui.OpenPopup("移除记录");
                if (!morphPreview && ImGui.BeginPopup("移除记录"))
                {
                    ImGui.PushTextWrapPos(290 * G);
                    ImGui.TextUnformatted($"从已导入列表中移除「{entry.Name}」？");
                    ImGui.PopTextWrapPos();
                    if (ImGui.Button("取消")) ImGui.CloseCurrentPopup();
                    ImGui.SameLine();
                    if (ImGui.Button("移除"))
                    {
                        config.NeteaseLists.RemoveAt(i--);
                        save();
                        ImGui.CloseCurrentPopup();
                    }
                    ImGui.EndPopup();
                }
                ImGui.PopID();
            }
            if (!morphPreview) listsScrollY = ImGui.GetScrollY();
        }
        ImGui.EndChild();
    }

    private void DrawCollectionTracks(NeteaseCollection list, Action<Track, int, bool, Action> drawRow, Action<Track?> select, bool morphPreview)
    {
        if (ImGui.Button("返回列表"))
        {
            collection = null;
            listStatus = "";
            select(null);
            return;
        }
        ImGui.SameLine();
        if (Combo("##导入音质", ref qualityIndex, Qualities, 134 * G))
        {
            ChangeQuality(select);
            if (chosenRow >= 0) select(CollectionTrack(list, chosenRow));
        }
        ImGui.SameLine();
        if (ImGui.Button("全部加入队列"))
        {
            var added = 0;
            for (int i = 0; i < list.Tracks.Length; i++)
                if (enqueue(CollectionTrack(list, i))) added++;
            var skipped = list.Tracks.Length - added;
            listStatus = skipped == 0 ? $"已加入 {added} 首" : $"已加入 {added} 首，跳过 {skipped} 首重复歌曲";
        }
        Hint("加入整个列表，包括其他分页。本地预听空闲时将开始播放。锚定模式下仅排队。");
        var pages = (list.Tracks.Length + ListPageSize - 1) / ListPageSize;
        if (pages > 1)
        {
            if (ImGui.SmallButton("上一页") && listPage > 0) { listPage--; resetListScroll = true; }
            ImGui.SameLine();
            ImGui.TextDisabled($"{listPage + 1}/{pages}");
            ImGui.SameLine();
            if (ImGui.SmallButton("下一页") && listPage + 1 < pages) { listPage++; resetListScroll = true; }
            ImGui.SameLine();
        }
        var title = $"{list.Name} · {list.Tracks.Length} 首";
        var available = ImGui.GetContentRegionAvail().X;
        Label(ImGui.GetCursorScreenPos() + new Vector2(0, 10 * G), available, title, Highlight);
        ImGui.Dummy(new Vector2(available, 20 * G));
        Hint(title);
        if (list.Missing > 0) ImGui.TextDisabled($"有 {list.Missing} 首未公开或未能读取，已跳过。");
        if (listStatus.Length > 0) ImGui.TextDisabled(listStatus);
        ImGui.TextDisabled("播放源 · GD音乐台(music.gdstudio.xyz) · 仅供个人学习参考");
        var childFlags = morphPreview ? ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav : ImGuiWindowFlags.None;
        if (ImGui.BeginChild("导入曲目", Vector2.Zero, false, childFlags))
        {
            if (morphPreview) ImGui.SetScrollY(collectionScrollY);
            else if (resetListScroll) { ImGui.SetScrollY(0); resetListScroll = false; }
            var end = Math.Min(list.Tracks.Length, (listPage + 1) * ListPageSize);
            for (int i = listPage * ListPageSize; i < end; i++)
            {
                var track = CollectionTrack(list, i);
                var row = i;
                drawRow(track, i + 1, i == chosenRow, () => { chosenRow = row; select(track); });
            }
            if (!morphPreview) collectionScrollY = ImGui.GetScrollY();
        }
        ImGui.EndChild();
    }

    private Track CollectionTrack(NeteaseCollection list, int index)
    {
        var track = list.Tracks[index];
        var bitrate = Bitrates[qualityIndex];
        return track.Online!.Bitrate == bitrate ? track : track with { Online = track.Online with { Bitrate = bitrate } };
    }

    private void LoadCollection(NeteaseKind type, string input)
    {
        if (listJob != null) return;
        var bitrate = Bitrates[qualityIndex];
        listStatus = "";
        listCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = listCancellation.Token;
        listJob = Task.Run(async () =>
        {
            try { return (await NeteaseCollection.LoadAsync(http, type, input, bitrate, token).ConfigureAwait(false), ""); }
            catch (OperationCanceledException) { return ((NeteaseCollection?)null, "导入已取消。"); }
            catch (Exception ex) { return ((NeteaseCollection?)null, $"导入失败 · {ex.Message}"); }
        });
    }

    private void CancelCollection()
    {
        if (listCancellation != null) _ = CancelAsync(listCancellation);
        listCancellation = null;
        listJob = null;
    }
}

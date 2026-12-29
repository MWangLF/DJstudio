using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using DJstudio.Core;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class OnlineSearch
{
    private const int ListPageSize = 50;
    private static string[] CollectionTypes() => [T("collection.album"), T("collection.playlist")];
    private readonly Func<Track, bool> enqueue;
    private bool showCollections;
    private int kind = (int)NeteaseKind.Playlist;
    private string address = "";
    private LocalizedText listStatus;
    private int listPage;
    private NeteaseCollection? collection;
    private CancellationTokenSource? listCancellation;
    private Task<(NeteaseCollection? Result, LocalizedText Error)>? listJob;
    private bool resetListScroll;
    private float listsScrollY;
    private float collectionScrollY;

    private void DrawCollectionHeader()
    {
        ImGui.SameLine();
        if (!showCollections)
        {
            if (ImGui.Button($"{T("collection.open_btn")}##open_collections"))
            {
                showCollections = true;
                collection = null;
                listStatus = "";
            }
            Hint(T("collection.open_hint"));
        }
        else
        {
            if (ImGui.Button($"{T("collection.back_search")}##back_search"))
            {
                CancelCollection();
                showCollections = false;
            }
            if (showCollections)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(T("online.plat_netease"));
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
        listPage = 0;
        resetListScroll = true;
        var saved = new SavedNeteaseList(result.Kind, result.Id, result.Name);
        var existing = config.NeteaseLists.FindIndex(item => item.Kind == saved.Kind && item.Id == saved.Id);
        if (existing >= 0 && config.NeteaseLists[existing] == saved) return;
        if (existing < 0) config.NeteaseLists.Insert(0, saved);
        else config.NeteaseLists[existing] = saved;
        save();
    }

    private void DrawCollections(Action<Track, int, bool, Action> drawRow, Track? activeSelection, Action<Track> select, bool morphPreview)
    {
        ImGui.Separator();
        if (listJob != null)
        {
            if (ImGui.Button($"{T("collection.cancel_import")}##cancel_import")) CancelCollection();
            ImGui.SameLine();
            ImGui.TextDisabled(T("collection.loading"));
            return;
        }
        if (collection == null) DrawCollectionLibrary(morphPreview);
        else DrawCollectionTracks(collection, drawRow, activeSelection, select, morphPreview);
    }

    private void DrawCollectionLibrary(bool morphPreview)
    {
        var types = CollectionTypes();
        Combo("##collection_kind", ref kind, types, MathF.Max(87 * G, ImGui.CalcTextSize(types[1]).X + 34 * G));
        ImGui.SameLine();
        var importLbl = T("collection.import_btn");
        ImGui.SetNextItemWidth(-ImGui.CalcTextSize(importLbl).X - 2 * ImGui.GetStyle().FramePadding.X - ImGui.GetStyle().ItemSpacing.X);
        ImGui.InputTextWithHint("##netease_share", T("collection.input_hint"), ref address, 4096);
        var enter = !morphPreview && (ImGui.IsItemFocused() || ImGui.IsItemDeactivated()) && ImGui.IsKeyPressed(ImGuiKey.Enter, false);
        ImGui.SameLine();
        var empty = string.IsNullOrWhiteSpace(address);
        ImGui.BeginDisabled(empty);
        if ((Primary($"{importLbl}##import_col") || enter) && !empty) LoadCollection((NeteaseKind)kind, address);
        ImGui.EndDisabled();
        ImGui.PushTextWrapPos(0);
        ImGui.TextDisabled(T("collection.info_note"));
        if (!listStatus.IsEmpty) ImGui.TextColored(Warning, listStatus.Resolve());
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        ImGui.TextUnformatted(T("collection.imported_count", config.NeteaseLists.Count));
        ImGui.Separator();
        var childFlags = morphPreview ? ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav : ImGuiWindowFlags.None;
        if (ImGui.BeginChild("##imported_lists", Vector2.Zero, false, childFlags))
        {
            if (morphPreview) ImGui.SetScrollY(listsScrollY);
            for (var i = 0; i < config.NeteaseLists.Count; i++)
            {
                var entry = config.NeteaseLists[i];
                var p = ImGui.GetCursorScreenPos();
                var width = Math.Max(1, ImGui.GetContentRegionAvail().X - 42 * G);
                var size = new Vector2(width, 34 * G);
                ImGui.PushID(i);
                if (ImGui.InvisibleButton("##open_list", size)) LoadCollection(entry.Kind, entry.Id);
                if (!morphPreview && ImGui.IsItemHovered()) ImGui.GetWindowDrawList().AddRectFilled(p, p + size, ImGui.GetColorU32(Raised), CardRadius);
                var kindLbl = T(entry.Kind == NeteaseKind.Album ? "collection.album" : "collection.playlist");
                var badgeW = MathF.Max(38 * G, ImGui.CalcTextSize(kindLbl).X + 4 * G);
                Label(p + new Vector2(6, 17) * G, badgeW, kindLbl, Highlight);
                Label(p + new Vector2(badgeW + 15 * G, 17 * G), MathF.Max(0f, width - badgeW - 18 * G), entry.Name, Ink);
                if (!morphPreview) Hint($"{entry.Name}\n{T("online.plat_netease")} · {entry.Id}");
                ImGui.SameLine();
                if (IconButton("remove_col", FontAwesomeIcon.TrashAlt, T("collection.remove_tip"), 33)) ImGui.OpenPopup("remove_col_popup");
                if (!morphPreview && ImGui.BeginPopup("remove_col_popup"))
                {
                    ImGui.PushTextWrapPos(290 * G);
                    ImGui.TextUnformatted(T("collection.remove_confirm", entry.Name));
                    ImGui.PopTextWrapPos();
                    if (ImGui.Button($"{T("common.cancel")}##cancel_rm")) ImGui.CloseCurrentPopup();
                    ImGui.SameLine();
                    if (ImGui.Button($"{T("common.remove")}##ok_rm"))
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

    private void DrawCollectionTracks(NeteaseCollection list, Action<Track, int, bool, Action> drawRow, Track? activeSelection, Action<Track> select, bool morphPreview)
    {
        if (ImGui.Button($"{T("collection.back_list")}##back_list"))
        {
            collection = null;
            listStatus = "";
            return;
        }
        ImGui.SameLine();
        var quals = Qualities();
        if (Combo("##import_quality", ref qualityIndex, quals, MathF.Max(134 * G, ImGui.CalcTextSize(quals[^1]).X + 34 * G)))
        {
            ChangeQuality(activeSelection, select);
            if (activeSelection != null)
            {
                var idx = Array.FindIndex(list.Tracks, t => StudioWindow.SameSelectedTrack(t, activeSelection));
                if (idx >= 0) select(CollectionTrack(list, idx));
            }
        }
        ImGui.SameLine();
        if (ImGui.Button($"{T("collection.enqueue_all")}##enqueue_all"))
        {
            var added = 0;
            for (int i = 0; i < list.Tracks.Length; i++)
                if (enqueue(CollectionTrack(list, i))) added++;
            var skipped = list.Tracks.Length - added;
            listStatus = skipped == 0 ? L("collection.enqueue_added", added) : L("collection.enqueue_skipped", added, skipped);
        }
        Hint(T("collection.enqueue_all_hint"));
        var pages = (list.Tracks.Length + ListPageSize - 1) / ListPageSize;
        if (pages > 1)
        {
            if (ImGui.SmallButton($"{T("common.prev_page")}##col_prev") && listPage > 0) { listPage--; resetListScroll = true; }
            ImGui.SameLine();
            ImGui.TextDisabled($"{listPage + 1}/{pages}");
            ImGui.SameLine();
            if (ImGui.SmallButton($"{T("common.next_page")}##col_next") && listPage + 1 < pages) { listPage++; resetListScroll = true; }
            ImGui.SameLine();
        }
        var title = T("collection.list_title", list.Name, list.Tracks.Length);
        var available = ImGui.GetContentRegionAvail().X;
        Label(ImGui.GetCursorScreenPos() + new Vector2(0, 10 * G), available, title, Highlight);
        ImGui.Dummy(new Vector2(available, 20 * G));
        Hint(title);
        if (list.Missing > 0) ImGui.TextDisabled(T("collection.missing_tracks", list.Missing));
        if (!listStatus.IsEmpty) ImGui.TextDisabled(listStatus.Resolve());
        ImGui.TextDisabled(T("collection.gd_source_note"));
        var childFlags = morphPreview ? ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav : ImGuiWindowFlags.None;
        if (ImGui.BeginChild("##imported_tracks", Vector2.Zero, false, childFlags))
        {
            if (morphPreview) ImGui.SetScrollY(collectionScrollY);
            else if (resetListScroll) { ImGui.SetScrollY(0); resetListScroll = false; }
            var end = Math.Min(list.Tracks.Length, (listPage + 1) * ListPageSize);
            for (int i = listPage * ListPageSize; i < end; i++)
            {
                var track = CollectionTrack(list, i);
                drawRow(track, i + 1, StudioWindow.SameSelectedTrack(track, activeSelection), () => select(track));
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
            try { return (await NeteaseCollection.LoadAsync(http, type, input, bitrate, token).ConfigureAwait(false), LocalizedText.Empty); }
            catch (OperationCanceledException) { return ((NeteaseCollection?)null, L("collection.cancelled")); }
            catch (Exception ex) { return ((NeteaseCollection?)null, L("collection.failed", ex.Message)); }
        });
    }

    private void CancelCollection()
    {
        if (listCancellation != null) _ = CancelAsync(listCancellation);
        listCancellation = null;
        listJob = null;
    }
}

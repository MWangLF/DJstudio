using System.Numerics;
using Dalamud.Bindings.ImGui;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private enum SongList { Local, Online, Recent, Queue }
    private enum DropZone { None, Center, Queue, Duplicate, Player }
    private readonly record struct SongRow(Track Track, SongList List, long QueueId = 0);
    private readonly record struct DropState(int Slot, int? From, int Offset, int Count, float TopY, float RowHeight, float Stride,
        float Left, float Width, float ViewMinY, float ViewMaxY);

    private sealed record TrackMenuEntry(string Label, bool Enabled, bool Separator, string? SubHint = null, Action? Action = null);

    private SongRow? pressedTrack, previousClick, menuTrack, hoveredTipRow;
    private RectF pressedRect;
    private RectF? hoveredTipRect, pressedTipRect;
    private string hoveredTipText = "", pressedTipText = "";
    private bool draggingTrack, openTrackMenu;
    private long menuRunId;
    private Vector2 menuAnchor;
    private string menuTitle = "";
    private readonly List<TrackMenuEntry> menuEntries = [];
    private float menuWidth;
    private int menuHoveredIdx = -1;
    private string? activeMenuSubHint;
    private DropZone activeZone;
    private float dragDt;
    private BezierTween centerGlow, queueGlow, playerGlow;
    private DropState? localDrop, recentDrop, queueDrop;
    private bool drewLocal, drewRecent, drewQueue;
    private long nextDragPage;
    private readonly ListDragAnimation localAnim = new();
    private readonly ListDragAnimation recentAnim = new();
    private readonly ListDragAnimation queueAnim = new();
    private readonly DragBubbleAnimation bubbleAnim = new();
    private IReadOnlyList<CachedSong>? recentSource;
    private IReadOnlyList<CachedSong> recentView = [];

    private void BeginTrackInput(Vector2 centerMin, Vector2 centerMax, Vector2 queueMin, Vector2 queueMax,
        Vector2 playerMin, Vector2 playerMax)
    {
        dragDt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        localDrop = recentDrop = queueDrop = null;
        drewLocal = drewRecent = drewQueue = false;
        activeZone = DropZone.None;

        var blocked = ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId) || AnyComboOpen || IsContextMenuOpen || LyricPreviewVisible;
        if (pressedTrack is { List: SongList.Queue } held && held.QueueId == state.CurrentItem?.Id ||
            blocked || ImGui.IsKeyPressed(ImGuiKey.Escape, false) || ImGui.IsMouseClicked(ImGuiMouseButton.Left) ||
            !ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            if (draggingTrack) bubbleAnim.BeginDrop(pressedRect, 5 * G, "");
            pressedTrack = null;
            pressedTipRect = null;
            pressedTipText = "";
            draggingTrack = false;
        }
        // Keep the song itself while scrolling. Virtualized queue rows may leave the viewport mid-drag.
        if (pressedTrack != null && !draggingTrack && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 5 * G))
        {
            draggingTrack = true;
            previousClick = null;
            nextDragPage = Environment.TickCount64 + 450;
            var tipRect = pressedTipRect ?? (hoveredTipRow == pressedTrack ? hoveredTipRect : null);
            var tipText = pressedTipRect.HasValue ? pressedTipText : hoveredTipRow == pressedTrack ? hoveredTipText : "";
            bubbleAnim.BeginPickup(pressedRect, 5 * G, SongName(pressedTrack.Value.Track), "", tipRect, 5 * G, tipText);
            CancelTooltip();
            pressedTipRect = null;
            pressedTipText = "";
        }
        hoveredTipRow = null;
        if (!draggingTrack || pressedTrack is not { } drag) return;

        var mouse = ImGui.GetMousePos();
        static bool Inside(Vector2 p, Vector2 min, Vector2 max) =>
            p.X >= min.X && p.X <= max.X && p.Y >= min.Y && p.Y <= max.Y;
        if (Inside(mouse, playerMin, playerMax)) activeZone = DropZone.Player;
        else if (Inside(mouse, queueMin, queueMax))
            activeZone = drag.List != SongList.Queue && playback.Contains(drag.Track) ? DropZone.Duplicate : DropZone.Queue;
        else if (Inside(mouse, centerMin, centerMax) &&
            (drag.List == SongList.Local && currentPage == Page.Local ||
             drag.List == SongList.Recent && currentPage == Page.Recent))
            activeZone = DropZone.Center;
    }

    private void TrackInput(SongRow row, Action? select)
    {
        if (draggingTrack || !ImGui.IsItemHovered()) return;
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var mouse = ImGui.GetMousePos();
        bool right = ImGui.IsMouseClicked(ImGuiMouseButton.Right);
        bool left = !IsContextMenuOpen && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        if (right || left && row.List == SongList.Queue && mouse.X >= max.X - 26 * G)
        {
            select?.Invoke();
            previousClick = null;
            menuTrack = row;
            menuRunId = row.List == SongList.Queue && row.QueueId == state.CurrentItem?.Id ? state.RunId : 0;
            menuAnchor = mouse;
            openTrackMenu = true;
        }
        else if (left && !(row.List == SongList.Queue && row.QueueId == state.CurrentItem?.Id))
        {
            select?.Invoke();
            if (previousClick == row && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                previousClick = null;
                PlayRow(row);
            }
            else
            {
                previousClick = pressedTrack = row;
                pressedRect = new(min, max);
                if (hoveredTipRow == row && hoveredTipRect is { } tip)
                {
                    pressedTipRect = tip;
                    pressedTipText = hoveredTipText;
                }
                else
                {
                    pressedTipRect = null;
                    pressedTipText = "";
                }
            }
        }
    }

    private void TrackHint(SongRow row, string text)
    {
        if (draggingTrack || openTrackMenu || text.Length == 0 ||
            ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId) || AnyComboVisible || IsContextMenuOpen) return;
        var activePress = pressedTrack == row && ImGui.IsMouseDown(ImGuiMouseButton.Left);
        if (!activePress && !ImGui.IsItemHovered()) return;
        var rect = ShowTooltip(text);
        if (rect.Size.X > 20 * G && rect.Size.Y > 14 * G)
        {
            hoveredTipRow = row;
            hoveredTipRect = rect;
            hoveredTipText = text;
            if (activePress)
            {
                pressedTipRect = rect;
                pressedTipText = text;
            }
        }
    }

    private void PlayRow(SongRow row)
    {
        if (state.External)
        {
            queueStatus = L("queue.follow_external_err");
            return;
        }
        actionTrack = null;
        if (row.List == SongList.Queue) playback.PlayQueued(row.QueueId);
        else playback.PlayNow(row.Track);
    }

    private bool BuildTrackMenu(SongRow row, out Vector2 menuSize)
    {
        menuSize = default;
        var track = row.Track;
        var queued = row.List == SongList.Queue;
        var pinned = queued && row.QueueId == state.CurrentItem?.Id;
        var pinnedInQueue = pinned && state.CurrentItem is { InQueue: true };
        var index = queued && !pinned ? Array.FindIndex(state.Entries, q => q.Id == row.QueueId) : -1;
        if (queued && (menuRunId != (pinned ? state.RunId : 0) || !pinned && index < 0))
            return false;

        menuTitle = track.Title;
        menuEntries.Clear();
        if (pinned)
        {
            if (state.ShowPause)
            {
                var pause = state.Interrupted ? T("player.btn_replay_action") : state.State == PlaybackState.Paused ? T("player.btn_resume") : T("player.btn_pause");
                var run = menuRunId;
                menuEntries.Add(new(pause, state.CanPause, false, null, () => playback.TogglePause(run)));
            }
            var nextRun = menuRunId;
            menuEntries.Add(new(T("player.btn_next"), state.HasNext, false, null, () => playback.Next(nextRun)));
            menuEntries.Add(new(T("player.btn_stop"), true, false, null, () => StopCurrentPlayback(state)));
            if (!pinnedInQueue)
                menuEntries.Add(new(T("menu.enqueue"), true, false, null, () => playback.Enqueue(track)));
        }
        else
        {
            var play = state.Mode == PlaybackMode.Anchored ? T("menu.replace_trigger") : T("menu.play");
            menuEntries.Add(new(play, !state.External, false, null, () => PlayRow(row)));
            if (!queued)
            {
                var present = playback.Contains(track);
                menuEntries.Add(new(present ? T("menu.in_queue") : T("menu.enqueue"), !present, false, null, () => playback.Enqueue(track)));
            }
        }
        menuEntries.Add(new(T("menu.use_for_action"), true, false, null, () =>
        {
            actionTrack = selected = track;
            currentPage = Page.Actions;
        }));
        var key = config.BindingKey(track);
        var bound = config.LyricFiles.TryGetValue(key, out var file);
        menuEntries.Add(new(bound ? T("menu.unbind_lyrics") : T("menu.bind_lyrics"), true, false, bound ? file : null, () => EditLyricBinding(key, bound)));
        if (track.Online != null)
            menuEntries.Add(new(T("menu.download"), import == null && download == null, false, null, () => RequestDownload(track, false)));
        if (queued && (!pinned || pinnedInQueue))
        {
            menuEntries.Add(new("", false, true));
            if (!pinned)
            {
                menuEntries.Add(new(T("menu.move_up"), index > 0, false, null, () => playback.Move(row.QueueId, -1)));
                menuEntries.Add(new(T("menu.move_down"), index + 1 < state.Entries.Length, false, null, () => playback.Move(row.QueueId, 1)));
            }
            var removeHint = pinned ? (state.Entries.Length > 0 ? T("menu.remove_pinned_next") : T("menu.remove_pinned_stop")) : null;
            var removeRun = menuRunId;
            menuEntries.Add(new(T("common.remove"), true, false, removeHint, () =>
            {
                if (pinned) playback.RemoveCurrent(removeRun);
                else playback.Remove(row.QueueId);
            }));
        }

        var padX = 10 * G;
        var padY = 9 * G;
        var headerH = MathF.Floor(ImGui.GetTextLineHeight() + 6 * G);
        var itemH = MathF.Floor(24 * G);
        var sepH = MathF.Floor(9 * G);
        var width = 196 * G;
        for (var i = 0; i < menuEntries.Count; i++)
            if (!menuEntries[i].Separator)
                width = MathF.Max(width, ImGui.CalcTextSize(menuEntries[i].Label).X + padX * 2 + 16 * G);
        menuWidth = MathF.Min(width, 280 * G);
        var height = padY * 2 + headerH + sepH;
        for (var i = 0; i < menuEntries.Count; i++)
            height += menuEntries[i].Separator ? sepH : itemH;
        menuSize = new Vector2(MathF.Ceiling(menuWidth), MathF.Ceiling(height));
        return true;
    }

    private void DrawTrackMenu()
    {
        menuHoveredIdx = -1;
        activeMenuSubHint = null;
        var display = ImGui.GetIO().DisplaySize;
        var justOpened = false;
        if (openTrackMenu)
        {
            openTrackMenu = false;
            if (menuTrack is { } openRow && BuildTrackMenu(openRow, out var size))
            {
                CancelAllCombos();
                var targetRect = SecondaryOverlayAnimation.PositionNearCursor(menuAnchor, size, display, G);
                OverlayAnim.OpenContextMenu(targetRect);
                justOpened = true;
            }
            else
            {
                menuTrack = null;
                OverlayAnim.CloseContextMenu();
            }
        }
        else if (OverlayAnim.IsContextMenuOpen)
        {
            if (ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId) || menuTrack is not { } activeRow || !BuildTrackMenu(activeRow, out var size))
                OverlayAnim.CloseContextMenu();
            else
                OverlayAnim.UpdateContextMenuTarget(SecondaryOverlayAnimation.PositionNearCursor(menuAnchor, size, display, G));
        }

        if (!OverlayAnim.IsContextMenuOpen)
        {
            if (!OverlayAnim.Visible) menuTrack = null;
            return;
        }

        OverlayAnim.StepContextMenu(dragDt);
        var frame = OverlayAnim.CurrentFrame;
        if (!frame.Visible || frame.Kind != SecondaryOverlayKind.ContextMenu)
        {
            menuTrack = null;
            return;
        }

        var padY = 9 * G;
        var headerH = MathF.Floor(ImGui.GetTextLineHeight() + 6 * G);
        var itemH = MathF.Floor(24 * G);
        var sepH = MathF.Floor(9 * G);
        var rect = frame.Rect;
        var keepHostFocus = false;

        if (!justOpened)
        {
            var mouse = ImGui.GetMousePos();
            var inMenu = mouse.X >= rect.Min.X && mouse.X <= rect.Max.X &&
                         mouse.Y >= rect.Min.Y && mouse.Y <= rect.Max.Y;
            if (ImGui.IsKeyPressed(ImGuiKey.Escape, false))
            {
                OverlayAnim.CloseContextMenu();
                keepHostFocus = true;
            }
            else if ((ImGui.IsMouseClicked(ImGuiMouseButton.Left) || ImGui.IsMouseClicked(ImGuiMouseButton.Right)) && !inMenu)
            {
                OverlayAnim.CloseContextMenu();
            }
        }

        if (OverlayAnim.IsContextMenuOpen)
        {
            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                        ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoSavedSettings |
                        ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking;
            ImGui.SetNextWindowPos(rect.Min, ImGuiCond.Always);
            ImGui.SetNextWindowSize(Vector2.Max(new Vector2(4f), rect.Size), ImGuiCond.Always);
            if (justOpened) ImGui.SetNextWindowFocus();
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0f, padY));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
            ImGui.PushStyleColor(ImGuiCol.WindowBg, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);
            if (ImGui.Begin("##track_ctx_menu", flags))
            {
                var popW = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
                ImGui.InvisibleButton("##title", new Vector2(popW, headerH));
                if (ImGui.IsItemHovered()) activeMenuSubHint = menuTitle;
                ImGui.Dummy(new Vector2(popW, sepH));
                for (var i = 0; i < menuEntries.Count; i++)
                {
                    var entry = menuEntries[i];
                    if (entry.Separator)
                    {
                        ImGui.Dummy(new Vector2(popW, sepH));
                        continue;
                    }
                    ImGui.PushID(i);
                    var clicked = ImGui.InvisibleButton("item", new Vector2(popW, itemH));
                    if (ImGui.IsItemHovered())
                    {
                        if (entry.Enabled) menuHoveredIdx = i;
                        if (entry.SubHint != null) activeMenuSubHint = entry.SubHint;
                    }
                    if (clicked && entry.Enabled)
                    {
                        entry.Action?.Invoke();
                        OverlayAnim.CloseContextMenu();
                        keepHostFocus = true;
                    }
                    ImGui.PopID();
                }
            }
            ImGui.End();
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(3);
        }

        if (keepHostFocus) ImGui.SetWindowFocus();
    }

    private void DrawTrackMenuOverlayContent(ImDrawListPtr fg, RectF rect, float menuAlpha)
    {
        if (menuTitle.Length == 0 && menuEntries.Count == 0) return;
        var padX = 10 * G;
        var padY = 9 * G;
        var headerH = MathF.Floor(ImGui.GetTextLineHeight() + 6 * G);
        var itemH = MathF.Floor(24 * G);
        var sepH = MathF.Floor(9 * G);
        var y = rect.Min.Y + padY;
        var innerW = MathF.Max(0f, rect.Size.X - padX * 2);
        Label(fg, new Vector2(rect.Min.X + padX, y + headerH * 0.5f), innerW, menuTitle, WithAlpha(Highlight, menuAlpha));
        y += headerH;
        var sepY = MathF.Floor(y + sepH * 0.5f);
        fg.AddLine(new(rect.Min.X + padX, sepY), new(rect.Max.X - padX, sepY),
            ImGui.GetColorU32(WithAlpha(Edge, Edge.W * 0.85f * menuAlpha)));
        y += sepH;
        for (var i = 0; i < menuEntries.Count; i++)
        {
            var entry = menuEntries[i];
            if (entry.Separator)
            {
                var lineY = MathF.Floor(y + sepH * 0.5f);
                fg.AddLine(new(rect.Min.X + padX, lineY), new(rect.Max.X - padX, lineY),
                    ImGui.GetColorU32(WithAlpha(Edge, Edge.W * 0.85f * menuAlpha)));
                y += sepH;
                continue;
            }
            if (i == menuHoveredIdx)
                fg.AddRectFilled(new(rect.Min.X + 4 * G, y), new(rect.Max.X - 4 * G, y + itemH),
                    ImGui.GetColorU32(WithAlpha(Hover, menuAlpha)), 4 * G);
            var color = entry.Enabled ? Ink : Muted;
            Label(fg, new Vector2(rect.Min.X + padX, y + itemH * 0.5f), innerW, entry.Label, WithAlpha(color, menuAlpha));
            y += itemH;
        }
    }

    private static bool HoverDuringDrag() => ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);

    private bool DragOverPageButton()
    {
        if (!draggingTrack || pressedTrack?.List != SongList.Local || !HoverDuringDrag() ||
            !ImGui.IsMouseHoveringRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax()) || Environment.TickCount64 < nextDragPage) return false;
        nextDragPage = Environment.TickCount64 + 650;
        resetLibraryScroll = true;
        localAnim.Reset();
        return true;
    }

    private void ScrollWhileDragging(SongList list)
    {
        if (!draggingTrack || !HoverDuringDrag()) return;
        var allowed = list == SongList.Queue ? activeZone == DropZone.Queue
            : activeZone == DropZone.Center && pressedTrack?.List == list;
        if (!allowed) return;
        var mouseY = ImGui.GetMousePos().Y - ImGui.GetWindowPos().Y;
        var direction = mouseY < 20 * G ? -1 : mouseY > ImGui.GetWindowHeight() - 20 * G ? 1 : 0;
        if (direction != 0)
            ImGui.SetScrollY(Math.Clamp(ImGui.GetScrollY() + direction * 390 * G * dragDt, 0, ImGui.GetScrollMaxY()));
    }

    private static RectF SlotRect(DropState d, int slot)
    {
        var y = d.TopY + slot * d.Stride;
        if (d.ViewMaxY > d.ViewMinY)
            y = Math.Clamp(y, d.ViewMinY, MathF.Max(d.ViewMinY, d.ViewMaxY - d.RowHeight));
        return new(new(d.Left, y), new(d.Left + d.Width, y + d.RowHeight));
    }

    private void DrawInsertionSlot(ListDragAnimation anim, float left, float width, DropState? drop, string? emptyHint = null)
    {
        if (drop is not { } d)
        {
            anim.StepLine(0f, false, dragDt);
            return;
        }
        var targetTop = d.TopY + d.Slot * d.Stride;
        var targetMid = targetTop + d.RowHeight * 0.5f;
        var lineY = anim.StepLine(targetMid, true, dragDt);
        var slotTop = lineY - d.RowHeight * 0.5f;
        var draw = ImGui.GetWindowDrawList();
        var min = new Vector2(left, slotTop);
        var max = new Vector2(left + width, slotTop + d.RowHeight);
        draw.AddRectFilled(min, max, ImGui.GetColorU32(WithAlpha(Accent, 0.11f)), 5 * G);
        draw.AddRect(min, max, ImGui.GetColorU32(WithAlpha(Highlight, 0.45f)), 5 * G, ImDrawFlags.None, 1.2f * G);
        if (emptyHint != null)
            Label(draw, new Vector2(left + 12 * G, lineY), width - 24 * G, emptyHint, WithAlpha(Highlight, 0.85f));
    }

    private void FinishTrackInput(Vector2 winMin, Vector2 winMax, Vector2 centerMin, Vector2 centerMax,
        Vector2 queueMin, Vector2 queueMax, Vector2 playerMin, Vector2 playerMax)
    {
        if (!drewLocal) localAnim.Reset();
        if (!drewRecent) recentAnim.Reset();
        if (!drewQueue) queueAnim.Reset();
        DrawTrackMenu();

        const float glowDuration = 0.14f;
        var playerLit = draggingTrack && activeZone == DropZone.Player && !state.External;
        var queueLit = draggingTrack && activeZone == DropZone.Queue;
        var centerLit = draggingTrack && activeZone == DropZone.Center;
        var cg = centerGlow.Step(centerLit ? 1f : 0f, dragDt, glowDuration);
        var qg = queueGlow.Step(queueLit ? 1f : 0f, dragDt, glowDuration);
        var pg = playerGlow.Step(playerLit ? 1f : 0f, dragDt, glowDuration);

        if (cg > 0.001f || qg > 0.001f || pg > 0.001f)
        {
            var fg = ImGui.GetForegroundDrawList();
            fg.PushClipRect(winMin, winMax, false);
            DrawGlowBorder(fg, centerMin, centerMax, cg, CardRadius);
            DrawGlowBorder(fg, queueMin, queueMax, qg, CardRadius);
            DrawGlowBorder(fg, playerMin, playerMax, pg, CardRadius);
            fg.PopClipRect();
        }

        if (draggingTrack && pressedTrack is { } row)
        {
            var badge = activeZone switch
            {
                DropZone.Player => state.External ? T("drag.following") : state.Mode == PlaybackMode.Anchored ? T("drag.replace_trigger") : T("drag.play_now"),
                DropZone.Queue when row.List != SongList.Queue =>
                    queueDrop is { } q && state.Count > 0 ? T("drag.insert_at", q.Slot + 1 + q.Offset) : T("menu.enqueue"),
                DropZone.Queue => T("drag.reorder_queue"),
                DropZone.Duplicate => T("menu.in_queue"),
                DropZone.Center => T("drag.reorder_list"),
                _ => row.List == SongList.Online ? T("drag.online_hint") : T("drag.dragging"),
            };
            var mouse = ImGui.GetMousePos();
            var (bubbleRect, bubbleRadius, alignRight) = ComputeDragBubbleRect(mouse, SongName(row.Track), badge);

            if (ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            {
                bubbleAnim.UpdateHolding(bubbleRect, bubbleRadius, badge, 0f, alignRight);
                draggingTrack = false;
                pressedTrack = null;
                var targetRect = CommitDrop(row, mouse, playerMin, playerMax);
                bubbleAnim.BeginDrop(targetRect, 5 * G);
                DrawDragBubble(ImGui.GetForegroundDrawList(), bubbleAnim.Evaluate());
                return;
            }

            bubbleAnim.UpdateHolding(bubbleRect, bubbleRadius, badge, dragDt, alignRight);
            DrawDragBubble(ImGui.GetForegroundDrawList(), bubbleAnim.Evaluate());
            return;
        }

        if (bubbleAnim.Active)
        {
            bubbleAnim.StepDrop(dragDt);
            var frame = bubbleAnim.Evaluate();
            if (frame.Active) DrawDragBubble(ImGui.GetForegroundDrawList(), frame);
        }
    }

    private RectF CommitDrop(SongRow row, Vector2 mouse, Vector2 playerMin, Vector2 playerMax)
    {
        if (activeZone == DropZone.Player)
        {
            PlayRow(row);
            return RectF.CenteredAt(mouse, pressedRect.Size, playerMin + new Vector2(8 * G, 6 * G), playerMax - new Vector2(8 * G, 6 * G));
        }
        if (activeZone == DropZone.Queue)
        {
            var oldKeys = state.Entries.Select(q => q.Id.ToString()).ToArray();
            if (row.List == SongList.Queue)
            {
                if (queueDrop is not { From: int from } drop || (uint)drop.Slot >= state.Entries.Length) return pressedRect;
                if (drop.Slot == from) return SlotRect(drop, from);
                var targetId = state.Entries[drop.Slot].Id;
                if (!playback.MoveTo(row.QueueId, targetId, drop.Slot > from)) return SlotRect(drop, from);
                var updated = playback.Snapshot().Entries;
                var newKeys = updated.Select(q => q.Id.ToString()).ToArray();
                var actual = Array.FindIndex(updated, q => q.Id == row.QueueId);
                queueAnim.Rebase(oldKeys, newKeys, drop.Stride, row.QueueId.ToString(), 0f);
                return SlotRect(drop, actual >= 0 ? actual : drop.Slot);
            }
            else
            {
                var insertAt = queueDrop?.Slot ?? state.Entries.Length;
                var insertedId = playback.EnqueueAt(row.Track, insertAt);
                if (insertedId is long newId && queueDrop is { } drop)
                {
                    var updated = playback.Snapshot().Entries;
                    var newKeys = updated.Select(q => q.Id.ToString()).ToArray();
                    var actual = Array.FindIndex(updated, q => q.Id == newId);
                    queueAnim.Rebase(oldKeys, newKeys, drop.Stride, newId.ToString(), 0f);
                    // Queue length grew by one row; absorb the temporary drag tail immediately to prevent a jump.
                    queueAnim.SnapTail(0f);
                    return SlotRect(drop, actual >= 0 ? actual : insertAt);
                }
                return queueDrop is { } fallbackDrop ? SlotRect(fallbackDrop, insertAt) : pressedRect;
            }
        }
        if (activeZone != DropZone.Center) return pressedRect;
        if (row.List == SongList.Local && localDrop is { } localState)
        {
            if (localState.From is int from && localState.Slot == from) return SlotRect(localState, from);
            var pageStart = localState.Offset;
            var pageCount = localState.Count;
            if (pageCount <= 0) return pressedRect;
            var oldKeys = tracks.Skip(pageStart).Take(pageCount).Select(t => t.Id).ToArray();
            Track targetTrack;
            bool after;
            if (localState.From is int src)
            {
                targetTrack = tracks[pageStart + localState.Slot];
                after = localState.Slot > src;
            }
            else if (localState.Slot < pageCount)
            {
                targetTrack = tracks[pageStart + localState.Slot];
                after = false;
            }
            else
            {
                targetTrack = tracks[pageStart + pageCount - 1];
                after = true;
            }
            if (!SortTracks(row, new(targetTrack, SongList.Local), after)) return SlotRect(localState, localState.Slot);
            var newKeys = tracks.Skip(pageStart).Take(Math.Min(PageSize, Math.Max(0, tracks.Count - pageStart)))
                .Select(t => t.Id).ToArray();
            var actual = Array.FindIndex(newKeys, k => string.Equals(k, row.Track.Id, StringComparison.OrdinalIgnoreCase));
            localAnim.Rebase(oldKeys, newKeys, localState.Stride, row.Track.Id, 0f);
            if (localState.From == null) localAnim.SnapTail(0f);
            return SlotRect(localState, actual >= 0 ? actual : localState.Slot);
        }
        if (row.List == SongList.Recent && recentDrop is { From: int recentFrom } recentState)
        {
            if (recentState.Slot == recentFrom) return SlotRect(recentState, recentFrom);
            var current = OrderedRecent();
            if ((uint)recentState.Slot >= current.Count) return pressedRect;
            var oldKeys = current.Select(t => t.Track.LyricKey).ToArray();
            var target = current[recentState.Slot].Track;
            if (!SortTracks(row, new(target, SongList.Recent), recentState.Slot > recentFrom)) return SlotRect(recentState, recentFrom);
            var newKeys = OrderedRecent().Select(t => t.Track.LyricKey).ToArray();
            var actual = Array.FindIndex(newKeys, k => string.Equals(k, row.Track.LyricKey, StringComparison.OrdinalIgnoreCase));
            recentAnim.Rebase(oldKeys, newKeys, recentState.Stride, row.Track.LyricKey, 0f);
            return SlotRect(recentState, actual >= 0 ? actual : recentState.Slot);
        }
        return pressedRect;
    }

    private IReadOnlyList<Track> OrderedLibrary(IReadOnlyList<Track> matches) => TrackOrdering.Apply(
        libraryFolders.Filter(matches, folderIndex), config.FolderOrders.GetValueOrDefault(config.MusicFolderView), t => t.Id);

    private IReadOnlyList<CachedSong> OrderedRecent()
    {
        var source = cache.Recent;
        if (!ReferenceEquals(recentSource, source))
        {
            recentSource = source;
            recentView = TrackOrdering.Apply(source, config.RecentOrder, s => s.Track.LyricKey, newFirst: true);
        }
        return recentView;
    }

    private bool SortTracks(SongRow row, SongRow target, bool after)
    {
        if (row.List != target.List) return false;
        switch (row.List)
        {
            case SongList.Queue:
                return playback.MoveTo(row.QueueId, target.QueueId, after);
            case SongList.Local:
                var query = filter.Trim();
                var all = query.Length == 0 ? tracks : OrderedLibrary(local.SearchAsync("", lifetime).GetAwaiter().GetResult());
                var order = TrackOrdering.Move(all.Select(t => t.Id), row.Track.Id, target.Track.Id, after, query);
                if (order == null) return false;
                config.FolderOrders[config.MusicFolderView] = order;
                tracks = TrackOrdering.Apply(tracks, order, t => t.Id);
                break;
            case SongList.Recent:
                var recent = TrackOrdering.Move(OrderedRecent().Select(t => t.Track.LyricKey), row.Track.LyricKey, target.Track.LyricKey, after);
                if (recent == null) return false;
                config.RecentOrder = recent;
                recentSource = null;
                break;
            default: return false;
        }
        Save();
        return true;
    }
}

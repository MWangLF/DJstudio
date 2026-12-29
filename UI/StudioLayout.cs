using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private enum Page { Local, Online, Recent, Actions, Lyrics, Settings }
    private static readonly (string NameKey, FontAwesomeIcon Icon)[] Pages =
    [
        ("nav.local", FontAwesomeIcon.Music), ("nav.online", FontAwesomeIcon.Search),
        ("nav.recent", FontAwesomeIcon.History), ("nav.actions", FontAwesomeIcon.Running),
        ("nav.lyrics", FontAwesomeIcon.CommentDots), ("nav.settings", FontAwesomeIcon.SlidersH),
    ];
    private Page currentPage;
    private Page lastLibrary;
    private PlaybackSnapshot state = null!;
    private bool morphRendering;
    private readonly float[] pageScrollY = new float[6];
    private float localListScrollY, recentListScrollY, queueListScrollY;

    private void DrawMainPanels(Vector2 start, Vector2 size, bool disablePanels, bool morphPreview)
    {
        var gap = MathF.Round(6 * G);
        var playerY = size.Y - MathF.Round(88 * G);
        var panelHeight = playerY - gap;
        var available = size.X - 4 * gap;
        var nav = MathF.Round(146 * G);
        var queue = MathF.Round(Math.Clamp(available * .25f, 244 * G, 288 * G));
        var center = available - nav - queue;
        if (panelHeight <= 4f || center <= 4f) return;

        var prevMorph = morphRendering;
        morphRendering = morphPreview;
        try
        {
            var childFlags = morphPreview ? ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav : ImGuiWindowFlags.None;
            var keepDisabledAlpha = disablePanels && !morphPreview;
            if (keepDisabledAlpha) ImGui.PushStyleVar(ImGuiStyleVar.DisabledAlpha, 1f);
            if (disablePanels) ImGui.BeginDisabled();
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 12) * G);
            bool BeginPanel(string id, float x, float width, Vector4 color)
            {
                ImGui.SetCursorScreenPos(start + new Vector2(x, gap));
                ImGui.PushStyleColor(ImGuiCol.ChildBg, color);
                var visible = ImGui.BeginChild(id, new Vector2(width, panelHeight), true, childFlags);
                ImGui.PopStyleColor();
                return visible;
            }
            if (BeginPanel("##nav_panel", gap, nav, Panel)) DrawNavigation();
            ImGui.EndChild();
            if (BeginPanel($"##page_{(int)currentPage}", nav + 2 * gap, center, Card))
            {
                if (morphPreview) ImGui.SetScrollY(pageScrollY[(int)currentPage]);
                if (!morphPreview && currentPage <= Page.Recent) lastLibrary = currentPage;
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(T(Pages[(int)currentPage].NameKey));
                switch (currentPage)
                {
                    case Page.Local: DrawLibrary(); break;
                    case Page.Online:
                        if (online.Draw(DrawOnlineRow, selected, track =>
                        {
                            selected = track;
                            actionTrack = null;
                        }, morphPreview) && !morphPreview)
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
                if (!morphPreview) pageScrollY[(int)currentPage] = ImGui.GetScrollY();
            }
            ImGui.EndChild();
            if (BeginPanel("##queue_panel", size.X - gap - queue, queue, Panel)) DrawQueue();
            ImGui.EndChild();
            ImGui.PopStyleVar();
            if (disablePanels) ImGui.EndDisabled();
            if (keepDisabledAlpha) ImGui.PopStyleVar();
        }
        finally
        {
            morphRendering = prevMorph;
        }
    }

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
        var nav = MathF.Round(146 * G);
        var queue = MathF.Round(Math.Clamp(available * .25f, 244 * G, 288 * G));
        var center = available - nav - queue;
        var centerMin = start + new Vector2(nav + 2 * gap, gap);
        var centerMax = centerMin + new Vector2(center, panelHeight);
        var queueMin = start + new Vector2(size.X - gap - queue, gap);
        var queueMax = queueMin + new Vector2(queue, panelHeight);
        var playerMin = start + new Vector2(gap, playerY + gap);
        var playerMax = start + size - new Vector2(gap);

        var expand = LyricExpandProgress;
        var lyricActive = expand > 0.002f;
        var expandedTop = MathF.Round(float.Lerp(playerMin.Y, start.Y + gap, expand));

        BeginTrackInput(centerMin, centerMax, queueMin, queueMax, playerMin, playerMax);
        if (lyricActive)
        {
            var dl = ImGui.GetWindowDrawList();
            dl.AddRectFilled(playerMin, playerMax, ImGui.GetColorU32(Card), CardRadius, ImDrawFlags.RoundCornersBottom);
            dl.AddRect(playerMin, playerMax, ImGui.GetColorU32(Edge), CardRadius, ImDrawFlags.RoundCornersBottom);
        }
        else
        {
            DrawPanel(playerMin, playerMax, Card);
        }

        var upperFade = 1f - MotionCurve.EaseOut(Math.Clamp(expand * 1.45f, 0f, 1f));
        if (upperFade > 0.01f)
        {
            var fadingContent = upperFade < 0.999f;
            if (fadingContent) ImGui.PushStyleVar(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * upperFade);
            DrawMainPanels(start, size, disablePanels: lyricPreviewOpen || lyricActive, morphPreview: false);
            if (fadingContent) ImGui.PopStyleVar();
        }

        if (lyricActive)
        {
            var paneMin = new Vector2(playerMin.X, expandedTop);
            var paneW = playerMax.X - playerMin.X;
            var paneH = playerMin.Y - expandedTop;
            if (paneW >= 1f && paneH >= 1f)
            {
                ImGui.SetCursorScreenPos(paneMin);
                ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
                ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
                var paneAlpha = Math.Clamp(expand * 1.35f, 0f, 1f);
                if (ImGui.BeginChild("##ExpandedLyricPane", new Vector2(paneW, paneH), false,
                    ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
                    DrawExpandedLyricPane(paneMin, new Vector2(playerMax.X, playerMin.Y), paneAlpha);
                ImGui.EndChild();
                ImGui.PopStyleColor();
                ImGui.PopStyleVar();
            }
        }

        ImGui.SetCursorScreenPos(start + new Vector2(0, playerY));
        DrawPlayer(state, false);
        var winMin = ImGui.GetWindowPos();
        var winMax = winMin + ImGui.GetWindowSize();
        lastMainRect = new RectF(winMin, winMax);
        FinishTrackInput(winMin, winMax, centerMin, centerMax, queueMin, queueMax, playerMin, playerMax);
        DrawDownloadPopup();
    }

    private void DrawNavigation()
    {
        var pos = ImGui.GetCursorScreenPos();
        Bars(pos + new Vector2(17, 16) * G);
        Label(pos + new Vector2(38, 16) * G, 92 * G, "DJstudio", Ink);
        ImGui.Dummy(new Vector2(0, 48 * G));
        ImGui.TextDisabled(T("nav.music"));
        Nav(Page.Local);
        Nav(Page.Online);
        Nav(Page.Recent);
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextDisabled(T("nav.character"));
        Nav(Page.Actions);
        Nav(Page.Lyrics);
        ImGui.SetCursorPosY(Math.Max(ImGui.GetCursorPosY(), ImGui.GetWindowHeight() - 54 * G));
        Nav(Page.Settings);
    }

    private void Nav(Page target)
    {
        var (nameKey, icon) = Pages[(int)target];
        var text = T(nameKey);
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, 36 * G);
        if (ImGui.InvisibleButton($"##nav_{(int)target}", size) && !morphRendering) currentPage = target;
        var active = target == currentPage;
        var hovered = !morphRendering && ImGui.IsItemHovered();
        if (active || hovered)
        {
            var fill = !morphRendering && ImGui.IsItemActive() ? AccentActive : active ? (hovered ? AccentHover : Accent) : Hover;
            ImGui.GetWindowDrawList().AddRectFilled(pos, pos + size, ImGui.GetColorU32(fill), CardRadius);
        }
        var color = active || hovered ? Ink : Muted;
        Icon(icon, pos + new Vector2(18, 18) * G, color);
        MarqueeLabel(ImGui.GetID($"##nav_mq_{(int)target}"), pos + new Vector2(37, 18) * G, MathF.Max(0f, size.X - 45 * G), text, color, hovered, dragDt);
    }

    private void DrawQueueRow(QueueItem item, int number, float height, float offset, bool sorting, bool pinned = false)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var pos = ImGui.GetCursorScreenPos() + new Vector2(0, offset);
        var end = pos + new Vector2(width, height);
        var dl = ImGui.GetWindowDrawList();
        ImGui.PushID(item.Id.ToString());
        ImGui.InvisibleButton("##track", new Vector2(width, height));
        var dragged = draggingTrack && pressedTrack is { List: SongList.Queue } d && d.QueueId == item.Id;
        if (dragged && !pinned)
        {
            if (!sorting)
            {
                dl.AddRectFilled(pos, end, ImGui.GetColorU32(WithAlpha(Accent, 0.10f)), 5 * G);
                dl.AddRect(pos, end, ImGui.GetColorU32(WithAlpha(Highlight, 0.25f)), 5 * G);
            }
        }
        else
        {
            if (pinned) dl.AddRectFilled(pos, end, ImGui.GetColorU32(WithAlpha(Accent, 0.15f)), 5 * G);
            else if (!morphRendering && !draggingTrack && ImGui.IsItemHovered()) dl.AddRectFilled(pos, end, ImGui.GetColorU32(Raised), 5 * G);
            var padX = 5 * G;
            var numberWidth = (number < 100 ? 26 : number < 1000 ? 34 : 44) * G;
            var textX = padX + numberWidth;
            var textWidth = width - textX - 26 * G;
            var detail = item.Track.Online?.Platform ?? T("nav.local");
            if (pinned) detail = state.State switch
            {
                PlaybackState.Loading => T("common.preparing"),
                PlaybackState.Paused => T("common.paused"),
                _ => T("common.playing"),
            };
            else if (item.Played) detail = T("queue.played_prefix", detail);
            Label(pos + new Vector2(padX, height * 0.5f), numberWidth - 4 * G, $"{number:00}", pinned ? Highlight : Muted);
            Label(pos + new Vector2(textX, 15 * G), textWidth, SongName(item.Track), pinned ? Highlight : Ink);
            Label(pos + new Vector2(textX, 37 * G), textWidth, detail, pinned ? Highlight : Muted);
            Icon(FontAwesomeIcon.EllipsisH, pos + new Vector2(width - 13 * G, height * 0.5f), Muted);
        }
        if (!morphRendering)
        {
            var row = new SongRow(item.Track, SongList.Queue, item.Id);
            TrackInput(row, null);
            TrackHint(row, item.Track.Title + "\n" + T(pinned ? "queue.row_pinned_hint" : "queue.row_hint"));
        }
        ImGui.PopID();
    }

    private void DrawQueue()
    {
        if (!morphRendering) drewQueue = true;
        var width = ImGui.GetContentRegionAvail().X;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(T("queue.title", state.Count));
        ImGui.SameLine(width - 52 * G);
        if (IconButton("mini_mode", FontAwesomeIcon.Compress, T("queue.mini_tip")) && !morphRendering)
            SwitchToMini();
        ImGui.SameLine(0, 1);
        if (IconButton("close_main", FontAwesomeIcon.Times, T("queue.close_tip")) && !morphRendering) IsOpen = false;
        ImGui.Separator();
        var hasDownload = download != null || !downloadStatus.IsEmpty;
        var h = Math.Max(85 * G, ImGui.GetContentRegionAvail().Y - (hasDownload ? 222 : 162) * G);
        var rowHeight = MathF.Floor(51 * G);
        var spacing = ImGui.GetStyle().ItemSpacing.Y;
        var stride = rowHeight + spacing;
        var pinned = state.CurrentItem == null ? 0 : 1;
        if (state.CurrentItem is { } current)
        {
            DrawQueueRow(current, 1, rowHeight, 0, false, true);
            h = Math.Max(rowHeight, h - stride);
        }
        var childFlags = morphRendering ? ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav : ImGuiWindowFlags.None;
        if (ImGui.BeginChild("##queue_list", new Vector2(0, h), false, childFlags))
        {
            if (morphRendering) ImGui.SetScrollY(queueListScrollY);
            var contentLeft = ImGui.GetCursorScreenPos().X;
            var contentTop = ImGui.GetCursorScreenPos().Y;
            var listWidth = ImGui.GetContentRegionAvail().X;
            var viewMinY = ImGui.GetWindowPos().Y;
            var viewMaxY = viewMinY + ImGui.GetWindowHeight();
            var active = !morphRendering && draggingTrack && activeZone == DropZone.Queue && pressedTrack is { };
            int? from = null, insertSlot = null;
            if (active && pressedTrack is { } drag)
            {
                var mouseY = ImGui.GetMousePos().Y;
                if (drag.List == SongList.Queue)
                {
                    var idx = Array.FindIndex(state.Entries, q => q.Id == drag.QueueId);
                    if (idx >= 0 && state.Entries.Length > 0)
                    {
                        from = idx;
                        insertSlot = mouseY < viewMinY ? 0
                            : mouseY > viewMaxY ? state.Entries.Length - 1
                            : ListDragAnimation.ComputeSortSlot(mouseY - contentTop, stride, state.Entries.Length);
                    }
                }
                else
                {
                    insertSlot = state.Entries.Length == 0 || mouseY < viewMinY ? 0
                        : mouseY > viewMaxY ? state.Entries.Length
                        : ListDragAnimation.ComputeInsertSlot(mouseY - contentTop, stride, state.Entries.Length);
                }
                if (insertSlot.HasValue)
                    queueDrop = new(insertSlot.Value, from, pinned, state.Entries.Length, contentTop, rowHeight, stride,
                        contentLeft, listWidth, viewMinY, viewMaxY);
            }

            if (state.Count == 0 && !active)
            {
                ImGui.Spacing();
                ImGui.TextDisabled(T("queue.empty"));
                ImGui.TextWrapped(T("queue.empty_desc"));
            }

            if (!morphRendering) queueAnim.BeginFrame();
            // Large imported playlists may contain thousands of tracks. Submit only visible rows plus a 2-row shift buffer.
            var first = Math.Clamp((int)(ImGui.GetScrollY() / stride) - 2, 0, state.Entries.Length);
            var end = Math.Min(state.Entries.Length, first + (int)MathF.Ceiling(h / stride) + 5);
            if (first > 0) ImGui.Dummy(new Vector2(0, first * stride - spacing));
            for (var i = first; i < end; i++)
            {
                var item = state.Entries[i];
                var yOffset = morphRendering ? 0f : queueAnim.StepItem(item.Id.ToString(), ListDragAnimation.TargetOffset(i, from, insertSlot, stride), dragDt);
                DrawQueueRow(item, i + 1 + pinned, rowHeight, yOffset, active);
            }
            if (end < state.Entries.Length) ImGui.Dummy(new Vector2(0, (state.Entries.Length - end) * stride - spacing));
            if (!morphRendering)
            {
                queueAnim.EndFrame(dragDt);
                var tail = queueAnim.StepTail(active && from == null && state.Entries.Length > 0 ? stride : 0f, dragDt);
                if (tail > 0.5f) ImGui.Dummy(new Vector2(0, tail));
                DrawInsertionSlot(queueAnim, contentLeft, listWidth, queueDrop,
                    state.Entries.Length == 0 ? T("queue.drop_add") : null);
                ScrollWhileDragging(SongList.Queue);
                queueListScrollY = ImGui.GetScrollY();
            }
        }
        ImGui.EndChild();
        if (hasDownload) DrawDownloadStatus();
        ImGui.Separator();
        DrawQueueQuickPanel(width);
    }

    private void DrawQueueQuickPanel(float width)
    {
        var tab = config.QueueQuickTab == 1 ? 1 : 0;
        var headerH = 28 * G;
        var openW = 22 * G;
        var headerGap = 4 * G;
        var tabGap = 4 * G;
        var tabsW = MathF.Max(80 * G, width - openW - headerGap);
        var tabW = (tabsW - tabGap) * 0.5f;
        var origin = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();

        // Borderless horizontal nav-style buttons: Actions | Lyrics
        for (var i = 0; i < 2; i++)
        {
            var isAct = i == 0;
            var active = tab == i;
            var pos = origin + new Vector2(i * (tabW + tabGap), 0);
            var size = new Vector2(MathF.Max(1f, tabW), headerH);
            ImGui.SetCursorScreenPos(pos);
            if (ImGui.InvisibleButton($"##q_tab_{i}", size) && !morphRendering && !active)
            {
                config.QueueQuickTab = i;
                Save();
            }
            var hovered = !morphRendering && ImGui.IsItemHovered();
            if (active || hovered)
            {
                var fill = !morphRendering && ImGui.IsItemActive() ? AccentActive : active ? (hovered ? AccentHover : Accent) : Hover;
                dl.AddRectFilled(pos, pos + size, ImGui.GetColorU32(fill), CardRadius);
            }
            var color = active || hovered ? Ink : Muted;
            var icon = isAct ? FontAwesomeIcon.Running : FontAwesomeIcon.CommentDots;
            var text = T(isAct ? "nav.actions" : "nav.lyrics");
            Icon(icon, pos + new Vector2(13.5f * G, size.Y * 0.5f), color);
            MarqueeLabel(ImGui.GetID($"##q_tab_mq_{i}"), pos + new Vector2(25 * G, size.Y * 0.5f),
                MathF.Max(0f, size.X - 29 * G), text, color, hovered, dragDt);
            Hint(text);
        }

        // Jump-to-page chevron button on the right
        var openPos = origin + new Vector2(tabsW + headerGap, 0);
        var openSize = new Vector2(openW, headerH);
        ImGui.SetCursorScreenPos(openPos);
        if (ImGui.InvisibleButton("##q_open_tab_page", openSize) && !morphRendering)
            currentPage = tab == 0 ? Page.Actions : Page.Lyrics;
        var openHovered = !morphRendering && ImGui.IsItemHovered();
        if (openHovered)
        {
            var openFill = !morphRendering && ImGui.IsItemActive() ? AccentActive : Hover;
            dl.AddRectFilled(openPos, openPos + openSize, ImGui.GetColorU32(openFill), CardRadius);
        }
        Icon(FontAwesomeIcon.ChevronRight, openPos + openSize * 0.5f, openHovered ? Highlight : Muted);
        Hint(T(tab == 0 ? "nav.actions" : "nav.lyrics"));

        ImGui.SetCursorScreenPos(origin + new Vector2(0, headerH + 5 * G));

        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(6, 3.5f) * G);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(5, 4) * G);
        try
        {
            if (tab == 0) DrawQuickActionsTab(width);
            else DrawQuickLyricsTab(width);
        }
        finally
        {
            ImGui.PopStyleVar(2);
        }
    }

    private void DrawQuickActionsTab(float width)
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var presetLbl = T("preset.label");
        var audioLbl = T("quick.audio_type");
        var labelW = MathF.Min(width * 0.34f, MathF.Max(ImGui.CalcTextSize(presetLbl).X, ImGui.CalcTextSize(audioLbl).X) + 4 * G);
        var comboW = MathF.Max(60 * G, width - labelW - spacing);
        var labels = BuildPresetComboLabels(out var idx);

        // Row 1: Action preset switcher
        var rowPos = ImGui.GetCursorScreenPos();
        var fh = ImGui.GetFrameHeight();
        Label(rowPos + new Vector2(0, fh * 0.5f), labelW, presetLbl, Muted);
        ImGui.Dummy(new Vector2(labelW, fh));
        ImGui.SameLine(0, spacing);
        if (Combo("##q_action_preset", ref idx, labels, comboW, highlight: activeAnchored != null) && !morphRendering)
        {
            LoadPresetIntoEditor(config.ActionPresets[idx], notify: true);
            SyncPendingAnchoredBinding();
        }
        Hint(T("preset.select_hint"));

        // Row 2: Global SCD audio type
        rowPos = ImGui.GetCursorScreenPos();
        Label(rowPos + new Vector2(0, fh * 0.5f), labelW, audioLbl, Muted);
        ImGui.Dummy(new Vector2(labelW, fh));
        ImGui.SameLine(0, spacing);
        if (Combo("##q_audio_type", ref scdAudioType, AudioTypeLabels(), comboW) && !morphRendering)
        {
            config.ScdAudioType = scdAudioType;
            Save();
            ApplyGlobalSoundOptionsChanged();
        }
        Hint(T("action.audio_type"));

        // Row 3: Bound action summary + quick Apply
        var validCollection = collection is { } choice && choice.Id != Guid.Empty;
        var assigned = validCollection && collection?.Id == config.CollectionId;
        var effectiveTrack = actionTrack ?? state.Current ?? selected;
        var pulsarMode = state.Mode == PlaybackMode.Pulsar;
        var pulsarHasWork = actionId > 0 || draftMods.Count > 0 || modLinker.TrackedCount > 0;
        var ready = pulsarMode
            ? assigned && pulsarHasWork && publication == null && discovery == null && inspection == null
            : assigned && effectiveTrack != null && HasTemplate() && publication == null && discovery == null && inspection == null;
        var applyLbl = T("quick.apply");
        var applyW = ImGui.CalcTextSize(applyLbl).X + ImGui.GetStyle().FramePadding.X * 2;
        var infoW = MathF.Max(40 * G, width - applyW - spacing);
        var actionText = ActionName();
        var infoPos = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##q_action_info_hit", new Vector2(infoW, fh));
        var infoHover = !morphRendering && ImGui.IsItemHovered();
        MarqueeLabel(ImGui.GetID("##q_action_info_mq"), infoPos + new Vector2(0, fh * 0.5f), infoW,
            actionText, activeAnchored != null || (pulsarMode && modLinker.TrackedCount > 0) ? Highlight : (actionId > 0 ? Ink : Muted), infoHover, dragDt);
        var scdTip = scdPath.Trim();
        Hint(scdTip.Length > 0 ? $"{actionText}\n{scdTip}" : actionText);
        ImGui.SameLine(0, spacing);
        ImGui.BeginDisabled(!ready);
        if (Primary($"{applyLbl}##q_apply_action", applyW) && !morphRendering)
        {
            if (pulsarMode) ApplyPresetInPulsarMode(effectiveTrack);
            else if (effectiveTrack != null) EnableAnchoredAndTakeOver(effectiveTrack);
        }
        ImGui.EndDisabled();
        Hint(T(pulsarMode ? "action.apply_desc_pulsar" : actionId > 0 ? "action.apply_desc_trigger" : "action.apply_desc_manual"));

        // Row 4: Single-line status
        var statusText = state.Error is { Length: > 0 } err ? err
            : state.Status is { Length: > 0 } st ? st
            : !actionStatus.IsEmpty ? actionStatus.Resolve()
            : !queueStatus.IsEmpty ? queueStatus.Resolve()
            : "";
        if (statusText.Length > 0)
        {
            var statusCol = state.Error is { Length: > 0 } ? Warning : Muted;
            var lh = ImGui.GetTextLineHeight();
            var sPos = ImGui.GetCursorScreenPos();
            Label(sPos + new Vector2(0, lh * 0.5f), width, statusText, statusCol);
            ImGui.Dummy(new Vector2(width, lh));
            Hint(statusText);
        }
    }

    private void DrawQuickLyricsTab(float width)
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var fh = ImGui.GetFrameHeight();

        // Row 1: Compact side-by-side checkboxes (Honorific + Local preview)
        var enabled = config.HonorificEnabled;
        if (ImGui.Checkbox($"{T("quick.honorific_on")}##q_enable_hon", ref enabled) && !morphRendering)
        {
            config.HonorificEnabled = enabled;
            Save();
        }
        Hint(T("lyrics.enable_honorific"));
        ImGui.SameLine(0, MathF.Max(spacing, 6 * G));
        var preview = config.IncludeLocalPreview;
        if (ImGui.Checkbox($"{T("quick.local_preview")}##q_include_prev", ref preview) && !morphRendering)
        {
            config.IncludeLocalPreview = preview;
            Save();
        }
        Hint(T("lyrics.include_preview"));

        // Row 2: Display content combo
        var modeLbl = T("quick.display_mode");
        var advLbl = T("quick.advance_ms");
        var labelW = MathF.Min(width * 0.34f, MathF.Max(ImGui.CalcTextSize(modeLbl).X, ImGui.CalcTextSize(advLbl).X) + 4 * G);
        var ctrlW = MathF.Max(60 * G, width - labelW - spacing);
        var mode = (int)config.TitleMode;
        var rowPos = ImGui.GetCursorScreenPos();
        Label(rowPos + new Vector2(0, fh * 0.5f), labelW, modeLbl, Muted);
        ImGui.Dummy(new Vector2(labelW, fh));
        Hint(T("lyrics.display_mode"));
        ImGui.SameLine(0, spacing);
        if (Combo("##q_title_mode", ref mode, TitleModes(), ctrlW) && !morphRendering)
        {
            config.TitleMode = (Core.Lyrics.CaptionMode)mode;
            Save();
        }
        Hint(T("lyrics.display_mode"));

        // Row 3: Lyric advance ms
        var disableAdv = config.TitleMode == Core.Lyrics.CaptionMode.Song;
        ImGui.BeginDisabled(disableAdv);
        rowPos = ImGui.GetCursorScreenPos();
        Label(rowPos + new Vector2(0, fh * 0.5f), labelW, advLbl, Muted);
        ImGui.Dummy(new Vector2(labelW, fh));
        Hint($"{T("lyrics.advance_ms")}\n{T("lyrics.advance_hint")}");
        ImGui.SameLine(0, spacing);
        var advance = config.LyricAdvanceMs;
        ImGui.SetNextItemWidth(ctrlW);
        if (ImGui.InputInt("##q_lyric_advance", ref advance, 100, 1000) && !morphRendering)
        {
            config.LyricAdvanceMs = Math.Clamp(advance, -30000, 30000);
            Save();
        }
        Hint($"{T("lyrics.advance_ms")}\n{T("lyrics.advance_hint")}");
        ImGui.EndDisabled();

        // Row 4: Single-line preview / Honorific connection / error status
        var lh = ImGui.GetTextLineHeight();
        var sPos = ImGui.GetCursorScreenPos();
        if (state.Error is { Length: > 0 } err)
        {
            Label(sPos + new Vector2(0, lh * 0.5f), width, err, Warning);
            ImGui.Dummy(new Vector2(width, lh));
            Hint(err);
        }
        else if (titles.Superseded)
        {
            var resumeLbl = T("queue.resume_title_sync");
            var btnW = ImGui.CalcTextSize(resumeLbl).X + ImGui.GetStyle().FramePadding.X * 2;
            var textW = MathF.Max(30 * G, width - btnW - spacing);
            Label(sPos + new Vector2(0, fh * 0.5f), textW, titles.Connection, Warning);
            ImGui.Dummy(new Vector2(textW, fh));
            Hint(titles.Connection);
            ImGui.SameLine(0, spacing);
            if (ImGui.SmallButton($"{resumeLbl}##resume_sync_q") && !morphRendering)
                titles.ResumeSync();
        }
        else
        {
            var hasLivePreview = config.HonorificEnabled && titles.Preview != null;
            var lineText = hasLivePreview ? titles.Preview! : titles.Connection;
            Label(sPos + new Vector2(0, lh * 0.5f), width, lineText, hasLivePreview ? Highlight : Muted);
            ImGui.Dummy(new Vector2(width, lh));
            var previewTip = config.HonorificEnabled ? titles.Preview ?? T("queue.lyrics_waiting") : T("queue.lyrics_disabled");
            Hint($"{previewTip}\n{titles.Connection}");
        }
    }

    private static (string Title, string Artist) SongInfo(Track track)
    {
        if (track.Online != null) return (track.Title, track.Detail);
        var split = track.Title.IndexOf(" - ", StringComparison.Ordinal);
        return split > 0 && split + 3 < track.Title.Length
            ? (track.Title[(split + 3)..], track.Title[..split]) : (track.Title, "");
    }

    private static string SongName(Track track) => SongInfo(track).Title;

    private void DrawOnlineRow(Track song, int number, bool chosen, Action choose) =>
        TrackRow(song, number, chosen, song.LyricKey == state.Current?.LyricKey, choose, SongList.Online);

    private void TrackRow(Track track, int number, bool selected, bool playing, Action choose, SongList list,
        string? subtitle = null, float yOffset = 0f, bool isDragged = false, bool hideDragged = false)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var pos = ImGui.GetCursorScreenPos();
        var rowHeight = MathF.Floor(33 * G);
        var size = new Vector2(width, rowHeight);
        ImGui.PushID(number);
        ImGui.InvisibleButton("##track_row", size);
        ImGui.PopID();
        var visible = ImGui.IsItemVisible() || MathF.Abs(yOffset) > 0.5f;
        if (visible)
        {
            var draw = ImGui.GetWindowDrawList();
            var drawPos = pos + new Vector2(0, yOffset);
            if (isDragged)
            {
                if (!hideDragged)
                {
                    draw.AddRectFilled(drawPos, drawPos + size, ImGui.GetColorU32(WithAlpha(Accent, 0.10f)), 5 * G);
                    draw.AddRect(drawPos, drawPos + size, ImGui.GetColorU32(WithAlpha(Highlight, 0.25f)), 5 * G);
                }
            }
            else
            {
                if (selected || !morphRendering && !draggingTrack && ImGui.IsItemHovered())
                    draw.AddRectFilled(drawPos, drawPos + size, ImGui.GetColorU32(selected ? Tint : Raised), 5 * G);
                if (selected)
                    draw.AddRectFilled(drawPos + new Vector2(0, 5 * G), drawPos + new Vector2(3 * G, rowHeight - 5 * G), ImGui.GetColorU32(Accent), G);
                var start = drawPos + new Vector2(0, size.Y * 0.5f);
                if (playing) Bars(start + new Vector2(20 * G, 0), .72f);
                else Label(start + new Vector2(9 * G, 0), 47 * G, $"{number:00}", selected ? Highlight : Muted);
                var offset = (number < 1000 ? 42 : 60) * G;
                var (name, detail) = SongInfo(track);
                if (subtitle != null) detail = subtitle;
                var format = track.Online == null ? Path.GetExtension(track.Id).TrimStart('.').ToUpperInvariant() : "";
                var available = width - offset - (format.Length > 0 ? 60 : 5) * G;
                var titleWidth = detail.Length == 0 ? available : available * .55f;
                Label(start + new Vector2(offset, 0), titleWidth, name, playing ? Highlight : Ink);
                Label(start + new Vector2(offset + titleWidth + 8 * G, 0), available - titleWidth - 8 * G, detail, Muted);
                if (format.Length > 0) Label(start + new Vector2(width - 50 * G, 0), 50 * G, format, Muted);
            }
        }
        if (!morphRendering)
        {
            var songRow = new SongRow(track, list);
            TrackInput(songRow, choose);
            var action = list == SongList.Online ? T("library.row_action_online") : T("library.row_action_local");
            TrackHint(songRow, (track.Online == null ? track.Id : track.Title + "\n" + track.Detail) + "\n" + T("library.row_hint_suffix", action));
        }
    }

    private void DrawLibrary()
    {
        if (!morphRendering) drewLocal = true;
        ImGui.SameLine();
        ImGui.TextDisabled(T("common.track_count", tracks.Count));
        var importLbl = T("library.import_file");
        var scanLbl = T("library.scan_folder");
        var btnRoom = ImGui.CalcTextSize(importLbl).X + ImGui.CalcTextSize(scanLbl).X +
                      ImGui.GetStyle().FramePadding.X * 4 + ImGui.GetStyle().ItemSpacing.X + ImGui.GetStyle().WindowPadding.X + 4 * G;
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowWidth() - btnRoom));
        ImGui.BeginDisabled(import != null);
        if (ImGui.Button($"{importLbl}##import_file")) dialogs.OpenFileDialog(T("library.pick_audio_title"), FileFilter, (ok, path) => { if (ok) ImportFile(path); });
        ImGui.SameLine();
        if (ImGui.Button($"{scanLbl}##scan_folder")) dialogs.OpenFolderDialog(T("library.pick_folder_title"), (ok, path) => { if (ok) ImportFolder(path); });
        ImGui.EndDisabled();
        ImGui.Spacing();
        DrawFolderFilter();
        if (!libraryStatus.IsEmpty) ImGui.TextWrapped(libraryStatus.Resolve());
        if (tracks.Count == 0)
        {
            if (!morphRendering) localAnim.Reset();
            DrawEmptyFolder();
            return;
        }
        var pages = (tracks.Count + PageSize - 1) / PageSize;
        if (pages > 1)
        {
            if ((ImGui.SmallButton($"{T("common.prev_page")}##lib_prev") || !morphRendering && DragOverPageButton()) && page > 0) page--;
            ImGui.SameLine();
            ImGui.TextDisabled($"{page + 1} / {pages}");
            ImGui.SameLine();
            if ((ImGui.SmallButton($"{T("common.next_page")}##lib_next") || !morphRendering && DragOverPageButton()) && page + 1 < pages) page++;
        }
        var origin = ImGui.GetCursorScreenPos();
        var w = ImGui.GetContentRegionAvail().X;
        Label(origin + new Vector2(12, 17) * G, 24 * G, "#", Muted);
        Label(origin + new Vector2(42, 17) * G, 88 * G, T("library.col_title"), Muted);
        Label(origin + new Vector2(w * .55f - 6 * G, 17) * G, 88 * G, T("library.col_artist"), Muted);
        Label(origin + new Vector2(w - 55 * G, 17) * G, 55 * G, T("library.col_format"), Muted);
        ImGui.Dummy(new Vector2(0, 28 * G));
        ImGui.Separator();
        var childFlags = morphRendering ? ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav : ImGuiWindowFlags.None;
        if (ImGui.BeginChild($"##local_list_{page}", Vector2.Zero, false, childFlags))
        {
            if (morphRendering)
            {
                ImGui.SetScrollY(localListScrollY);
            }
            else if (resetLibraryScroll)
            {
                ImGui.SetScrollY(0);
                resetLibraryScroll = false;
            }
            var rowHeight = MathF.Floor(33 * G);
            var spacing = ImGui.GetStyle().ItemSpacing.Y;
            var stride = rowHeight + spacing;
            var contentLeft = ImGui.GetCursorScreenPos().X;
            var contentTop = ImGui.GetCursorScreenPos().Y;
            var listWidth = ImGui.GetContentRegionAvail().X;
            var viewMinY = ImGui.GetWindowPos().Y;
            var viewMaxY = viewMinY + ImGui.GetWindowHeight();
            var pageStart = page * PageSize;
            var pageEnd = Math.Min(tracks.Count, pageStart + PageSize);
            var pageCount = pageEnd - pageStart;
            var active = !morphRendering && draggingTrack && activeZone == DropZone.Center && pressedTrack is { List: SongList.Local } && pageCount > 0;
            int? fromInPage = null, insertSlot = null;
            if (active && pressedTrack is { } drag)
            {
                for (var i = pageStart; i < pageEnd; i++)
                    if (string.Equals(tracks[i].Id, drag.Track.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        fromInPage = i - pageStart;
                        break;
                    }
                var relY = ImGui.GetMousePos().Y - contentTop;
                insertSlot = fromInPage.HasValue
                    ? ListDragAnimation.ComputeSortSlot(relY, stride, pageCount)
                    : ListDragAnimation.ComputeInsertSlot(relY, stride, pageCount);
                localDrop = new(insertSlot.Value, fromInPage, pageStart, pageCount, contentTop, rowHeight, stride,
                    contentLeft, listWidth, viewMinY, viewMaxY);
            }

            if (!morphRendering) localAnim.BeginFrame();
            for (var i = pageStart; i < pageEnd; i++)
            {
                var track = tracks[i];
                var yOffset = morphRendering ? 0f : localAnim.StepItem(track.Id, ListDragAnimation.TargetOffset(i - pageStart, fromInPage, insertSlot, stride), dragDt);
                var isDragged = !morphRendering && draggingTrack && pressedTrack is { List: SongList.Local } d &&
                    string.Equals(d.Track.Id, track.Id, StringComparison.OrdinalIgnoreCase);
                TrackRow(track, i + 1, SameSelectedTrack(track, selected), track == (music.Current?.Track ?? state.Current), () =>
                {
                    selected = track;
                    actionTrack = null;
                }, SongList.Local, yOffset: yOffset, isDragged: isDragged, hideDragged: active);
                if (!morphRendering && revealSelection && SameSelectedTrack(track, selected))
                {
                    ImGui.SetScrollHereY(.5f);
                    revealSelection = false;
                }
            }
            if (!morphRendering)
            {
                localAnim.EndFrame(dragDt);
                var tail = localAnim.StepTail(active && fromInPage == null ? stride : 0f, dragDt);
                if (tail > 0.5f) ImGui.Dummy(new Vector2(0, tail));
                DrawInsertionSlot(localAnim, contentLeft, listWidth, localDrop);
                ScrollWhileDragging(SongList.Local);
                localListScrollY = ImGui.GetScrollY();
            }
        }
        ImGui.EndChild();
    }

    private void DrawRecent()
    {
        if (!morphRendering) drewRecent = true;
        ImGui.SameLine();
        if (ImGui.Button($"{T("recent.cache_settings_btn")}##open_cache_cfg")) { showCache = true; currentPage = Page.Settings; }
        var recent = OrderedRecent();
        ImGui.TextWrapped(T("recent.summary", cache.Status, recent.Count, config.MusicCacheLimit));
        var childFlags = morphRendering ? ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav : ImGuiWindowFlags.None;
        if (ImGui.BeginChild("##recent_list", Vector2.Zero, false, childFlags))
        {
            if (morphRendering) ImGui.SetScrollY(recentListScrollY);
            var rowHeight = MathF.Floor(33 * G);
            var spacing = ImGui.GetStyle().ItemSpacing.Y;
            var stride = rowHeight + spacing;
            var contentLeft = ImGui.GetCursorScreenPos().X;
            var contentTop = ImGui.GetCursorScreenPos().Y;
            var listWidth = ImGui.GetContentRegionAvail().X;
            var viewMinY = ImGui.GetWindowPos().Y;
            var viewMaxY = viewMinY + ImGui.GetWindowHeight();
            var active = !morphRendering && draggingTrack && activeZone == DropZone.Center && pressedTrack is { List: SongList.Recent } && recent.Count > 0;
            int? from = null, insertSlot = null;
            if (active && pressedTrack is { } drag)
            {
                for (var i = 0; i < recent.Count; i++)
                    if (string.Equals(recent[i].Track.LyricKey, drag.Track.LyricKey, StringComparison.OrdinalIgnoreCase))
                    {
                        from = i;
                        break;
                    }
                if (from.HasValue)
                {
                    insertSlot = ListDragAnimation.ComputeSortSlot(ImGui.GetMousePos().Y - contentTop, stride, recent.Count);
                    recentDrop = new(insertSlot.Value, from, 0, recent.Count, contentTop, rowHeight, stride,
                        contentLeft, listWidth, viewMinY, viewMaxY);
                }
            }

            if (!morphRendering) recentAnim.BeginFrame();
            for (int i = 0; i < recent.Count; i++)
            {
                var entry = recent[i];
                var track = entry.Track;
                var words = config.LyricFiles.ContainsKey(track.LyricKey) ? T("recent.badge_bound") : entry.HasLyrics ? T("recent.badge_lyrics") : T("recent.badge_audio");
                var yOffset = morphRendering ? 0f : recentAnim.StepItem(track.LyricKey, ListDragAnimation.TargetOffset(i, from, insertSlot, stride), dragDt);
                var isDragged = !morphRendering && draggingTrack && pressedTrack is { List: SongList.Recent } d &&
                    string.Equals(d.Track.LyricKey, track.LyricKey, StringComparison.OrdinalIgnoreCase);
                TrackRow(track, i + 1, SameSelectedTrack(track, selected), track.LyricKey == state.Current?.LyricKey,
                    () => { selected = track; actionTrack = null; }, SongList.Recent,
                    $"{words} · {track.Online?.Platform}", yOffset, isDragged, active);
            }
            if (!morphRendering)
            {
                recentAnim.EndFrame(dragDt);
                DrawInsertionSlot(recentAnim, contentLeft, listWidth, recentDrop);
                ScrollWhileDragging(SongList.Recent);
                recentListScrollY = ImGui.GetScrollY();
            }
        }
        ImGui.EndChild();
    }
}

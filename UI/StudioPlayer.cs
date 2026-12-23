using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private static string[] PlaybackModes() => [T("mode.local"), T("mode.anchored"), T("mode.pulsar")];
    private RectF? lastMainRect, lastMiniRect, pendingMainRect;
    private Vector2? pendingMiniPos;
    private bool pendingSwitchToMini, pendingSwitchToMain, focusMini, focusTransition;
    private readonly WindowModeTransition modeTransition = new();

    private readonly record struct PlayerSharedLayout(
        RectF CardRect,
        Vector2 CoverPos,
        Vector2 TitlePos,
        float TitleWidth,
        Vector2 BadgePos,
        float BadgeWidth,
        Vector2 BarStart,
        float BarLength,
        Vector2 ClockPos,
        float ClockWidth,
        Vector2 StatusPos,
        float StatusWidth,
        Vector2 PauseCenter,
        Vector2 NextCenter,
        Vector2 StopCenter,
        Vector2 ExpandCenter);

    private sealed class MiniWindow : Window
    {
        private readonly StudioWindow owner;

        public MiniWindow(StudioWindow owner) : base($"{T("window.mini")}###DJstudioMini")
        {
            this.owner = owner;
            Size = new Vector2(440, 82);
            SizeCondition = ImGuiCond.Always;
            Flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoResize |
                    ImGuiWindowFlags.NoScrollWithMouse;
            AllowClickthrough = AllowPinning = AllowBackgroundBlur = false;
            DisableFadeInFadeOut = DisableWindowSounds = true;
        }

        public override void PreDraw()
        {
            WindowName = $"{T("window.mini")}###DJstudioMini";
            Push(mini: true);
            if (owner.pendingMiniPos is { } pos)
            {
                ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
                owner.pendingMiniPos = null;
            }
            if (owner.focusMini)
            {
                owner.focusMini = false;
                ImGui.SetNextWindowFocus();
            }
        }

        public override void PostDraw() => Pop();

        public override void Draw()
        {
            var pos = ImGui.GetWindowPos();
            owner.lastMiniRect = new RectF(pos, pos + ImGui.GetWindowSize());
            owner.DrawPlayer(owner.playback.Snapshot(), true);
        }
    }

    // Real Window inside the same WindowSystem so ImGui focus stays inside DJstudio throughout the morph
    // and never leaks to background Dalamud windows (e.g. Plugin Installer).
    private sealed class TransitionWindow : Window
    {
        private readonly StudioWindow owner;

        public TransitionWindow(StudioWindow owner) : base($"{T("window.transition")}###DJstudioModeTransition")
        {
            this.owner = owner;
            Flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoSavedSettings |
                    ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking;
            AllowClickthrough = AllowPinning = AllowBackgroundBlur = RespectCloseHotkey = false;
            DisableFadeInFadeOut = DisableWindowSounds = true;
        }

        public override void PreDraw()
        {
            WindowName = $"{T("window.transition")}###DJstudioModeTransition";
            Push();
            ImGui.PushStyleColor(ImGuiCol.WindowBg, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
            var rect = owner.modeTransition.CurrentRect;
            var size = Vector2.Max(new Vector2(8f), rect.Size);
            ImGui.SetNextWindowPos(rect.Min, ImGuiCond.Always);
            ImGui.SetNextWindowSize(size, ImGuiCond.Always);
            if (owner.focusTransition)
            {
                owner.focusTransition = false;
                ImGui.SetNextWindowFocus();
            }
        }

        public override void PostDraw()
        {
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor(2);
            Pop();
        }

        public override void Draw() => owner.DrawTransitionBody(ImGui.GetWindowDrawList());
    }

    private void SwitchToMini()
    {
        if (pendingSwitchToMini || modeTransition.Active && modeTransition.Destination == WindowModeTransition.Target.Mini) return;
        CloseLyricPreview(immediate: true);
        pressedTrack = null;
        pressedTipRect = null;
        pressedTipText = "";
        draggingTrack = false;
        bubbleAnim.Cancel();
        CancelAllCombos();
        CancelFloatingOverlays();
        pendingSwitchToMini = true;
    }

    private void BeginMiniMorph()
    {
        var display = ImGui.GetIO().DisplaySize;
        var mainRect = lastMainRect ?? RectF.CenteredAt(display * 0.5f, new Vector2(888, 570) * G, Vector2.Zero, display);
        var targetMini = lastMiniRect ?? WindowModeTransition.DefaultMiniRect(mainRect, new Vector2(440, 82) * G, display);
        if (lastMiniRect == null) pendingMiniPos = targetMini.Min;
        DisableWindowSounds = true;
        IsOpen = false;
        Mini.IsOpen = false;
        Transition.IsOpen = true;
        focusTransition = true;
        modeTransition.Start(WindowModeTransition.Target.Mini, mainRect, targetMini);
    }

    private void SwitchToMain()
    {
        if (pendingSwitchToMini)
        {
            pendingSwitchToMini = false;
            return;
        }
        CancelFloatingOverlays();
        var display = ImGui.GetIO().DisplaySize;
        var mainSize = new Vector2(888, 570) * G;
        var miniSize = new Vector2(440, 82) * G;
        var miniRect = lastMiniRect ?? (modeTransition.Active ? modeTransition.MiniRect
            : lastMainRect is { } knownMain ? WindowModeTransition.DefaultMiniRect(knownMain, miniSize, display)
            : RectF.CenteredAt(display * 0.5f, miniSize, Vector2.Zero, display));
        var targetMain = lastMainRect ?? WindowModeTransition.DefaultMainRect(miniRect, mainSize, display);
        if (lastMainRect == null) pendingMainRect = targetMain;
        DisableWindowSounds = true;
        IsOpen = false;
        Mini.IsOpen = false;
        Transition.IsOpen = true;
        focusTransition = true;
        modeTransition.Start(WindowModeTransition.Target.Main, miniRect, targetMain);
    }

    private static PlayerSharedLayout ComputePlayerLayout(RectF winRect, bool mini, bool showPause, float badgeWidth, float clockWidth)
    {
        var gap = MathF.Round(6 * G);
        var start = mini ? winRect.Min : new Vector2(winRect.Min.X, winRect.Max.Y - MathF.Round(88 * G));
        var width = winRect.Size.X;
        var midOffset = (mini ? 41 : 44) * G;
        var midY = start.Y + midOffset;
        var coverSize = 54 * G;
        var coverPos = new Vector2(start.X + (mini ? 12 : 18) * G, midY - coverSize * 0.5f);
        var controls = width - (mini ? 43 : 148) * G;
        var next = controls - 84 * G;
        var left = (mini ? 78 : 86) * G;
        var textEnd = mini ? next - (showPause ? 46 : 7) * G : Math.Min(width * .30f, 315 * G);
        var titleSpan = textEnd - left;
        var titlePos = new Vector2(start.X + left, midY - 12 * G);
        var titleWidth = mini ? titleSpan - badgeWidth - 6 * G : titleSpan - 8 * G;
        var badgePos = titlePos + new Vector2(titleSpan - badgeWidth, 0);
        var timeX = mini ? left : textEnd + 6 * G;
        var timeWidth = mini ? titleSpan : next - timeX - (showPause ? 64 : 22) * G;
        var timeOrigin = new Vector2(start.X + timeX, midY + (mini ? 4 : -30) * G);
        var barStart = new Vector2(timeOrigin.X, timeOrigin.Y + (mini ? 10 : 31) * G);
        var barLength = mini ? timeWidth - clockWidth - 10 * G : timeWidth;
        var clockPos = timeOrigin + new Vector2(timeWidth - clockWidth, (mini ? 10 : 11) * G);
        var statusPos = timeOrigin + new Vector2(0, 10 * G);
        var cardRect = mini ? winRect : new RectF(new(winRect.Min.X + gap, start.Y + gap), new(winRect.Max.X - gap, winRect.Max.Y - gap));
        return new(
            cardRect,
            coverPos,
            titlePos,
            MathF.Max(0f, titleWidth),
            badgePos,
            badgeWidth,
            barStart,
            MathF.Max(0f, barLength),
            clockPos,
            clockWidth,
            statusPos,
            MathF.Max(0f, timeWidth),
            new(start.X + next - 41 * G + 17 * G, midY),
            new(start.X + next + 18 * G, midY),
            new(start.X + next + 43 * G + 17 * G, midY),
            new(start.X + controls + 16 * G, midY));
    }

    private void DrawTransitionBody(ImDrawListPtr draw)
    {
        if (!modeTransition.Active) return;

        var rect = modeTransition.CurrentRect;
        var size = rect.Size;
        if (size.X <= 4f || size.Y <= 4f) return;

        var snapshot = playback.Snapshot();
        state = snapshot;
        var anchored = snapshot.Mode == PlaybackMode.Anchored;
        var sending = snapshot.Mode == PlaybackMode.Pulsar;
        var localPos = playback.LocalPosition();
        var external = snapshot.External ? pulsar.External : null;
        var game = sending || localPos != null || snapshot.Interrupted ? null : music.Current;
        var active = game != null ? game.Value.Track : snapshot.Current;
        var preview = !sending && game == null && snapshot.Current == null && currentPage == Page.Local ? localSelection : null;
        var title = external is { Title.Length: > 0 } ? external.Title : game?.Title ??
            (active != null ? SongName(active) : preview != null ? SongName(preview) : T("common.not_playing"));
        var mode = PlaybackModes()[(int)snapshot.Mode];
        var detail = game != null ? T("player.character_music") : preview != null ? T("player.selected_idle") : mode;
        if (anchored && activeAnchored != null && (game == null || game.Value.Track != null))
            detail += " · " + AnchoredDisplayName(activeAnchored);
        if (snapshot.Interrupted) detail = T("player.anchored_paused");
        else if (sending) detail = T(snapshot.External ? "player.pulsar_beefweb" : "player.pulsar_queue");
        else if (snapshot.State == PlaybackState.Paused && game == null) detail = T("player.preview_paused");
        var status = sending ? pulsar.CommandError ?? pulsar.Status : game != null ? T("player.character_music") : snapshot.State switch
        {
            PlaybackState.Loading => T(anchored ? "player.applying_replace" : "player.preparing_audio"),
            PlaybackState.Paused => T(anchored ? "player.waiting_replay" : "player.preview_paused"),
            PlaybackState.Playing => anchored ? music.Status ?? T("player.waiting_char_music") : T("player.previewing"),
            _ => music.Status ?? (snapshot.Entries.Length > 0 ? T("player.waiting_head") : preview == null ? T("player.waiting_play") : T("player.selected_idle")),
        };
        var showPause = snapshot.ShowPause;
        var paused = external != null ? !external.Playing : snapshot.State == PlaybackState.Paused;
        var pauseEnabled = external != null ? !pulsar.Busy && external.Duration > 0 : snapshot.CanPause;
        var hasNext = snapshot.HasNext;
        var nextEnabled = external != null ? !pulsar.Busy : hasNext;
        var stopEnabled = external != null ? !pulsar.Busy : snapshot.Current != null;

        var pos = game != null ? game.Value.Position : external?.Position ?? localPos?.Seconds;
        var total = game != null ? game.Value.Timing?.Duration : external?.Duration ?? localPos?.Duration;
        var validTime = total > 0 && double.IsFinite(total.Value) && pos.HasValue && double.IsFinite(pos.Value);
        var clock = $"{MusicTimelineView.Clock(pos)} / {MusicTimelineView.Clock(total)}";
        var clockWidth = ImGui.CalcTextSize(clock).X + 2 * G;
        var badgeWidth = ImGui.CalcTextSize(mode).X + 4 * G;

        var mainLayout = ComputePlayerLayout(modeTransition.MainRect, mini: false, showPause, badgeWidth, clockWidth);
        var miniLayout = ComputePlayerLayout(modeTransition.MiniRect, mini: true, showPause, badgeWidth, clockWidth);

        var k = modeTransition.MiniBlend;
        var mainAlpha = modeTransition.MainContentAlpha;
        var rounding = float.Lerp(7 * G, 8 * G, k);
        var bg = Vector4.Lerp(MainWindowBg, MiniWindowBg, k);
        var cardRect = RectF.Lerp(mainLayout.CardRect, miniLayout.CardRect, k);

        // Outer window container morphing cleanly between main window and mini player.
        draw.AddRectFilled(rect.Min, rect.Max, ImGui.GetColorU32(bg), rounding);

        // Real main upper panels fade in/out simultaneously while the window expands or shrinks,
        // laid out at fixed MainRect dimensions (no reflow/squashing) and clipped cleanly above the player card.
        var upperClipTop = rect.Min.Y + 1f;
        var upperClipBottom = MathF.Min(rect.Max.Y - 1f, cardRect.Min.Y);
        var upperClipH = upperClipBottom - upperClipTop;
        var upperClipW = rect.Size.X - 2f;
        if (mainAlpha > 0.005f && upperClipH > 2f && upperClipW > 4f)
        {
            var mainSize = modeTransition.MainRect.Size;
            var panelOrigin = new Vector2(MathF.Round(rect.Min.X + (rect.Size.X - mainSize.X) * 0.5f), MathF.Round(rect.Min.Y));
            ImGui.SetCursorScreenPos(new Vector2(rect.Min.X + 1f, upperClipTop));
            ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.Border, Edge);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * mainAlpha);
            if (ImGui.BeginChild("##MorphUpperClip", new Vector2(upperClipW, upperClipH), false,
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav))
            {
                DrawMainPanels(panelOrigin, mainSize, disablePanels: false, morphPreview: true);
            }
            ImGui.EndChild();
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor(2);
        }

        draw.PushClipRect(rect.Min, rect.Max, true);

        // Shared player card surface (merges seamlessly into the mini player background).
        var cardAlpha = 1f - k;
        if (cardAlpha > 0.01f)
        {
            draw.AddRectFilled(cardRect.Min, cardRect.Max, ImGui.GetColorU32(WithAlpha(Card, cardAlpha)), CardRadius);
            draw.AddRect(cardRect.Min, cardRect.Max, ImGui.GetColorU32(WithAlpha(Edge, Edge.W * cardAlpha)), CardRadius);
        }

        // 1. Real album cover (or matching built-in bars) gliding between exact player coordinates.
        var coverPos = Vector2.Lerp(mainLayout.CoverPos, miniLayout.CoverPos, k);
        cover.DrawTo(draw, coverPos, 54 * G);

        // 2. Real track title and fading main-only detail subtitle.
        var titlePos = Vector2.Lerp(mainLayout.TitlePos, miniLayout.TitlePos, k);
        var titleWidth = float.Lerp(mainLayout.TitleWidth, miniLayout.TitleWidth, k);
        if (titleWidth > 4 * G)
        {
            Label(draw, titlePos, titleWidth, title, Ink);
            if (mainAlpha > 0.01f)
                Label(draw, titlePos + new Vector2(0, 25 * G), titleWidth, detail, WithAlpha(Muted, mainAlpha));
        }

        // 3. Real playback progress bar, real clock text, and fading main-only lyric pill / scale ticks.
        var barStart = Vector2.Lerp(mainLayout.BarStart, miniLayout.BarStart, k);
        var barLength = float.Lerp(mainLayout.BarLength, miniLayout.BarLength, k);
        var clockPos = Vector2.Lerp(mainLayout.ClockPos, miniLayout.ClockPos, k);
        var trackAlpha = validTime ? 1f : Math.Clamp(1f - k * 1.6f, 0f, 1f);
        if (trackAlpha > 0.01f)
        {
            Label(draw, clockPos, clockWidth, clock, WithAlpha(Ink, trackAlpha));
            if (barLength > 8 * G)
            {
                var h = 2 * G;
                draw.AddRectFilled(new(barStart.X, barStart.Y - h), new(barStart.X + barLength, barStart.Y + h),
                    ImGui.GetColorU32(WithAlpha(Edge, Edge.W * trackAlpha)), h);
                if (validTime)
                {
                    var cursor = barStart.X + barLength * (float)Math.Clamp(pos!.Value / total!.Value, 0, 1);
                    draw.AddRectFilled(new(barStart.X, barStart.Y - h), new(cursor, barStart.Y + h), ImGui.GetColorU32(Accent), h);
                    draw.AddRectFilled(new(cursor - G, barStart.Y - 5 * G), new(cursor + G, barStart.Y + 5 * G), ImGui.GetColorU32(Ink), G);
                }
            }
        }
        if (mainAlpha > 0.01f && barLength > 8 * G)
        {
            var timeOrigin = barStart - new Vector2(0, 31 * G);
            var loop = game?.Timing?.LoopEnd != null;
            var pillAvail = barLength - clockWidth - 6 * G;
            if (pillAvail > 44 * G)
            {
                var lyricText = GetTimelineLyricCaption(status);
                var caption = string.IsNullOrWhiteSpace(lyricText) ? (loop ? T("common.loop") : status) : lyricText;
                MusicTimelineView.DrawLyricPillVisual(draw, timeOrigin, pillAvail, caption, lyricPreviewOpen, lyricHovered: false, mainAlpha);
            }
            else if (pillAvail > 8 * G)
            {
                Label(draw, timeOrigin + new Vector2(0, 11 * G), pillAvail, loop ? T("common.loop") : status, WithAlpha(Muted, mainAlpha));
            }
            if (validTime)
                MusicTimelineView.DrawScaleTicks(draw, timeOrigin, barLength, barStart.Y, game, total!.Value, mainAlpha);
        }

        // Main-only right-side mode & playback order selectors fade smoothly alongside the main panels.
        if (mainAlpha > 0.01f)
            DrawModeSelectorsVisual(draw, snapshot, rect, (cardRect.Min.Y + cardRect.Max.Y) * 0.5f, mainAlpha);

        // Mini-only real controls fade smoothly into exact final coordinates so the handoff never flickers.
        var miniOnlyAlpha = MotionCurve.EaseOut(Math.Clamp((k - 0.55f) / 0.45f, 0f, 1f));
        if (miniOnlyAlpha > 0.01f)
        {
            var miniOffset = rect.Min - modeTransition.MiniRect.Min;
            Label(draw, miniLayout.BadgePos + miniOffset, miniLayout.BadgeWidth, mode, WithAlpha(Highlight, miniOnlyAlpha));
            Icon(draw, FontAwesomeIcon.Expand, miniLayout.ExpandCenter + miniOffset, WithAlpha(Muted, miniOnlyAlpha));
            if (!validTime && miniLayout.StatusWidth > 8 * G)
                Label(draw, miniLayout.StatusPos + miniOffset, miniLayout.StatusWidth, status, WithAlpha(Muted, miniOnlyAlpha));
        }

        // 4. Real shared playback buttons (pause/play, next, stop) gliding between exact coordinates.
        // Match IconButton's exact enabled/primary color rule so disabled buttons stay dim and never light up purple.
        static void DrawSharedRoundButton(ImDrawListPtr dl, Vector2 center, float radius, FontAwesomeIcon icon, bool primary, bool enabled)
        {
            var fill = primary && enabled ? Accent : Raised;
            var alpha = enabled ? 1f : ImGui.GetStyle().DisabledAlpha;
            dl.AddCircleFilled(center, radius, ImGui.GetColorU32(WithAlpha(fill, fill.W * alpha)));
            Icon(dl, icon, center, WithAlpha(Ink, alpha));
        }
        if (showPause)
            DrawSharedRoundButton(draw, Vector2.Lerp(mainLayout.PauseCenter, miniLayout.PauseCenter, k), 17 * G,
                paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, primary: false, pauseEnabled);
        DrawSharedRoundButton(draw, Vector2.Lerp(mainLayout.NextCenter, miniLayout.NextCenter, k), 18 * G,
            FontAwesomeIcon.StepForward, primary: true, nextEnabled);
        DrawSharedRoundButton(draw, Vector2.Lerp(mainLayout.StopCenter, miniLayout.StopCenter, k), 17 * G,
            FontAwesomeIcon.Stop, primary: false, stopEnabled);

        draw.PopClipRect();
        draw.AddRect(rect.Min, rect.Max, ImGui.GetColorU32(Edge), rounding);
    }

    private void DrawPlayer(PlaybackSnapshot snapshot, bool mini)
    {
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var anchored = snapshot.Mode == PlaybackMode.Anchored;
        var sending = snapshot.Mode == PlaybackMode.Pulsar;
        var local = playback.LocalPosition();
        var external = snapshot.External ? pulsar.External : null;
        var game = sending || local != null || snapshot.Interrupted ? null : music.Current;
        var active = game != null ? game.Value.Track : snapshot.Current;
        var preview = !sending && game == null && snapshot.Current == null && currentPage == Page.Local ? localSelection : null;
        var title = external is { Title.Length: > 0 } ? external.Title : game?.Title ??
            (active != null ? SongName(active) : preview != null ? SongName(preview) : T("common.not_playing"));
        var mode = PlaybackModes()[(int)snapshot.Mode];
        var detail = game != null ? T("player.character_music") : preview != null ? T("player.selected_idle") : mode;
        if (anchored && activeAnchored != null && (game == null || game.Value.Track != null))
            detail += " · " + AnchoredDisplayName(activeAnchored);
        if (snapshot.Interrupted) detail = T("player.anchored_paused");
        else if (sending) detail = T(snapshot.External ? "player.pulsar_beefweb" : "player.pulsar_queue");
        else if (snapshot.State == PlaybackState.Paused && game == null) detail = T("player.preview_paused");
        var status = sending ? pulsar.CommandError ?? pulsar.Status : game != null ? T("player.character_music") : snapshot.State switch
        {
            PlaybackState.Loading => T(anchored ? "player.applying_replace" : "player.preparing_audio"),
            PlaybackState.Paused => T(anchored ? "player.waiting_replay" : "player.preview_paused"),
            PlaybackState.Playing => anchored ? music.Status ?? T("player.waiting_char_music") : T("player.previewing"),
            _ => music.Status ?? (snapshot.Entries.Length > 0 ? T("player.waiting_head") : preview == null ? T("player.waiting_play") : T("player.selected_idle")),
        };
        var mid = (mini ? 41 : 44) * G;
        var size = 54 * G;
        var coverPos = start + new Vector2((mini ? 12 : 18) * G, mid - size / 2);
        ImGui.SetCursorScreenPos(coverPos);
        var artwork = active ?? preview;
        if (game == null && artwork?.Online != null && snapshot.State == PlaybackState.Loading) artwork = null;
        cover.Draw(artwork, external?.Path ?? game?.SourceFile, size, lyricToggleHint: !mini);
        if (!mini && ImGui.IsItemHovered() && !AnyComboVisible && !IsContextMenuOpen)
        {
            var coverDraw = ImGui.GetWindowDrawList();
            var coverEnd = coverPos + new Vector2(size);
            coverDraw.AddRectFilled(coverPos, coverEnd, ImGui.GetColorU32(new Vector4(0.08f, 0.08f, 0.11f, 0.56f)), CardRadius);
            coverDraw.AddRect(coverPos, coverEnd, ImGui.GetColorU32(WithAlpha(Highlight, 0.72f)), CardRadius);
            Icon(coverDraw, lyricPreviewOpen ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronUp,
                coverPos + new Vector2(size * 0.5f, size * 0.36f), Ink);
            var coverTag = T(lyricPreviewOpen ? "player.cover_collapse" : "player.cover_lyrics");
            var coverTagW = ImGui.CalcTextSize(coverTag).X;
            Label(coverDraw, new Vector2(coverPos.X + (size - coverTagW) * 0.5f, coverPos.Y + size * 0.72f), size, coverTag, Highlight);
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                ToggleLyricPreview();
        }
        var controls = width - (mini ? 43 : 148) * G;
        var next = controls - 84 * G;
        var left = (mini ? 78 : 86) * G;
        var showPause = snapshot.ShowPause;
        var textEnd = mini ? next - (showPause ? 46 : 7) * G : Math.Min(width * .30f, 315 * G);
        var titleWidth = textEnd - left;
        var titleStart = start + new Vector2(left, mid - 12 * G);
        if (mini)
        {
            var badgeWidth = ImGui.CalcTextSize(mode).X + 4 * G;
            Label(titleStart, titleWidth - badgeWidth - 6 * G, title, Ink);
            Label(titleStart + new Vector2(titleWidth - badgeWidth, 0), badgeWidth, mode, Highlight);
        }
        else
        {
            Label(titleStart, titleWidth - 8 * G, title, Ink);
            Label(titleStart + new Vector2(0, 25) * G, titleWidth - 8 * G, detail, Muted);
        }
        ImGui.SetCursorScreenPos(start + new Vector2(left, mid - 24 * G));
        ImGui.Dummy(new Vector2(titleWidth, (mini ? 25 : 48) * G));
        Hint($"{title}\n{detail}\n{status}" + (activeAnchored == null ? "" : $"\n{activeAnchored.ScdPath} · Audio {activeAnchored.AudioIndex}"));
        var timeX = mini ? left : textEnd + 6 * G;
        var timeWidth = mini ? titleWidth : next - timeX - (showPause ? 64 : 22) * G;
        ImGui.SetCursorScreenPos(start + new Vector2(timeX, mid + (mini ? 4 : -30) * G));
        if (mini && snapshot.Error is { Length: > 0 } error)
        {
            Label(ImGui.GetCursorScreenPos() + new Vector2(0, 10 * G), timeWidth, error, Warning);
            ImGui.Dummy(new Vector2(timeWidth, 20 * G));
            Hint(error);
        }
        else
        {
            var canSeek = external != null ? !pulsar.Busy && external.Path != null : local?.CanSeek == true;
            var target = MusicTimelineView.Draw(timeWidth, game, external?.Position ?? local?.Seconds, external?.Duration ?? local?.Duration,
                status, mini, canSeek ? (external != null ? $"external{external.Epoch}" : $"local{local!.Id}") : null,
                1f,
                lyricButtonText: mini ? null : GetTimelineLyricCaption(status),
                lyricOpen: !mini && lyricPreviewOpen,
                onLyricToggle: mini ? null : ToggleLyricPreview);
            if (target.HasValue)
            {
                if (external != null) pulsar.Control("seek", external.Epoch, target);
                else if (local != null) _ = playback.SeekAsync(local.Id, target.Value);
            }
        }
        if (showPause)
        {
            ImGui.SetCursorScreenPos(start + new Vector2(next - 41 * G, mid - 17 * G));
            var paused = external != null ? !external.Playing : snapshot.State == PlaybackState.Paused;
            var hint = snapshot.Interrupted ? T("player.btn_replay_action") : paused ? T("player.btn_resume") : T("player.btn_pause");
            if (IconButton("play_pause", paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, hint, 34,
                enabled: external != null ? !pulsar.Busy && external.Duration > 0 : snapshot.CanPause, round: true))
            {
                if (external != null) pulsar.Control(paused ? "play" : "pause", external.Epoch);
                else playback.TogglePause(snapshot.RunId);
            }
        }
        ImGui.SetCursorScreenPos(start + new Vector2(next, mid - 18 * G));
        var hasNext = snapshot.HasNext;
        if (IconButton("next_track", FontAwesomeIcon.StepForward, external != null ? T("player.btn_next_fb") : !hasNext ? T("player.btn_no_next") :
            snapshot.Current == null ? T("player.btn_play_head") : T("player.btn_next"), 36, true, external != null ? !pulsar.Busy : hasNext, true))
        {
            if (external != null) pulsar.Control("next", external.Epoch);
            else playback.Next(snapshot.RunId);
        }
        ImGui.SetCursorScreenPos(start + new Vector2(next + 43 * G, mid - 17 * G));
        if (IconButton("stop_play", FontAwesomeIcon.Stop, anchored ? T("player.btn_stop_anchored") : external != null ? T("player.btn_stop_fb") : T("player.btn_stop"), 34,
            enabled: external != null ? !pulsar.Busy : snapshot.Current != null, round: true))
        {
            if (external != null) pulsar.Control("stop", external.Epoch);
            else playback.Stop(snapshot.RunId);
        }
        if (mini)
        {
            ImGui.SetCursorScreenPos(start + new Vector2(controls, mid - 16 * G));
            if (IconButton("expand_main", FontAwesomeIcon.Expand, T("player.btn_expand"), 32)) pendingSwitchToMain = true;
        }
        else
        {
            DrawModeSelectors(snapshot, start, width, mid);
        }
    }
}

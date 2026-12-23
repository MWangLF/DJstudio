using System.Numerics;
using Dalamud.Bindings.ImGui;
using DJstudio.Core.Playback;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal static class MusicTimelineView
{
    internal static string Clock(double? value) => value is double t ? $"{(int)(t / 60):00}:{(int)(t % 60):00}" : "--:--";

    internal static double? Draw(float width, MusicTimeline? game, double? seconds, double? duration, string status, bool compact, string? seekId, float detailAlpha = 1f,
        string? lyricButtonText = null, bool lyricOpen = false, Action? onLyricToggle = null)
    {
        var origin = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var pos = game != null ? game.Value.Position : seconds;
        var total = game != null ? game.Value.Timing?.Duration : duration;
        var clock = $"{Clock(pos)} / {Clock(total)}";
        var clockWidth = ImGui.CalcTextSize(clock).X + 2 * G;
        var clockPoint = origin + new Vector2(width - clockWidth, compact ? 10 * G : 11 * G);
        var loop = game?.Timing?.LoopEnd != null;
        var valid = total > 0 && double.IsFinite(total.Value) && pos.HasValue && double.IsFinite(pos.Value);
        var lyricHovered = false;
        if (!compact && detailAlpha > 0.01f)
        {
            var avail = width - clockWidth - 6 * G;
            if (onLyricToggle != null && avail > 44 * G)
            {
                var caption = string.IsNullOrWhiteSpace(lyricButtonText) ? (loop ? T("common.loop") : status) : lyricButtonText;
                var (pillMin, pillSize) = MeasureLyricPill(origin, avail, caption);

                ImGui.SetCursorScreenPos(pillMin);
                if (ImGui.InvisibleButton("##TimelineLyricToggle", pillSize))
                    onLyricToggle();
                lyricHovered = ImGui.IsItemHovered();

                DrawLyricPillVisual(draw, origin, avail, caption, lyricOpen, lyricHovered, detailAlpha);

                if (lyricHovered && !AnyComboVisible && !IsContextMenuOpen)
                    ShowTooltip(T(lyricOpen ? "timeline.click_collapse" : "timeline.click_expand"));
            }
            else
            {
                Label(origin + new Vector2(0, 11 * G), width - clockWidth - 5 * G, loop ? T("common.loop") : status, WithAlpha(Muted, detailAlpha));
            }
        }
        if (!compact || valid) Label(clockPoint, clockWidth, clock, Ink);
        else Label(origin + new Vector2(0, 10 * G), width, status, Muted);
        var length = compact ? width - clockWidth - 10 * G : width;
        var y = origin.Y + (compact ? 10 : 31) * G;
        var interactive = seekId != null && game == null && valid && length > 8 * G;
        double? target = null;
        if (interactive)
        {
            ImGui.SetCursorScreenPos(new(origin.X, y - 9 * G));
            ImGui.InvisibleButton("##seek" + seekId, new Vector2(length, 18 * G));
            var hover = Math.Clamp((ImGui.GetMousePos().X - origin.X) / length, 0, 1) * total!.Value;
            if ((ImGui.IsItemActive() || ImGui.IsItemHovered()) && !AnyComboVisible && !IsContextMenuOpen)
                ShowTooltip(T("timeline.seek_tip", Clock(hover), status));
            if (ImGui.IsItemActive()) pos = hover;
            if (ImGui.IsItemDeactivated() && ImGui.IsMouseReleased(ImGuiMouseButton.Left)) target = hover;
        }
        var h = 2 * G;
        var fill = ImGui.GetColorU32(Accent);
        float X(double t) => origin.X + length * (float)Math.Clamp(t / total!.Value, 0, 1);
        if (length > 8 * G && (valid || !compact))
        {
            draw.AddRectFilled(new(origin.X, y - h), new(origin.X + length, y + h), ImGui.GetColorU32(Edge), h);
            if (valid)
            {
                var cursor = X(pos!.Value);
                draw.AddRectFilled(new(origin.X, y - h), new(cursor, y + h), fill, h);
                draw.AddRectFilled(new(cursor - G, y - 5 * G), new(cursor + G, y + 5 * G), ImGui.GetColorU32(Ink), G);
                if (!compact && detailAlpha > 0.01f)
                    DrawScaleTicks(draw, origin, length, y, game, total!.Value, detailAlpha);
            }
        }
        if (interactive) return target;
        ImGui.SetCursorScreenPos(compact ? origin : new Vector2(origin.X, origin.Y + 22 * G));
        ImGui.Dummy(new Vector2(width, (compact ? 20 : 40) * G));
        if (!lyricHovered && ImGui.IsItemHovered() && game is { } track && !AnyComboVisible && !IsContextMenuOpen)
        {
            var lines = new List<string> { T("timeline.char_header", track.Title) };
            if (track.Timing is { } timing)
            {
                lines.Add(T("timeline.game_pos", track.Position, timing.AudioIndex));
                if (loop) lines.Add(T("timeline.loop_range", timing.LoopStart, timing.LoopEnd));
            }
            else lines.Add(T("timeline.no_timing"));
            if (track.CuePath != null) lines.Add($"{track.CuePath} · Sound {track.SoundIndex}");
            if (track.CueFrame.HasValue) lines.Add(T("timeline.cue_frame", track.CueFrame));
            ShowTooltip(string.Join('\n', lines));
        }
        else if (!lyricHovered) Hint(status);
        return null;
    }

    private static (Vector2 Min, Vector2 Size) MeasureLyricPill(Vector2 origin, float avail, string caption)
    {
        var badgeW = 18 * G;
        var textW = ImGui.CalcTextSize(caption).X;
        var pillW = Math.Clamp(badgeW + textW + 18 * G, MathF.Min(avail, 52 * G), avail);
        var pillH = 20 * G;
        return (origin + new Vector2(0, 1 * G), new Vector2(pillW, pillH));
    }

    internal static void DrawLyricPillVisual(ImDrawListPtr draw, Vector2 origin, float avail, string caption, bool lyricOpen, bool lyricHovered, float detailAlpha)
    {
        if (avail <= 44 * G || detailAlpha <= 0.01f) return;
        var badgeW = 18 * G;
        var (pillMin, pillSize) = MeasureLyricPill(origin, avail, caption);
        var pillMax = pillMin + pillSize;

        var bg = lyricOpen ? Tint : lyricHovered ? Hover : Raised;
        var border = lyricOpen ? Highlight : lyricHovered ? WithAlpha(Highlight, 0.72f) : Edge;
        draw.AddRectFilled(pillMin, pillMax, ImGui.GetColorU32(WithAlpha(bg, bg.W * detailAlpha)), 4 * G);
        draw.AddRect(pillMin, pillMax, ImGui.GetColorU32(WithAlpha(border, border.W * detailAlpha)), 4 * G);

        var badgeMin = pillMin + new Vector2(3 * G, 2.5f * G);
        var badgeMax = new Vector2(badgeMin.X + badgeW, pillMax.Y - 2.5f * G);
        var badgeBg = lyricOpen ? Accent : Tint;
        draw.AddRectFilled(badgeMin, badgeMax, ImGui.GetColorU32(WithAlpha(badgeBg, detailAlpha)), 3 * G);
        var badgeText = T("timeline.badge_lyric");
        var badgeTextW = ImGui.CalcTextSize(badgeText).X;
        Label(draw, new Vector2(badgeMin.X + (badgeW - badgeTextW) * 0.5f, (badgeMin.Y + badgeMax.Y) * 0.5f),
            badgeW, badgeText, WithAlpha(lyricOpen ? Ink : Highlight, detailAlpha));

        var textX = badgeMax.X + 5 * G;
        var maxTextW = MathF.Max(8 * G, pillMax.X - textX - 6 * G);
        Label(draw, new Vector2(textX, pillMin.Y + pillSize.Y * 0.5f), maxTextW, caption,
            WithAlpha(lyricOpen || lyricHovered ? Ink : Muted, detailAlpha));
    }

    internal static void DrawScaleTicks(ImDrawListPtr draw, Vector2 origin, float length, float y, MusicTimeline? game, double total, float detailAlpha)
    {
        if (length <= 8 * G || total <= 0 || !double.IsFinite(total) || detailAlpha <= 0.01f) return;
        var muted = ImGui.GetColorU32(WithAlpha(Muted, detailAlpha));
        float X(double t) => origin.X + length * (float)Math.Clamp(t / total, 0, 1);
        if (game?.Timing is { LoopStart: double a, LoopEnd: double b } && b > a)
            draw.AddLine(new(X(a), y - 5 * G), new(X(b), y - 5 * G), ImGui.GetColorU32(WithAlpha(Accent, detailAlpha)));
        var label = ImGui.CalcTextSize(Clock(total)).X;
        var minStep = Math.Max(1, (label + 28 * G) / length * total);
        double step = Math.Ceiling(minStep);
        ReadOnlySpan<int> steps = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800];
        foreach (var candidate in steps) if (candidate >= minStep) { step = candidate; break; }
        for (int i = 0; i * step / 5 < total; i++)
        {
            var t = i * step / 5;
            var x = X(t);
            var major = i % 5 == 0;
            draw.AddLine(new(x, y + 5 * G), new(x, y + (major ? 10 : 7) * G), muted);
            if (major && x + label * 1.65f < origin.X + length)
                draw.AddText(new(Math.Max(origin.X, x - label / 2), y + 12 * G), muted, Clock(t));
        }
        draw.AddText(new(origin.X + length - label, y + 12 * G), muted, Clock(total));
    }
}

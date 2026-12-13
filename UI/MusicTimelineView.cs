using System.Numerics;
using Dalamud.Bindings.ImGui;
using DJstudio.Core.Playback;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal static class MusicTimelineView
{
    internal static string Clock(double? value) => value is double t ? $"{(int)(t / 60):00}:{(int)(t % 60):00}" : "--:--";

    internal static double? Draw(float width, MusicTimeline? game, double? seconds, double? duration, string status, bool compact, string? seekId, float detailAlpha = 1f)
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
        if (!compact && detailAlpha > 0.01f)
            Label(origin + new Vector2(0, 11 * G), width - clockWidth - 5 * G, loop ? "循环" : status, WithAlpha(Muted, detailAlpha));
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
                ShowTooltip($"跳转到 {Clock(hover)} · {status}");
            if (ImGui.IsItemActive()) pos = hover;
            if (ImGui.IsItemDeactivated() && ImGui.IsMouseReleased(ImGuiMouseButton.Left)) target = hover;
        }
        var h = 2 * G;
        var fill = ImGui.GetColorU32(Accent);
        var muted = ImGui.GetColorU32(WithAlpha(Muted, detailAlpha));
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
                {
                    if (game?.Timing is { LoopStart: double a, LoopEnd: double b } && b > a)
                        draw.AddLine(new(X(a), y - 5 * G), new(X(b), y - 5 * G), ImGui.GetColorU32(WithAlpha(Accent, detailAlpha)));
                    var label = ImGui.CalcTextSize(Clock(total)).X;
                    var minStep = Math.Max(1, (label + 28 * G) / length * total!.Value);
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
        }
        if (interactive) return target;
        ImGui.Dummy(new Vector2(width, (compact ? 20 : 62) * G));
        if (ImGui.IsItemHovered() && game is { } track && !AnyComboVisible && !IsContextMenuOpen)
        {
            var lines = new List<string> { $"角色音乐 · {track.Title}" };
            if (track.Timing is { } timing)
            {
                lines.Add($"游戏播放位置  {track.Position:F3} 秒 · Audio {timing.AudioIndex}");
                if (loop) lines.Add($"循环区间  {timing.LoopStart:F3} – {timing.LoopEnd:F3} 秒");
            }
            else lines.Add("无法确定音轨或时长");
            if (track.CuePath != null) lines.Add($"{track.CuePath} · Sound {track.SoundIndex}");
            if (track.CueFrame.HasValue) lines.Add($"动作声音事件  第 {track.CueFrame} 帧");
            ShowTooltip(string.Join('\n', lines));
        }
        else Hint(status);
        return null;
    }
}

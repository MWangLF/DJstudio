using System.Numerics;
using Dalamud.Bindings.ImGui;
using DJstudio.Core.Playback;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal static class MusicTimelineView
{
    private static string Clock(double? value) => value is double t ? $"{(int)(t / 60):00}:{(int)(t % 60):00}" : "--:--";

    internal static void Draw(float width, MusicTimeline? game, double? seconds, double? duration, string status, bool compact)
    {
        var origin = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var pos = game != null ? game.Value.Position : seconds;
        var total = game != null ? game.Value.Timing?.Duration : duration;
        var clock = $"{Clock(pos)} / {Clock(total)}";
        var clockWidth = ImGui.CalcTextSize(clock).X + 2 * G;
        var clockPoint = origin + new Vector2(width - clockWidth, compact ? 10 * G : 11 * G);
        var loop = game?.Timing?.LoopEnd != null;
        var valid = total > 0 && pos.HasValue && double.IsFinite(pos.Value);
        if (!compact)
            Label(origin + new Vector2(0, 11 * G), width - clockWidth - 5 * G, loop ? "循环" : status, Muted);
        if (!compact || valid) Label(clockPoint, clockWidth, clock, Ink);
        else Label(origin + new Vector2(0, 10 * G), width, status, Muted);
        var length = compact ? width - clockWidth - 10 * G : width;
        var y = origin.Y + (compact ? 10 : 31) * G;
        var h = 2 * G;
        var fill = ImGui.GetColorU32(Accent);
        var muted = ImGui.GetColorU32(Muted);
        float X(double t) => origin.X + length * (float)Math.Clamp(t / total!.Value, 0, 1);
        if (length > 8 * G && (valid || !compact))
        {
            draw.AddRectFilled(new(origin.X, y - h), new(origin.X + length, y + h), ImGui.GetColorU32(Edge), h);
            if (valid)
            {
                var cursor = X(pos!.Value);
                draw.AddRectFilled(new(origin.X, y - h), new(cursor, y + h), fill, h);
                draw.AddRectFilled(new(cursor - G, y - 5 * G), new(cursor + G, y + 5 * G), ImGui.GetColorU32(Ink), G);
                if (!compact)
                {
                    if (game?.Timing is { LoopStart: double a, LoopEnd: double b } && b > a)
                        draw.AddLine(new(X(a), y - 5 * G), new(X(b), y - 5 * G), fill);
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
        ImGui.Dummy(new Vector2(width, (compact ? 20 : 62) * G));
        if (ImGui.IsItemHovered() && game is { } track)
        {
            BeginHint();
            ImGui.TextUnformatted($"角色音乐 · {track.Title}");
            if (track.Timing is { } timing)
            {
                ImGui.TextUnformatted($"游戏播放位置  {track.Position:F3} 秒 · Audio {timing.AudioIndex}");
                if (loop) ImGui.TextUnformatted($"循环区间  {timing.LoopStart:F3} – {timing.LoopEnd:F3} 秒");
            }
            else ImGui.TextUnformatted("无法确定音轨或时长");
            if (track.CuePath != null) ImGui.TextUnformatted($"{track.CuePath} · Sound {track.SoundIndex}");
            if (track.CueFrame.HasValue) ImGui.TextUnformatted($"动作声音事件  第 {track.CueFrame} 帧");
            EndHint();
        }
        else Hint(status);
    }
}

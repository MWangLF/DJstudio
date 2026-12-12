using System.Numerics;
using Dalamud.Bindings.ImGui;
using DJstudio.Game;

namespace DJstudio.UI;

internal static class MusicTimelineView
{
    private static string Clock(double? value)
        => value is double t ? $"{(int)(t / 60):00}:{(int)(t % 60):00}" : "--:--";

    internal static void Draw(CharacterMusic music)
    {
        if (music.Current is not { } track)
        {
            ImGui.TextDisabled($"角色音乐 · {music.Status ?? "等待游戏内的 Mod 音乐"}");
            return;
        }

        var timing = track.Timing;
        var loop = timing?.LoopEnd != null;
        var time = $"{(loop ? "循环   " : "")}{Clock(track.Position)} / {Clock(timing?.Duration)}";
        var timeX = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(time).X;
        ImGui.TextUnformatted($"角色音乐 · {track.Title}");
        if (timeX > ImGui.GetCursorPosX() + ImGui.GetItemRectSize().X + ImGui.GetFontSize())
            ImGui.SameLine(timeX);
        ImGui.TextUnformatted(time);
        if (timing == null || track.Position == null)
        {
            ImGui.TextDisabled(timing == null ? "无法确定音轨或时长" : "等待游戏返回播放位置");
            return;
        }

        var origin = ImGui.GetCursorScreenPos();
        var size = ImGui.GetFontSize();
        var width = ImGui.GetContentRegionAvail().X;
        if (width < size * 4)
            return;
        ImGui.Dummy(new Vector2(width, size * 2.45f));
        if (!ImGui.IsItemVisible())
            return;
        var draw = ImGui.GetWindowDrawList();
        var muted = ImGui.GetColorU32(ImGuiCol.TextDisabled);
        var fill = ImGui.GetColorU32(new Vector4(0.21f, 0.78f, 0.74f, 1));
        var marker = ImGui.GetColorU32(ImGuiCol.Text);
        var left = origin.X + size * .3f;
        var right = origin.X + width - size * .3f;
        var y = origin.Y + size * .62f;
        var h = size * .13f;
        float X(double t) => left + (right - left) * (float)(t / timing.Duration);
        var cursor = X(track.Position.Value);
        draw.AddRectFilled(new(left, y - h), new(right, y + h), ImGui.GetColorU32(ImGuiCol.FrameBgHovered), h);
        if (cursor > left)
            draw.AddRectFilled(new(left, y - h), new(cursor, y + h), fill, h);
        if (timing is { LoopStart: double start, LoopEnd: double end })
        {
            var top = y - size * .4f;
            draw.AddLine(new(X(start), top), new(X(end), top), fill);
            draw.AddLine(new(X(start), top), new(X(start), y - h), fill, 2);
            draw.AddLine(new(X(end), top), new(X(end), y - h), fill, 2);
        }

        var labelWidth = ImGui.CalcTextSize(Clock(timing.Duration)).X;
        var minStep = timing.Duration * (labelWidth + size * 2) / (right - left);
        ReadOnlySpan<int> steps = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800];
        var step = Math.Max(1, (int)Math.Ceiling(minStep));
        foreach (var candidate in steps)
            if (candidate >= minStep) { step = candidate; break; }
        for (double t = 0; t < timing.Duration; t += step / 5d)
        {
            var x = X(t);
            var major = Math.Abs(t / step - Math.Round(t / step)) < .001;
            draw.AddLine(new(x, y + h * 2), new(x, y + h * (major ? 4 : 3)), muted);
            if (major && x + labelWidth * 1.65f < right)
                draw.AddText(new(Math.Max(origin.X, x - labelWidth / 2), y + h * 5), muted, Clock(t));
        }
        draw.AddText(new(right - labelWidth, y + h * 5), muted, Clock(timing.Duration));
        draw.AddCircleFilled(new(cursor, y), size * .27f, marker);
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            ImGui.TextUnformatted($"游戏播放位置  {track.Position:F3} 秒 · Audio {timing.AudioIndex}");
            if (loop)
                ImGui.TextUnformatted($"循环区间  {timing.LoopStart:F3} – {timing.LoopEnd:F3} 秒");
            if (track.CuePath != null)
                ImGui.TextUnformatted($"{track.CuePath} · Sound {track.SoundIndex}");
            if (track.CueFrame.HasValue)
                ImGui.TextUnformatted($"动作声音事件  第 {track.CueFrame} 帧");
            ImGui.EndTooltip();
        }
    }
}

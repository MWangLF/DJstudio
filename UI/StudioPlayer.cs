using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using DJstudio.Core.Playback;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private static readonly string[] PlaybackModes = ["本地预听", "锚定替换"];

    private sealed class MiniWindow : Window
    {
        private readonly StudioWindow owner;

        public MiniWindow(StudioWindow owner) : base("DJstudio 迷你播放器")
        {
            this.owner = owner;
            Size = new Vector2(440, 82);
            SizeCondition = ImGuiCond.Always;
            Flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoResize |
                    ImGuiWindowFlags.NoScrollWithMouse;
            AllowClickthrough = AllowPinning = false;
        }

        public override void PreDraw() => Push(mini: true);
        public override void PostDraw() => Pop();
        public override void Draw() => owner.DrawPlayer(owner.playback.Snapshot(), true);
    }

    private void DrawPlayer(PlaybackSnapshot snapshot, bool mini)
    {
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var anchored = snapshot.Mode == PlaybackMode.Anchored;
        var localTime = playback.LocalPosition();
        // Keep manually triggered game music visible even if the anchored queue is idle.
        var game = mini && localTime != null ? null : music.Current;
        var active = game != null ? game.Value.Track : snapshot.Current;
        var idle = game == null && snapshot.Current == null;
        var preview = idle && currentPage == Page.Local ? localSelection : null;
        var title = game?.Title ?? (active != null ? SongName(active) : preview != null ? SongName(preview) : "暂未播放");
        var modeIndex = anchored ? 1 : 0;
        var mode = PlaybackModes[modeIndex];
        var detail = game != null ? "角色音乐" : preview != null ? "已选 · 未播放" : mode;
        if (anchored && activeAnchored != null && (game == null || game.Value.Track != null))
            detail += " · " + activeAnchored.DisplayName;
        if (snapshot.State == PlaybackState.Paused && game == null) detail = "预听已暂停";
        var status = game != null ? "角色音乐" : snapshot.State switch
        {
            PlaybackState.Loading => anchored ? "正在应用替换…" : "正在准备音频…",
            PlaybackState.Paused => "已暂停",
            PlaybackState.Playing => anchored ? music.Status ?? "等待角色音乐" : "正在预听",
            _ => music.Status ?? (snapshot.Upcoming.Length > 0 ? "等待播放队首" : preview == null ? "等待播放" : "已选 · 未播放"),
        };
        var mid = (mini ? 41 : 44) * G;
        var size = 54 * G;
        ImGui.SetCursorScreenPos(start + new Vector2((mini ? 12 : 18) * G, mid - size / 2));
        var artwork = active ?? preview;
        if (game == null && artwork?.Online != null && snapshot.State == PlaybackState.Loading) artwork = null;
        cover.Draw(artwork, game?.SourceFile, size);
        var controls = width - (mini ? 43 : 148) * G;
        var next = controls - 84 * G;
        var left = (mini ? 78 : 86) * G;
        var textEnd = mini ? next - (anchored ? 7 : 46) * G : Math.Min(width * .30f, 315 * G);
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
            Label(titleStart + new Vector2(0, 25 * G), titleWidth - 8 * G, detail, Muted);
        }
        ImGui.SetCursorScreenPos(start + new Vector2(left, mid - 24 * G));
        ImGui.Dummy(new Vector2(titleWidth, (mini ? 25 : 48) * G));
        Hint($"{title}\n{detail}" + (activeAnchored == null ? "" : $"\n{activeAnchored.ScdPath} · Audio {activeAnchored.AudioIndex}"));
        var timeX = mini ? left : textEnd + 6 * G;
        var timeWidth = mini ? titleWidth : next - timeX - (anchored ? 22 : 64) * G;
        ImGui.SetCursorScreenPos(start + new Vector2(timeX, mid + (mini ? 4 : -30) * G));
        if (mini && snapshot.Error is { Length: > 0 } error)
        {
            Label(ImGui.GetCursorScreenPos() + new Vector2(0, 10 * G), timeWidth, error, Warning);
            ImGui.Dummy(new Vector2(timeWidth, 20 * G));
            Hint(error);
        }
        else MusicTimelineView.Draw(timeWidth, game, localTime?.Seconds, localTime?.Duration, status, mini);

        if (!anchored)
        {
            ImGui.SetCursorScreenPos(start + new Vector2(next - 41 * G, mid - 17 * G));
            var paused = snapshot.State == PlaybackState.Paused;
            if (IconButton("预听暂停", paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, paused ? "继续预听" : "暂停预听",
                34, enabled: snapshot.State is PlaybackState.Playing or PlaybackState.Paused, round: true)) playback.TogglePause();
        }
        ImGui.SetCursorScreenPos(start + new Vector2(next, mid - 18 * G));
        var hint = snapshot.Upcoming.Length == 0 ? "待播队列为空" : snapshot.Current == null ? "播放队首" : "下一首";
        if (IconButton("下一首", FontAwesomeIcon.StepForward, hint, 36, true, snapshot.Upcoming.Length > 0, true)) playback.Next();
        ImGui.SetCursorScreenPos(start + new Vector2(next + 43 * G, mid - 17 * G));
        if (IconButton("停止", FontAwesomeIcon.Stop, anchored ? "停止队列并停用后续动作替换" : "停止本地预听", 34,
            enabled: snapshot.Current != null, round: true)) playback.Stop();
        if (mini)
        {
            ImGui.SetCursorScreenPos(start + new Vector2(controls, mid - 16 * G));
            if (IconButton("展开", FontAwesomeIcon.Expand, "返回主窗口", 32)) RequestOpen();
        }
        else
        {
            ImGui.SetCursorScreenPos(start + new Vector2(width - 132 * G, mid - ImGui.GetFrameHeight() / 2));
            ImGui.SetNextItemWidth(118 * G);
            var checking = !anchored && collectionQuery != null;
            ImGui.BeginDisabled(checking);
            var changed = Combo("##播放模式", ref modeIndex, PlaybackModes, highlight: true);
            ImGui.EndDisabled();
            if (changed)
            {
                if (modeIndex == 0) DeactivateAnchoredMode("已恢复本地预听。");
                else TryEnableAnchoredFromQueue(snapshot.Current);
            }
            else Hint(checking ? "正在核对当前角色的配置集…" : "锚定替换会停止预听，切歌时自动替换、重绘并触发动作。歌曲结束后需手动切歌。");
        }
    }
}

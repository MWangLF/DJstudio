using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using DJstudio.Game;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private readonly PulsarSender pulsar;
    private static readonly string[] PlaybackModeDescriptions =
    [
        "本地预听：仅在本机播放，不影响游戏内动作或角色音乐。",
        "锚定替换：通过 Penumbra 将曲目写入动作/表情音乐，切歌时自动重绘并触发绑定动作。",
        "Pulsar：通过 Lightless 向已配对并允许同步的伙伴广播当前音乐与进度。",
    ];
    private static readonly string[] Orders = ["顺序播放", "随机播放", "列表循环", "单曲循环"];
    private static readonly string[] OrderDescriptions =
    [
        "顺序播放：按队列顺序播放，本轮全部播完后停止。",
        "随机播放：打乱本轮剩余曲目，每项播放一次后停止。",
        "列表循环：按队列顺序循环播放列表中的全部曲目。",
        "单曲循环：重复循环播放当前曲目。",
    ];
    private static readonly string[] BroadcastSources = ["DJstudio 队列", "foobar2000 · Beefweb"];

    private static string PlaybackModeHint(PlaybackMode mode)
    {
        var idx = (int)mode;
        return (uint)idx < PlaybackModeDescriptions.Length ? PlaybackModeDescriptions[idx] : PlaybackModeDescriptions[0];
    }

    private static string OrderHint(PlayOrder order, PlaybackMode mode)
    {
        var idx = (int)order;
        var desc = (uint)idx < OrderDescriptions.Length ? OrderDescriptions[idx] : OrderDescriptions[0];
        return mode == PlaybackMode.Anchored
            ? desc + "\n锚定模式：切入或退出单曲循环会重新生成 SCD 并重播当前动作。"
            : desc;
    }
    private bool showPulsarSettings;
    private string beefwebPassword = "";

    private void SetPlaybackOrder(PlayOrder order)
    {
        playback.SetOrder(order);
        config.PlaybackOrder = order;
        config.ScdLoop = scdLoop = order == PlayOrder.RepeatOne;
        Save();
    }

    private void OpenPulsarSettings()
    {
        currentPage = Page.Settings;
        showPulsarSettings = true;
    }

    private void DrawPulsarSettings()
    {
        ImGui.PushTextWrapPos(0);
        ImGui.TextDisabled(pulsar.Ready ? "Lightless 已加载 · " + pulsar.Status : "未检测到 Lightless 的音乐同步接口");
        ImGui.TextWrapped("双方需要在 Lightless 中连接并允许同步。对方用 Pulsar 收听，无需安装 DJstudio。提交成功不代表对方已开始收听。");
        ImGui.Spacing();
        var source = config.PulsarBeefweb ? 1 : 0;
        if (Combo("广播来源", ref source, BroadcastSources, MathF.Max(1f, ImGui.GetContentRegionAvail().X - 98 * G)))
        {
            config.PulsarBeefweb = source == 1;
            Save();
        }
        if (config.PulsarBeefweb)
        {
            ImGui.TextDisabled("仅连接本机 Beefweb。跟随 foobar2000 的当前文件和播放顺序，底部控制会操作该播放器。电台和不可读文件不能广播。");
            int port = config.BeefwebPort;
            ImGui.SetNextItemWidth(125 * G);
            if (ImGui.InputInt("端口", ref port, 0, 0))
            {
                config.BeefwebPort = Math.Clamp(port, 1, 65535);
                Save();
            }
            ImGui.SameLine();
            bool sse = config.BeefwebSse;
            if (ImGui.Checkbox("SSE 实时更新", ref sse)) { config.BeefwebSse = sse; Save(); }
            Hint("关闭时每秒轮询一次。");
            string user = config.BeefwebUser;
            ImGui.SetNextItemWidth(-98 * G);
            if (ImGui.InputTextWithHint("用户名", "可选", ref user, 128)) { config.BeefwebUser = user; Save(); }
            ImGui.SetNextItemWidth(-98 * G);
            ImGui.InputTextWithHint("密码", "仅在本次加载期间保留", ref beefwebPassword, 256, ImGuiInputTextFlags.Password);
        }
        else ImGui.TextDisabled("使用 DJstudio 的播放队列、封面和进度。切换本地预听和 Pulsar 时保留当前播放位置。");
        ImGui.Separator();
        if (Primary(state.Mode == PlaybackMode.Pulsar ? "应用并重新连接" : "开启 Pulsar 模式")) ImGui.OpenPopup("广播确认");
        DrawBroadcastConfirmation();
        if (state.Mode == PlaybackMode.Pulsar)
        {
            ImGui.SameLine();
            if (ImGui.Button("停止广播")) DeactivateAnchoredMode("已退出 Pulsar 模式。");
            ImGui.SameLine();
            if (ImGui.Button("重发状态")) pulsar.Resend();
            ImGui.TextDisabled(state.External ? "当前来源 · Beefweb" : "当前来源 · DJstudio 队列");
            if (pulsar.External is { } item) ImGui.TextWrapped(item.Status + "  " + item.Title);
            ImGui.TextDisabled("更改来源或连接参数后点「应用并重新连接」。");
        }
        ImGui.PopTextWrapPos();
    }

    private void DrawBroadcastConfirmation()
    {
        // The player bar inherits zero padding from the main window, unlike the settings panel.
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 12) * G);
        var open = ImGui.BeginPopup("广播确认");
        ImGui.PopStyleVar();
        if (!open) return;
        ImGui.PushTextWrapPos(350 * G);
        ImGui.TextColored(Highlight, config.PulsarBeefweb ? "广播 foobar2000 当前及后续曲目" : "广播 DJstudio 当前及后续曲目");
        ImGui.TextUnformatted("通过 Lightless 共享音频、歌名和播放状态。\n关闭窗口后仍会广播，切回本地预听可退出。");
        ImGui.TextColored(Warning, "仅分享有权传播的音乐。GD 公开条款禁止传播其内容。");
        if (!pulsar.Ready) ImGui.TextDisabled("需要发送端 Lightless 已加载并支持 Pulsar。");
        ImGui.PopTextWrapPos();
        if (ImGui.Button("取消")) ImGui.CloseCurrentPopup();
        ImGui.SameLine();
        ImGui.BeginDisabled(!pulsar.Ready);
        if (Primary("确认授权并开启"))
        {
            pulsar.Begin(config, beefwebPassword);
            activeAnchored = null;
            queueStatus = "";
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Pulsar 设置"))
        {
            OpenPulsarSettings();
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawModeSelectors(PlaybackSnapshot snapshot, Vector2 start, float width, float mid)
    {
        var mode = (int)snapshot.Mode;
        var h = ImGui.GetFrameHeight();
        var left = width - 132 * G;

        ImGui.SetCursorScreenPos(start + new Vector2(left, mid - h - 2 * G));
        if (Combo("##播放模式", ref mode, PlaybackModes, 118 * G, highlight: true, itemHints: PlaybackModeDescriptions))
        {
            if (mode == (int)PlaybackMode.Local) DeactivateAnchoredMode("已恢复本地预听。");
            else if (mode == (int)PlaybackMode.Pulsar) ImGui.OpenPopup("广播确认");
            else if (collectionQuery != null) queueStatus = "正在核对当前角色的配置集，请稍后重试。";
            else TryEnableAnchoredFromQueue(snapshot.Current);
        }
        Hint(PlaybackModeHint(snapshot.Mode));
        DrawBroadcastConfirmation();
        ImGui.SetCursorScreenPos(start + new Vector2(left, mid + 2 * G));
        if (snapshot.External)
        {
            if (ImGui.Button("Beefweb", new Vector2(118 * G, h))) OpenPulsarSettings();
            Hint("播放顺序由 foobar2000 控制，点击进入 Pulsar 设置。");
            return;
        }
        var order = (int)snapshot.Order;
        if (Combo("##播放顺序", ref order, Orders, 118 * G, itemHints: OrderDescriptions)) SetPlaybackOrder((PlayOrder)order);
        Hint(OrderHint((PlayOrder)order, snapshot.Mode));
    }

    private static void DrawModeSelectorsVisual(ImDrawListPtr draw, PlaybackSnapshot snapshot, RectF rect, float midY, float alpha)
    {
        if (alpha <= 0.01f) return;
        var h = ImGui.GetFrameHeight();
        var w = 118 * G;
        var x = rect.Max.X - 132 * G;
        var modePos = new Vector2(x, midY - h - 2 * G);
        var modeLabel = PlaybackModes[(int)snapshot.Mode];
        draw.AddRectFilled(modePos, modePos + new Vector2(w, h), ImGui.GetColorU32(WithAlpha(Tint, Tint.W * alpha)), 4 * G);
        Label(draw, modePos + new Vector2(9 * G, h * 0.5f), MathF.Max(0f, w - 28 * G), modeLabel, WithAlpha(Highlight, alpha));
        Icon(draw, FontAwesomeIcon.ChevronDown, modePos + new Vector2(w - 13 * G, h * 0.5f), WithAlpha(Highlight, alpha));

        var orderPos = new Vector2(x, midY + 2 * G);
        if (snapshot.External)
        {
            draw.AddRectFilled(orderPos, orderPos + new Vector2(w, h), ImGui.GetColorU32(WithAlpha(Raised, Raised.W * alpha)), 4 * G);
            var textW = ImGui.CalcTextSize("Beefweb").X;
            Label(draw, new Vector2(orderPos.X + MathF.Max(4 * G, (w - textW) * 0.5f), orderPos.Y + h * 0.5f), w - 8 * G, "Beefweb", WithAlpha(Ink, alpha));
            return;
        }
        var frameBg = new Vector4(0x2E / 255f, 0x2E / 255f, 0x36 / 255f, alpha);
        var orderLabel = (uint)snapshot.Order < Orders.Length ? Orders[(int)snapshot.Order] : "";
        draw.AddRectFilled(orderPos, orderPos + new Vector2(w, h), ImGui.GetColorU32(frameBg), 4 * G);
        Label(draw, orderPos + new Vector2(9 * G, h * 0.5f), MathF.Max(0f, w - 28 * G), orderLabel, WithAlpha(Ink, alpha));
        Icon(draw, FontAwesomeIcon.ChevronDown, orderPos + new Vector2(w - 13 * G, h * 0.5f), WithAlpha(Muted, alpha));
    }
}

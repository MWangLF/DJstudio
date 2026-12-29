using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using DJstudio.Game;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private readonly PulsarSender pulsar;
    private static string[] PlaybackModeDescriptions() =>
    [
        T("mode.desc.local"),
        T("mode.desc.anchored"),
        T("mode.desc.pulsar"),
    ];
    private static string[] Orders() => [T("order.sequential"), T("order.shuffle"), T("order.repeat_all"), T("order.repeat_one")];
    private static string[] OrderDescriptions() =>
    [
        T("order.desc.sequential"),
        T("order.desc.shuffle"),
        T("order.desc.repeat_all"),
        T("order.desc.repeat_one"),
    ];
    private static string[] BroadcastSources() => [T("pulsar.src_queue"), T("pulsar.src_beefweb")];

    private static string PlaybackModeHint(PlaybackMode mode)
    {
        var descs = PlaybackModeDescriptions();
        var idx = (int)mode;
        return (uint)idx < descs.Length ? descs[idx] : descs[0];
    }

    private static string OrderHint(PlayOrder order, PlaybackMode mode)
    {
        var descs = OrderDescriptions();
        var idx = (int)order;
        var desc = (uint)idx < descs.Length ? descs[idx] : descs[0];
        return mode == PlaybackMode.Anchored ? desc + "\n" + T("order.anchored_note") : desc;
    }
    private bool showPulsarSettings;
    private string beefwebPassword = "";

    private void SetPlaybackOrder(PlayOrder order)
    {
        playback.SetOrder(order);
        config.PlaybackOrder = order;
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
        ImGui.TextDisabled(pulsar.Ready ? T("pulsar.lightless_loaded", pulsar.Status) : T("pulsar.lightless_missing"));
        ImGui.TextWrapped(T("pulsar.pair_note"));
        ImGui.Spacing();
        var source = config.PulsarBeefweb ? 1 : 0;
        var srcLabel = T("pulsar.source_label");
        if (Combo($"{srcLabel}##broadcast_source", ref source, BroadcastSources(), MathF.Max(1f, ImGui.GetContentRegionAvail().X - MathF.Max(98 * G, ImGui.CalcTextSize(srcLabel).X + 18 * G))))
        {
            config.PulsarBeefweb = source == 1;
            Save();
        }
        if (config.PulsarBeefweb)
        {
            ImGui.TextDisabled(T("pulsar.beefweb_note"));
            int port = config.BeefwebPort;
            ImGui.SetNextItemWidth(125 * G);
            if (ImGui.InputInt($"{T("pulsar.port")}##bw_port", ref port, 0, 0))
            {
                config.BeefwebPort = Math.Clamp(port, 1, 65535);
                Save();
            }
            ImGui.SameLine();
            bool sse = config.BeefwebSse;
            if (ImGui.Checkbox($"{T("pulsar.sse")}##bw_sse", ref sse)) { config.BeefwebSse = sse; Save(); }
            Hint(T("pulsar.sse_hint"));
            string user = config.BeefwebUser;
            ImGui.SetNextItemWidth(-98 * G);
            if (ImGui.InputTextWithHint($"{T("pulsar.username")}##bw_user", T("common.optional"), ref user, 128)) { config.BeefwebUser = user; Save(); }
            ImGui.SetNextItemWidth(-98 * G);
            ImGui.InputTextWithHint($"{T("pulsar.password")}##bw_pass", T("pulsar.password_hint"), ref beefwebPassword, 256, ImGuiInputTextFlags.Password);
        }
        else ImGui.TextDisabled(T("pulsar.queue_note"));
        var bindAction = config.PulsarBindAction;
        if (ImGui.Checkbox($"{T("pulsar.bind_action")}##pulsar_bind_action_cfg", ref bindAction))
        {
            config.PulsarBindAction = bindAction;
            Save();
            pulsar.SetBoundAction(config.PulsarBindAction, actionId, emote);
        }
        Hint(T("pulsar.bind_action_hint"));
        ImGui.Separator();
        if (Primary($"{T(state.Mode == PlaybackMode.Pulsar ? "pulsar.apply_reconnect" : "pulsar.enable_btn")}##pulsar_start")) ImGui.OpenPopup("broadcast_confirm");
        DrawBroadcastConfirmation();
        if (state.Mode == PlaybackMode.Pulsar)
        {
            ImGui.SameLine();
            if (ImGui.Button($"{T("pulsar.stop_btn")}##pulsar_stop")) DeactivateAnchoredMode(L("pulsar.exited"));
            ImGui.SameLine();
            if (ImGui.Button($"{T("pulsar.resend_btn")}##pulsar_resend")) pulsar.Resend();
            ImGui.TextDisabled(T(state.External ? "pulsar.cur_source_bw" : "pulsar.cur_source_q"));
            if (pulsar.External is { } item) ImGui.TextWrapped(item.Status + "  " + item.Title);
            ImGui.TextDisabled(T("pulsar.reconnect_hint"));
        }
        ImGui.PopTextWrapPos();
    }

    private void DrawBroadcastConfirmation()
    {
        // The player bar inherits zero padding from the main window, unlike the settings panel.
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 12) * G);
        var open = ImGui.BeginPopup("broadcast_confirm");
        ImGui.PopStyleVar();
        if (!open) return;
        ImGui.PushTextWrapPos(350 * G);
        ImGui.TextColored(Highlight, T(config.PulsarBeefweb ? "pulsar.confirm_bw" : "pulsar.confirm_q"));
        ImGui.TextUnformatted(T("pulsar.confirm_desc"));
        ImGui.TextColored(Warning, T("pulsar.confirm_warn"));
        if (!pulsar.Ready) ImGui.TextDisabled(T("pulsar.confirm_need_ll"));
        ImGui.PopTextWrapPos();
        if (ImGui.Button($"{T("common.cancel")}##cancel_bc")) ImGui.CloseCurrentPopup();
        ImGui.SameLine();
        ImGui.BeginDisabled(!pulsar.Ready);
        if (Primary($"{T("pulsar.confirm_ok")}##ok_bc"))
        {
            var prevSnapshot = playback.Snapshot();
            var wasAnchored = activeAnchored != null || prevSnapshot.Mode == PlaybackMode.Anchored;
            var prevCollection = activeAnchoredSession?.ActiveCollectionId ?? activeAnchored?.CollectionId ?? config.CollectionId;
            var resumeTrack = prevSnapshot.Current;
            pulsar.Begin(config, beefwebPassword);
            pulsar.SetBoundAction(config.PulsarBindAction, actionId, emote);
            activeAnchored = null;
            activeAnchoredSession = null;
            if (wasAnchored)
            {
                TransitionAnchoredToPulsar(prevCollection, resumeTrack);
            }
            else if (modLinker.TrackedCount > 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await modLinker.ClearAllTemporaryAsync(lifetime, prevCollection).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!lifetime.IsCancellationRequested)
                    {
                        log.Warning(ex, "DJstudio failed to clean up temporary mods when entering Pulsar");
                    }
                }, lifetime);
            }
            queueStatus = "";
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button($"{T("pulsar.settings_btn")}##open_pulsar_cfg"))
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
        if (Combo("##playback_mode", ref mode, PlaybackModes(), 118 * G, highlight: true, itemHints: PlaybackModeDescriptions()))
        {
            if (mode == (int)PlaybackMode.Local) DeactivateAnchoredMode(L("pulsar.restored_local"));
            else if (mode == (int)PlaybackMode.Pulsar) ImGui.OpenPopup("broadcast_confirm");
            else if (collectionQuery != null) queueStatus = L("pulsar.checking_collection");
            else TryEnableAnchoredFromQueue(snapshot.Current);
        }
        Hint(PlaybackModeHint(snapshot.Mode));
        DrawBroadcastConfirmation();
        ImGui.SetCursorScreenPos(start + new Vector2(left, mid + 2 * G));
        if (snapshot.External)
        {
            if (ImGui.Button("Beefweb", new Vector2(118 * G, h))) OpenPulsarSettings();
            Hint(T("pulsar.bw_order_hint"));
            return;
        }
        var order = (int)snapshot.Order;
        if (Combo("##playback_order", ref order, Orders(), 118 * G, itemHints: OrderDescriptions())) SetPlaybackOrder((PlayOrder)order);
        Hint(OrderHint((PlayOrder)order, snapshot.Mode));
    }

    private static void DrawModeSelectorsVisual(ImDrawListPtr draw, PlaybackSnapshot snapshot, RectF rect, float midY, float alpha)
    {
        if (alpha <= 0.01f) return;
        var h = ImGui.GetFrameHeight();
        var w = 118 * G;
        var x = rect.Max.X - 132 * G;
        var modePos = new Vector2(x, midY - h - 2 * G);
        var modeLabel = PlaybackModes()[(int)snapshot.Mode];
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
        var orders = Orders();
        var orderLabel = (uint)snapshot.Order < orders.Length ? orders[(int)snapshot.Order] : "";
        draw.AddRectFilled(orderPos, orderPos + new Vector2(w, h), ImGui.GetColorU32(frameBg), 4 * G);
        Label(draw, orderPos + new Vector2(9 * G, h * 0.5f), MathF.Max(0f, w - 28 * G), orderLabel, WithAlpha(Ink, alpha));
        Icon(draw, FontAwesomeIcon.ChevronDown, orderPos + new Vector2(w - 13 * G, h * 0.5f), WithAlpha(Muted, alpha));
    }
}

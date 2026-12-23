using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using DJstudio.Core.Sources;

namespace DJstudio.UI;

internal static class StudioStyle
{
    public static float G => ImGuiHelpers.GlobalScale;
    // XcpCam's Brio Dark palette. Distinguish filled controls from text on dark surfaces.
    public static readonly Vector4 Accent = Rgb(0x624BE0);
    public static readonly Vector4 AccentHover = Rgb(0x7660F0);
    public static readonly Vector4 AccentActive = Rgb(0x523DC8);
    public static readonly Vector4 Highlight = Rgb(0x9C8AFF);
    public static readonly Vector4 Ink = Rgb(0xF4F4F8);
    public static readonly Vector4 Muted = Rgb(0x9696A5);
    public static readonly Vector4 Panel = Rgb(0x1F1F24);
    public static readonly Vector4 Card = Rgb(0x232329);
    public static readonly Vector4 Raised = Rgb(0x31313A);
    public static readonly Vector4 Hover = Rgb(0x444256);
    public static readonly Vector4 Edge = Rgb(0x383842, 220);
    public static readonly Vector4 Tint = Rgb(0x323042);
    public static readonly Vector4 MainWindowBg = Rgb(0x19191B, 248);
    public static readonly Vector4 MiniWindowBg = Rgb(0x16161A, 232);
    public static readonly Vector4 PopupBg = Rgb(0x1C1C21, 252);
    public static readonly Vector4 Warning = new(.96f, .72f, .28f, 1);
    public static float CardRadius => 6 * G;
    private static Vector4 Rgb(int c, byte alpha = 255) => new((c >> 16) / 255f, (c >> 8 & 255) / 255f, (c & 255) / 255f, alpha / 255f);

    private static readonly (ImGuiCol, Vector4)[] Theme =
    [
        (ImGuiCol.ChildBg, Vector4.Zero), (ImGuiCol.PopupBg, PopupBg),
        (ImGuiCol.Text, Ink), (ImGuiCol.TextDisabled, Muted), (ImGuiCol.Border, Edge),
        (ImGuiCol.BorderShadow, Vector4.Zero), (ImGuiCol.TextSelectedBg, Rgb(0x624BE0, 105)),
        (ImGuiCol.FrameBg, Rgb(0x2E2E36)), (ImGuiCol.FrameBgHovered, Rgb(0x3A3A46)), (ImGuiCol.FrameBgActive, Rgb(0x44405C)),
        (ImGuiCol.TitleBg, Rgb(0x141418)), (ImGuiCol.TitleBgActive, Rgb(0x1C1A28)), (ImGuiCol.TitleBgCollapsed, Rgb(0x141418)),
        (ImGuiCol.Button, Raised), (ImGuiCol.ButtonHovered, Hover), (ImGuiCol.ButtonActive, Accent),
        (ImGuiCol.Header, Tint), (ImGuiCol.HeaderHovered, Rgb(0x4A4080)), (ImGuiCol.HeaderActive, Accent),
        (ImGuiCol.CheckMark, Highlight), (ImGuiCol.SliderGrab, Accent), (ImGuiCol.SliderGrabActive, AccentHover),
        (ImGuiCol.Separator, Rgb(0x3E3E4A, 200)), (ImGuiCol.SeparatorHovered, Accent), (ImGuiCol.SeparatorActive, AccentHover),
        (ImGuiCol.ScrollbarBg, Rgb(0x141418, 180)), (ImGuiCol.ScrollbarGrab, Rgb(0x40404C)),
        (ImGuiCol.ScrollbarGrabHovered, Rgb(0x565666)), (ImGuiCol.ScrollbarGrabActive, Accent),
        (ImGuiCol.ResizeGrip, Rgb(0x624BE0, 65)), (ImGuiCol.ResizeGripHovered, Rgb(0x624BE0, 175)),
        (ImGuiCol.ResizeGripActive, AccentHover), (ImGuiCol.Tab, Rgb(0x26262E)),
        (ImGuiCol.TabHovered, Rgb(0x5444B8)), (ImGuiCol.TabActive, Accent),
        (ImGuiCol.TableHeaderBg, Rgb(0x26262E)), (ImGuiCol.TableBorderStrong, Rgb(0x3C3C48, 220)),
        (ImGuiCol.TableBorderLight, Rgb(0x30303A, 150)), (ImGuiCol.TableRowBgAlt, Rgb(0xFFFFFF, 9)),
    ];

    private static readonly (ImGuiStyleVar, float)[] Geometry =
    [
        (ImGuiStyleVar.ChildRounding, 6), (ImGuiStyleVar.FrameRounding, 4), (ImGuiStyleVar.PopupRounding, 5),
        (ImGuiStyleVar.GrabRounding, 4), (ImGuiStyleVar.TabRounding, 4), (ImGuiStyleVar.ScrollbarRounding, 6),
        (ImGuiStyleVar.ScrollbarSize, 9),
    ];

    public static void Push(bool mini = false, bool dialog = false)
    {
        foreach (var (id, color) in Theme) ImGui.PushStyleColor(id, color);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, mini ? MiniWindowBg : MainWindowBg);
        foreach (var (id, value) in Geometry) ImGui.PushStyleVar(id, value * G);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, dialog ? new Vector2(8, 6) * G : Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(9, 6) * G);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(7, 6) * G);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, (mini ? 8 : 7) * G);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildBorderSize, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
    }

    public static void Pop()
    {
        ImGui.PopStyleVar(Geometry.Length + 8);
        ImGui.PopStyleColor(Theme.Length + 1);
    }

    public static void DrawPanel(Vector2 min, Vector2 max, Vector4 background) =>
        DrawPanel(ImGui.GetWindowDrawList(), min, max, background);

    public static void DrawPanel(ImDrawListPtr draw, Vector2 min, Vector2 max, Vector4 background)
    {
        draw.AddRectFilled(min, max, ImGui.GetColorU32(background), CardRadius);
        draw.AddRect(min, max, ImGui.GetColorU32(Edge), CardRadius);
    }

    public static bool Primary(string text, float width = 0)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, Accent);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, AccentHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, AccentActive);
        ImGui.PushStyleColor(ImGuiCol.Text, Ink);
        var pressed = ImGui.Button(text, new Vector2(width, 0));
        ImGui.PopStyleColor(4);
        return pressed;
    }

    public static Vector4 WithAlpha(Vector4 color, float alpha) => new(color.X, color.Y, color.Z, Math.Clamp(alpha, 0f, 1f));

    public static void DrawGlowBorder(ImDrawListPtr draw, Vector2 min, Vector2 max, float alpha, float radius)
    {
        if (alpha <= 0.001f) return;
        draw.AddRect(min - new Vector2(3.5f * G), max + new Vector2(3.5f * G),
            ImGui.GetColorU32(WithAlpha(Accent, 0.16f * alpha)), radius + 3.5f * G, ImDrawFlags.None, 2.5f * G);
        draw.AddRect(min - new Vector2(1.8f * G), max + new Vector2(1.8f * G),
            ImGui.GetColorU32(WithAlpha(AccentHover, 0.36f * alpha)), radius + 1.8f * G, ImDrawFlags.None, 2.0f * G);
        draw.AddRect(min, max,
            ImGui.GetColorU32(WithAlpha(Highlight, 0.95f * alpha)), radius, ImDrawFlags.None, 1.6f * G);
        draw.AddRect(min + new Vector2(1.0f * G), max - new Vector2(1.0f * G),
            ImGui.GetColorU32(WithAlpha(Highlight, 0.24f * alpha)), MathF.Max(0f, radius - 1.0f * G), ImDrawFlags.None, 1.0f * G);
    }

    public static (RectF Rect, float Radius, bool AlignRight) ComputeDragBubbleRect(Vector2 anchor, string title, string badge)
    {
        var height = 34 * G;
        var radius = height * 0.5f;
        var badgeTextSize = ImGui.CalcTextSize(badge);
        var badgePadX = 8 * G;
        var badgeW = badge.Length > 0 ? badgeTextSize.X + badgePadX * 2 : 0f;
        var iconArea = 34 * G;
        var gap = badgeW > 0 ? 8 * G : 0f;
        var rightPad = 10 * G;
        var titleSize = ImGui.CalcTextSize(title);
        var maxWidth = 286 * G;
        var width = Math.Clamp(iconArea + titleSize.X + gap + badgeW + rightPad, 132 * G, maxWidth);
        var size = new Vector2(width, height);
        var display = ImGui.GetIO().DisplaySize;
        var pos = anchor + new Vector2(14 * G, 10 * G);
        var alignRight = false;
        if (display.X > 0 && pos.X + size.X > display.X - 6 * G)
        {
            pos.X = MathF.Max(6 * G, anchor.X - size.X - 10 * G);
            alignRight = true;
        }
        if (display.Y > 0 && pos.Y + size.Y > display.Y - 6 * G) pos.Y = MathF.Max(6 * G, display.Y - size.Y - 6 * G);
        return (new(pos, pos + size), radius, alignRight);
    }

    private static void DrawBubbleContent(ImDrawListPtr draw, Vector2 pos, Vector2 max, string title, string badge, float contentAlpha)
    {
        var width = max.X - pos.X;
        var height = max.Y - pos.Y;
        if (contentAlpha <= 0.01f || width < 48 * G || height < 14 * G) return;

        var badgeTextSize = ImGui.CalcTextSize(badge);
        var badgeW = badge.Length > 0 ? badgeTextSize.X + 16 * G : 0f;
        var iconArea = 34 * G;
        var gap = badgeW > 0 ? 8 * G : 0f;
        var rightPad = 10 * G;
        var maxBadgeW = MathF.Max(0f, width - iconArea - rightPad - 24 * G);
        var pillW = MathF.Min(badgeW, maxBadgeW);
        var showBadge = badgeW > 0 && pillW >= 24 * G;
        var titleWidth = MathF.Max(0f, width - iconArea - rightPad - (showBadge ? pillW + gap : 0f));

        draw.PushClipRect(pos, max, true);
        var midY = (pos.Y + max.Y) * 0.5f;
        var iconCenter = new Vector2(pos.X + 17 * G, midY);
        draw.AddCircleFilled(iconCenter, 10.5f * G, ImGui.GetColorU32(WithAlpha(Accent, 0.90f * contentAlpha)));
        Icon(draw, FontAwesomeIcon.Music, iconCenter, WithAlpha(Ink, contentAlpha));
        if (titleWidth > 8 * G)
            Label(draw, new Vector2(pos.X + iconArea, midY), titleWidth, title, WithAlpha(Ink, contentAlpha));

        if (showBadge)
        {
            var pillH = MathF.Min(20 * G, height - 8 * G);
            var pillMax = new Vector2(max.X - 7 * G, midY + pillH * 0.5f);
            var pillMin = new Vector2(pillMax.X - pillW, midY - pillH * 0.5f);
            draw.AddRectFilled(pillMin, pillMax, ImGui.GetColorU32(WithAlpha(Tint, 0.95f * contentAlpha)), pillH * 0.5f);
            draw.AddRect(pillMin, pillMax, ImGui.GetColorU32(WithAlpha(Highlight, 0.45f * contentAlpha)), pillH * 0.5f);
            draw.PushClipRect(pillMin + new Vector2(4 * G, 0f), pillMax - new Vector2(4 * G, 0f), true);
            draw.AddText(new Vector2(pillMin.X + (pillMax.X - pillMin.X - badgeTextSize.X) * 0.5f, midY - ImGui.GetFontSize() * 0.5f),
                ImGui.GetColorU32(WithAlpha(Highlight, contentAlpha)), badge);
            draw.PopClipRect();
        }
        draw.PopClipRect();
    }

    public static void DrawDragBubble(ImDrawListPtr draw, DragBubbleAnimation.Frame frame)
    {
        if (!frame.Active) return;
        var bubbleBg = Rgb(0x282438);

        if (frame.HasTooltip)
        {
            // 1. Morph the hovered tooltip itself into the compact floating bubble carrier.
            var tipMin = frame.TooltipRect.Min;
            var tipMax = frame.TooltipRect.Max;
            var tipW = tipMax.X - tipMin.X;
            var tipH = tipMax.Y - tipMin.Y;
            if (tipW > 1f && tipH > 1f)
            {
                var tipR = MathF.Min(frame.TooltipRounding, MathF.Min(tipW, tipH) * 0.5f);
                var m = frame.TooltipMerge;
                if (m > 0.05f)
                    draw.AddRectFilled(tipMin + new Vector2(0, 3 * G), tipMax + new Vector2(0, 4 * G),
                        ImGui.GetColorU32(new Vector4(0, 0, 0, 0.34f * m)), tipR + 1 * G);
                var bg = Vector4.Lerp(PopupBg, WithAlpha(bubbleBg, 0.94f), m);
                var border = Vector4.Lerp(Edge, WithAlpha(Highlight, 0.94f), m);
                draw.AddRectFilled(tipMin, tipMax, ImGui.GetColorU32(bg), tipR);
                draw.AddRect(tipMin, tipMax, ImGui.GetColorU32(border), tipR, ImDrawFlags.None, float.Lerp(1f, 1.5f * G, m));

                if (frame.TooltipTextAlpha > 0.01f && frame.TooltipText.Length > 0)
                {
                    draw.PushClipRect(tipMin + new Vector2(2 * G), tipMax - new Vector2(2 * G), true);
                    DrawTooltipText(draw, tipMin + new Vector2(10, 8) * G, 440 * G, frame.TooltipText, WithAlpha(Ink, frame.TooltipTextAlpha));
                    draw.PopClipRect();
                }

                DrawBubbleContent(draw, tipMin, tipMax, frame.Title, frame.Badge, frame.ContentAlpha);
            }

            // 2. Simultaneously snap the original row border cleanly onto the morphing bubble carrier to merge.
            var rowMin = frame.Rect.Min;
            var rowMax = frame.Rect.Max;
            var rowW = rowMax.X - rowMin.X;
            var rowH = rowMax.Y - rowMin.Y;
            if (rowW > 1f && rowH > 1f && frame.BorderAlpha > 0.001f)
            {
                var rowR = MathF.Min(frame.Rounding, MathF.Min(rowW, rowH) * 0.5f);
                draw.AddRect(rowMin - new Vector2(2 * G), rowMax + new Vector2(2 * G),
                    ImGui.GetColorU32(WithAlpha(Accent, 0.28f * frame.BorderAlpha)), rowR + 2 * G, ImDrawFlags.None, 2.2f * G);
                if (frame.FillAlpha > 0.001f)
                    draw.AddRectFilled(rowMin, rowMax, ImGui.GetColorU32(WithAlpha(Accent, frame.FillAlpha)), rowR);
                draw.AddRect(rowMin, rowMax, ImGui.GetColorU32(WithAlpha(Highlight, 0.94f * frame.BorderAlpha)), rowR, ImDrawFlags.None, 1.5f * G);
            }
            return;
        }

        if (frame.BorderAlpha <= 0.001f && frame.FillAlpha <= 0.001f) return;
        var pos = frame.Rect.Min;
        var max = frame.Rect.Max;
        var width = max.X - pos.X;
        var height = max.Y - pos.Y;
        if (width <= 1f || height <= 1f) return;
        var r = MathF.Min(frame.Rounding, MathF.Min(width, height) * 0.5f);
        var shadowAlpha = Math.Clamp(frame.FillAlpha / 0.94f, 0f, 1f);

        // Soft drop shadow + subtle purple aura that morphs smoothly between row border and floating bubble.
        if (shadowAlpha > 0.05f)
            draw.AddRectFilled(pos + new Vector2(0, 3 * G), max + new Vector2(0, 4 * G),
                ImGui.GetColorU32(new Vector4(0, 0, 0, 0.34f * shadowAlpha)), r + 1 * G);
        draw.AddRect(pos - new Vector2(2 * G), max + new Vector2(2 * G),
            ImGui.GetColorU32(WithAlpha(Accent, 0.28f * frame.BorderAlpha)), r + 2 * G, ImDrawFlags.None, 2.2f * G);
        if (frame.FillAlpha > 0.001f)
            draw.AddRectFilled(pos, max, ImGui.GetColorU32(WithAlpha(bubbleBg, frame.FillAlpha)), r);
        draw.AddRect(pos, max, ImGui.GetColorU32(WithAlpha(Highlight, 0.94f * frame.BorderAlpha)), r, ImDrawFlags.None, 1.5f * G);

        DrawBubbleContent(draw, pos, max, frame.Title, frame.Badge, frame.ContentAlpha);
    }

    public static void Icon(FontAwesomeIcon icon, Vector2 center, Vector4 color) =>
        Icon(ImGui.GetWindowDrawList(), icon, center, color);

    public static void Icon(ImDrawListPtr draw, FontAwesomeIcon icon, Vector2 center, Vector4 color)
    {
        ImGui.PushFont(UiBuilder.IconFont);
        var text = icon.ToIconString();
        draw.AddText(center - ImGui.CalcTextSize(text) / 2, ImGui.GetColorU32(color), text);
        ImGui.PopFont();
    }

    // All coordinates are screen pixels. Clipping here also keeps long file names out of the scroll range.
    public static void Label(Vector2 start, float width, string text, Vector4 color) =>
        Label(ImGui.GetWindowDrawList(), start, width, text, color);

    public static void Label(ImDrawListPtr draw, Vector2 start, float width, string text, Vector4 color)
    {
        if (width <= 0) return;
        var h = ImGui.GetFontSize();
        var truncated = ImGui.CalcTextSize(text).X > width;
        var end = start.X + width - (truncated ? h : 0);
        draw.PushClipRect(new Vector2(start.X, start.Y - h), new Vector2(Math.Max(start.X, end), start.Y + h), true);
        draw.AddText(start - new Vector2(0, h / 2), ImGui.GetColorU32(color), text);
        draw.PopClipRect();
        if (truncated && width > h) draw.AddText(new Vector2(end, start.Y - h / 2), ImGui.GetColorU32(color), "…");
    }

    private sealed class MarqueeEntry
    {
        public readonly TextMarqueeAnimation Anim = new();
        public int LastFrame;
    }

    private static readonly Dictionary<uint, MarqueeEntry> Marquees = [];

    public static void EndMarqueeFrame()
    {
        if (Marquees.Count == 0) return;
        var frame = ImGui.GetFrameCount();
        List<uint>? stale = null;
        foreach (var (id, entry) in Marquees)
            if (frame - entry.LastFrame > 2)
                (stale ??= []).Add(id);
        if (stale != null)
            foreach (var id in stale) Marquees.Remove(id);
    }

    public static void CancelAllMarquees(bool clear = false)
    {
        foreach (var entry in Marquees.Values) entry.Anim.Reset();
        if (clear) Marquees.Clear();
    }

    public static void MarqueeLabel(uint id, Vector2 start, float width, string text, Vector4 color, bool hovered, float dt = -1f) =>
        MarqueeLabel(ImGui.GetWindowDrawList(), id, start, width, text, color, hovered, dt);

    public static void MarqueeLabel(ImDrawListPtr draw, uint id, Vector2 start, float width, string text, Vector4 color, bool hovered, float dt = -1f)
    {
        if (width <= 0 || string.IsNullOrEmpty(text)) return;
        var textWidth = ImGui.CalcTextSize(text).X;
        if (textWidth <= width + 0.5f)
        {
            if (Marquees.TryGetValue(id, out var idle))
            {
                idle.Anim.Reset();
                idle.LastFrame = ImGui.GetFrameCount();
            }
            Label(draw, start, width, text, color);
            return;
        }

        if (!Marquees.TryGetValue(id, out var entry))
            Marquees[id] = entry = new MarqueeEntry();
        entry.LastFrame = ImGui.GetFrameCount();
        var overflow = textWidth - width + 4 * G;
        var actualDt = dt >= 0f ? dt : Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        var offset = entry.Anim.Step(hovered, overflow, text, actualDt, 38f * G);
        if (!hovered && offset <= 0.5f)
        {
            Label(draw, start, width, text, color);
            return;
        }

        var h = ImGui.GetFontSize();
        draw.PushClipRect(new Vector2(start.X, start.Y - h), new Vector2(start.X + width, start.Y + h), true);
        draw.AddText(new Vector2(start.X - offset, start.Y - h / 2), ImGui.GetColorU32(color), text);
        draw.PopClipRect();
    }

    public static void BeginHint()
    {
        // The main and mini windows are flush with their player bars. Tooltips need their own padding.
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 8) * G);
        ImGui.BeginTooltip();
        ImGui.PopStyleVar();
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + 440 * G);
    }

    public static void EndHint()
    {
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private sealed class ComboEntry
    {
        public readonly ComboPopupAnimation Anim = new();
        public int LastFrame;
    }

    private static readonly Dictionary<uint, ComboEntry> Combos = [];

    public static bool AnyComboOpen
    {
        get
        {
            foreach (var entry in Combos.Values)
                if (entry.Anim.IsOpen) return true;
            return false;
        }
    }

    public static bool AnyComboVisible
    {
        get
        {
            foreach (var entry in Combos.Values)
                if (entry.Anim.Visible) return true;
            return false;
        }
    }

    public static void EndComboFrame()
    {
        var frame = ImGui.GetFrameCount();
        foreach (var entry in Combos.Values)
            if (entry.LastFrame != frame && entry.Anim.Visible)
                entry.Anim.Cancel();
    }

    public static void CancelAllCombos(bool clear = false)
    {
        foreach (var entry in Combos.Values) entry.Anim.Cancel();
        if (clear) Combos.Clear();
    }

    private static void CloseOtherCombos(ComboPopupAnimation active)
    {
        foreach (var entry in Combos.Values)
            if (!ReferenceEquals(entry.Anim, active) && entry.Anim.IsOpen)
                entry.Anim.Close();
    }

    private static readonly SecondaryOverlayAnimation Overlay = new();
    private static readonly TooltipCardAnimation SubHintAnim = new();
    private static string activeTooltipText = "";
    private static string? requestedTooltipText;
    private static Vector2 requestedTooltipCursor;
    private static int requestedTooltipFrame = -1;
    private static ulong activeSubHintOwner;
    private static string activeSubHintText = "";
    private static float activeSubHintWrap = 440f;
    private static ulong requestedSubHintOwner;
    private static string? requestedSubHintText;
    private static RectF requestedSubHintRect;
    private static float requestedSubHintWrap = 440f;
    private static bool requestedSubHintSmoothPos;
    private static int requestedSubHintFrame = -1;
    private static string cachedWrapText = "";
    private static float cachedWrapWidth, cachedWrapFontSize;
    private static string[] cachedWrapLines = [];
    private static Vector2 cachedWrapBoxSize;

    public static SecondaryOverlayAnimation OverlayAnim => Overlay;
    public static bool IsContextMenuOpen => Overlay.IsContextMenuOpen;
    public static bool IsContextMenuVisible => Overlay.IsContextMenuVisible;
    public static string ActiveTooltipText => activeTooltipText;

    private static (string[] Lines, Vector2 BoxSize) WrapTooltipLines(string text, float maxWidth)
    {
        var fontSize = ImGui.GetFontSize();
        if (text == cachedWrapText && MathF.Abs(maxWidth - cachedWrapWidth) < 0.5f && MathF.Abs(fontSize - cachedWrapFontSize) < 0.01f)
            return (cachedWrapLines, cachedWrapBoxSize);

        var lines = new List<string>();
        var maxLineW = 0f;
        var limit = MathF.Max(40f, maxWidth);
        foreach (var raw in text.Split('\n'))
        {
            var paragraph = raw.TrimEnd('\r');
            if (paragraph.Length == 0)
            {
                lines.Add("");
                continue;
            }
            var fullW = ImGui.CalcTextSize(paragraph).X;
            if (fullW <= limit)
            {
                lines.Add(paragraph);
                if (fullW > maxLineW) maxLineW = fullW;
                continue;
            }
            var start = 0;
            while (start < paragraph.Length)
            {
                var bestEnd = start + 1;
                var lastSpace = -1;
                var lo = start + 1;
                var hi = paragraph.Length;
                while (lo <= hi)
                {
                    var mid = (lo + hi) / 2;
                    if (ImGui.CalcTextSize(paragraph.Substring(start, mid - start)).X <= limit)
                    {
                        bestEnd = mid;
                        lo = mid + 1;
                    }
                    else hi = mid - 1;
                }
                if (bestEnd < paragraph.Length)
                {
                    for (var i = bestEnd; i > start; i--)
                        if (paragraph[i - 1] == ' ')
                        {
                            lastSpace = i;
                            break;
                        }
                    if (lastSpace > start + (bestEnd - start) / 2)
                        bestEnd = lastSpace;
                }
                var segment = paragraph.Substring(start, bestEnd - start).TrimEnd(' ');
                lines.Add(segment);
                var segW = ImGui.CalcTextSize(segment).X;
                if (segW > maxLineW) maxLineW = segW;
                start = bestEnd;
                while (start < paragraph.Length && paragraph[start] == ' ') start++;
            }
        }
        if (lines.Count == 0) lines.Add("");

        var lineH = ImGui.GetTextLineHeight();
        var lineStep = ImGui.GetTextLineHeightWithSpacing();
        var boxW = MathF.Ceiling(maxLineW + 20 * G);
        var boxH = MathF.Ceiling((lines.Count - 1) * lineStep + lineH + 16 * G);
        cachedWrapText = text;
        cachedWrapWidth = maxWidth;
        cachedWrapFontSize = fontSize;
        cachedWrapLines = lines.ToArray();
        cachedWrapBoxSize = new Vector2(boxW, boxH);
        return (cachedWrapLines, cachedWrapBoxSize);
    }

    public static RectF MeasureTooltipRect(string text, Vector2 cursor)
    {
        var (_, size) = WrapTooltipLines(text, 440 * G);
        return SecondaryOverlayAnimation.PositionNearCursor(cursor, size, ImGui.GetIO().DisplaySize, G);
    }

    public static void DrawTooltipText(ImDrawListPtr draw, Vector2 start, float maxWidth, string text, Vector4 color)
    {
        if (text.Length == 0 || color.W <= 0.005f) return;
        var (lines, _) = WrapTooltipLines(text, maxWidth);
        var lineStep = ImGui.GetTextLineHeightWithSpacing();
        var col = ImGui.GetColorU32(color);
        var pos = start;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length > 0) draw.AddText(pos, col, lines[i]);
            pos.Y += lineStep;
        }
    }

    public static void DrawTooltipCard(ImDrawListPtr draw, RectF rect, float bgAlpha, float textAlpha, string text, float wrapWidth = 440f)
    {
        var alpha = ImGui.GetStyle().Alpha;
        var effBg = bgAlpha * alpha;
        var effText = textAlpha * alpha;
        if (effBg <= 0.005f || rect.Size.X <= 2f || rect.Size.Y <= 2f) return;
        var rounding = 5 * G;
        draw.AddRectFilled(rect.Min + new Vector2(0, 2 * G), rect.Max + new Vector2(0, 3 * G),
            ImGui.GetColorU32(new Vector4(0, 0, 0, 0.24f * effBg)), rounding + G);
        draw.AddRectFilled(rect.Min, rect.Max, ImGui.GetColorU32(WithAlpha(PopupBg, PopupBg.W * effBg)), rounding);
        if (effText > 0.005f && text.Length > 0)
        {
            draw.PushClipRect(rect.Min + new Vector2(1f, 1f), rect.Max - new Vector2(1f, 1f), false);
            DrawTooltipText(draw, rect.Min + new Vector2(10, 8) * G, wrapWidth * G, text, WithAlpha(Ink, effText));
            draw.PopClipRect();
        }
        draw.AddRect(rect.Min, rect.Max, ImGui.GetColorU32(WithAlpha(Edge, Edge.W * effBg)), rounding);
    }

    public static void Hint(string text)
    {
        if (text.Length == 0 || AnyComboVisible || Overlay.IsContextMenuOpen ||
            !ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) return;
        ShowTooltip(text);
    }

    public static RectF ShowTooltip(string text)
    {
        var mouse = ImGui.GetMousePos();
        requestedTooltipText = text;
        requestedTooltipCursor = mouse;
        requestedTooltipFrame = ImGui.GetFrameCount();
        if (Overlay.Kind == SecondaryOverlayKind.Tooltip && Overlay.Visible)
            return Overlay.CurrentFrame.Rect;
        return MeasureTooltipRect(text, mouse);
    }

    public static void RequestAnchoredTooltip(string text, RectF targetRect, uint ownerKey = 0, float wrapWidth = 320f, bool smoothPosition = true)
    {
        requestedSubHintOwner = (2UL << 32) | ownerKey;
        requestedSubHintText = text;
        requestedSubHintRect = targetRect;
        requestedSubHintWrap = wrapWidth;
        requestedSubHintSmoothPos = smoothPosition;
        requestedSubHintFrame = ImGui.GetFrameCount();
    }

    public static void CancelTooltip()
    {
        Overlay.CancelTooltip();
        requestedTooltipText = null;
        requestedTooltipFrame = -1;
    }

    public static void CancelFloatingOverlays(bool clear = false)
    {
        Overlay.Cancel();
        SubHintAnim.Cancel();
        requestedTooltipText = null;
        requestedTooltipFrame = -1;
        requestedSubHintText = null;
        requestedSubHintFrame = -1;
        activeSubHintOwner = 0;
        if (clear)
        {
            activeTooltipText = "";
            activeSubHintText = "";
            cachedWrapText = "";
            cachedWrapLines = [];
        }
    }

    public static void EndFloatingOverlays(Action<ImDrawListPtr, RectF, float>? drawMenuContent = null, string? menuSubHint = null)
    {
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        var frameCount = ImGui.GetFrameCount();
        var hasTooltipRequest = requestedTooltipFrame == frameCount && requestedTooltipText is { Length: > 0 } && !AnyComboVisible;
        var nextTooltipText = hasTooltipRequest ? requestedTooltipText! : null;
        requestedTooltipText = null;
        var hasSubHintRequest = requestedSubHintFrame == frameCount && requestedSubHintText is { Length: > 0 };
        var nextSubHintText = hasSubHintRequest ? requestedSubHintText! : null;
        requestedSubHintText = null;

        if (Overlay.IsContextMenuOpen)
        {
            // ContextMenu was already stepped by DrawTrackMenu() before hit-catching.
        }
        else if (nextTooltipText != null)
        {
            // Transitions seamlessly from None, Tooltip, OR closing ContextMenu directly into Tooltip.
            activeTooltipText = nextTooltipText;
            var targetRect = MeasureTooltipRect(nextTooltipText, requestedTooltipCursor);
            Overlay.ShowTooltip(targetRect, dt);
        }
        else if (Overlay.Kind == SecondaryOverlayKind.ContextMenu)
        {
            Overlay.StepContextMenu(dt);
        }
        else
        {
            Overlay.HideTooltip(dt);
        }

        var fg = ImGui.GetForegroundDrawList();
        var frame = Overlay.CurrentFrame;
        if (frame.Visible)
        {
            var styleAlpha = ImGui.GetStyle().Alpha;
            var bgAlpha = frame.BgAlpha * styleAlpha;
            var rect = frame.Rect;
            if (bgAlpha > 0.005f && rect.Size.X > 2f && rect.Size.Y > 2f)
            {
                var rounding = 5 * G;
                var shadowStrength = frame.Kind == SecondaryOverlayKind.ContextMenu ? 0.28f : 0.24f;
                fg.AddRectFilled(rect.Min + new Vector2(0, 2.5f * G), rect.Max + new Vector2(0, 3.5f * G),
                    ImGui.GetColorU32(new Vector4(0, 0, 0, shadowStrength * bgAlpha)), rounding + G);
                fg.AddRectFilled(rect.Min, rect.Max, ImGui.GetColorU32(WithAlpha(PopupBg, PopupBg.W * bgAlpha)), rounding);
                fg.PushClipRect(rect.Min + new Vector2(1f, 1f), rect.Max - new Vector2(1f, 1f), false);

                var tipAlpha = frame.TooltipAlpha * styleAlpha;
                if (tipAlpha > 0.005f && activeTooltipText.Length > 0)
                    DrawTooltipText(fg, rect.Min + new Vector2(10, 8) * G, 440 * G, activeTooltipText, WithAlpha(Ink, tipAlpha));

                var menuAlpha = frame.MenuAlpha * styleAlpha;
                if (menuAlpha > 0.005f && drawMenuContent != null)
                    drawMenuContent(fg, rect, menuAlpha);

                fg.PopClipRect();
                fg.AddRect(rect.Min, rect.Max, ImGui.GetColorU32(WithAlpha(Edge, Edge.W * bgAlpha)), rounding);
            }
        }

        if (frame.Visible && menuSubHint is { Length: > 0 } && frame.MenuInteractive && !frame.Morphing)
        {
            const ulong menuOwner = 1UL << 32;
            if (activeSubHintOwner != menuOwner)
            {
                SubHintAnim.Cancel();
                activeSubHintOwner = menuOwner;
            }
            activeSubHintText = menuSubHint;
            activeSubHintWrap = 440f;
            var subRect = MeasureTooltipRect(menuSubHint, ImGui.GetMousePos());
            SubHintAnim.Show(subRect, dt, smoothPosition: false);
        }
        else if (nextSubHintText != null)
        {
            if (activeSubHintOwner != requestedSubHintOwner)
            {
                SubHintAnim.Cancel();
                activeSubHintOwner = requestedSubHintOwner;
            }
            activeSubHintText = nextSubHintText;
            activeSubHintWrap = requestedSubHintWrap;
            SubHintAnim.Show(requestedSubHintRect, dt, requestedSubHintSmoothPos);
        }
        else
        {
            SubHintAnim.Hide(dt);
            if (!SubHintAnim.Visible) activeSubHintOwner = 0;
        }

        var subFrame = SubHintAnim.CurrentFrame;
        if (subFrame.Visible && activeSubHintText.Length > 0)
            DrawTooltipCard(fg, subFrame.Rect, subFrame.BgAlpha, subFrame.TextAlpha, activeSubHintText, wrapWidth: activeSubHintWrap);
    }

    public static bool Combo(string label, ref int index, string[] items, float width, bool highlight = false, string[]? itemHints = null)
    {
        var key = ImGui.GetID(label);
        if (!Combos.TryGetValue(key, out var entry)) Combos[key] = entry = new();
        entry.LastFrame = ImGui.GetFrameCount();
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        var visibleEnd = label.IndexOf("##", StringComparison.Ordinal);
        var visibleLabel = visibleEnd < 0 ? label : label[..visibleEnd];
        var changed = AnimatedCombo(label, key, ref index, items, MathF.Max(1f, width), entry.Anim, dt, highlight, itemHints);
        if (visibleLabel.Length > 0)
        {
            ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(visibleLabel);
        }
        return changed;
    }

    private static bool AnimatedCombo(string id, uint key, ref int index, string[] items, float width, ComboPopupAnimation anim, float dt, bool highlight = false, string[]? itemHints = null)
    {
        var preview = (uint)index < items.Length ? items[index] : "";
        var pos = ImGui.GetCursorScreenPos();
        var h = ImGui.GetFrameHeight();
        var size = new Vector2(width, h);
        var clicked = ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var draw = ImGui.GetWindowDrawList();
        var fill = highlight
            ? (active || anim.IsOpen ? Rgb(0x44405C) : hovered ? Hover : Tint)
            : (active || anim.IsOpen ? Rgb(0x44405C) : hovered ? Rgb(0x3A3A46) : Rgb(0x2E2E36));
        draw.AddRectFilled(pos, pos + size, ImGui.GetColorU32(fill), 4 * G);
        if (anim.IsOpen)
            draw.AddRect(pos, pos + size, ImGui.GetColorU32(WithAlpha(Highlight, 0.65f)), 4 * G);
        MarqueeLabel(draw, unchecked(key * 31u + 1u), pos + new Vector2(9 * G, h * 0.5f),
            MathF.Max(0f, width - 28 * G), preview, highlight ? Highlight : Ink, hovered && !anim.IsOpen, dt);
        Icon(draw, anim.IsOpen ? FontAwesomeIcon.ChevronUp : FontAwesomeIcon.ChevronDown,
            pos + new Vector2(width - 13 * G, h * 0.5f), highlight ? Highlight : Muted);

        if (items.Length == 0)
        {
            anim.Cancel();
            return false;
        }

        var anchor = new RectF(pos, pos + size);
        var padY = MathF.Round(5 * G);
        var display = ImGui.GetIO().DisplaySize;
        var contentHeight = items.Length * h + padY * 2 + 2f;
        var maxPopupHeight = MathF.Max(h * 4 + padY * 2 + 2f, MathF.Min(320 * G, display.Y > 0f ? display.Y * 0.45f : 320 * G));
        var fullHeight = MathF.Min(contentHeight, maxPopupHeight);
        var scrollable = contentHeight > maxPopupHeight + 0.5f;
        var desiredWidth = width;
        var itemPad = (scrollable ? 28 : 20) * G;
        for (var i = 0; i < items.Length; i++)
            desiredWidth = MathF.Max(desiredWidth, ImGui.CalcTextSize(items[i]).X + itemPad);
        var maxPopupWidth = MathF.Max(width, MathF.Min(360 * G, display.X > 0f ? MathF.Max(width, display.X - 16f) : 360 * G));
        var popupWidth = MathF.Min(desiredWidth, maxPopupWidth);

        var justOpened = false;
        var keepHostFocus = false;
        if (clicked)
        {
            if (anim.IsOpen)
            {
                anim.Close();
                keepHostFocus = true;
            }
            else
            {
                CloseOtherCombos(anim);
                CancelTooltip();
                Overlay.CloseContextMenu();
                anim.Open(anchor, fullHeight, display.Y);
                justOpened = true;
            }
        }
        else if (anim.Visible && ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId))
        {
            anim.Cancel();
        }
        if (anim.Visible)
        {
            anim.UpdateAnchor(anchor);
            var winPos = ImGui.GetWindowPos();
            var winMax = winPos + ImGui.GetWindowSize();
            if (anchor.Max.Y <= winPos.Y || anchor.Min.Y >= winMax.Y)
                anim.Cancel();
        }

        if (!anim.Step(dt))
        {
            if (keepHostFocus) ImGui.SetWindowFocus();
            return false;
        }

        var popupRect = anim.CurrentPopupRect(popupWidth, display.X, 3 * G);
        if (anim.IsOpen && !justOpened)
        {
            var mouse = ImGui.GetMousePos();
            var inPopup = mouse.X >= popupRect.Min.X && mouse.X <= popupRect.Max.X &&
                          mouse.Y >= popupRect.Min.Y && mouse.Y <= popupRect.Max.Y;
            if (ImGui.IsKeyPressed(ImGuiKey.Escape, false))
            {
                anim.Close();
                keepHostFocus = true;
            }
            else if ((ImGui.IsMouseClicked(ImGuiMouseButton.Left) || ImGui.IsMouseClicked(ImGuiMouseButton.Right)) &&
                     !inPopup && !hovered)
            {
                anim.Close();
            }
        }

        var changed = false;
        var hoveredIndex = -1;
        if (anim.IsOpen)
        {
            // Invisible hit-catcher window keeps clicks from leaking behind the popup while open;
            // the visible card always renders on ForegroundDrawList so it never ducks behind the main window while closing.
            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                        ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoSavedSettings |
                        ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking;
            if (!scrollable) flags |= ImGuiWindowFlags.NoScrollWithMouse;
            ImGui.SetNextWindowPos(popupRect.Min, ImGuiCond.Always);
            ImGui.SetNextWindowSize(popupRect.Size, ImGuiCond.Always);
            if (justOpened) ImGui.SetNextWindowFocus();
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0f, padY));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
            ImGui.PushStyleColor(ImGuiCol.WindowBg, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);
            var open = ImGui.Begin($"##acombo_{key:X8}", flags);
            if (open)
            {
                if (justOpened && scrollable)
                {
                    var visibleContent = MathF.Max(h, fullHeight - padY * 2f);
                    var maxScroll = MathF.Max(0f, items.Length * h - visibleContent);
                    var targetScroll = Math.Clamp(index * h - (visibleContent - h) * 0.5f, 0f, maxScroll);
                    ImGui.SetScrollY(targetScroll);
                }
                var popWidth = ImGui.GetContentRegionAvail().X;
                for (var i = 0; i < items.Length; i++)
                {
                    ImGui.PushID(i);
                    var itemClicked = ImGui.InvisibleButton("opt", new Vector2(popWidth, h));
                    if (ImGui.IsItemHovered()) hoveredIndex = i;
                    if (itemClicked)
                    {
                        if (index != i)
                        {
                            index = i;
                            changed = true;
                        }
                        anim.Close();
                        keepHostFocus = true;
                    }
                    ImGui.PopID();
                }
                anim.ScrollY = scrollable ? ImGui.GetScrollY() : 0f;
            }
            ImGui.End();
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(3);
        }

        if (keepHostFocus) ImGui.SetWindowFocus();

        var alpha = ImGui.GetStyle().Alpha * anim.Alpha;
        if (alpha > 0.005f && popupRect.Size.X > 2f && popupRect.Size.Y > 2f)
        {
            var fg = ImGui.GetForegroundDrawList();
            var rounding = 5 * G;
            var scrollY = scrollable ? anim.ScrollY : 0f;
            var textPadRight = scrollable ? 16 * G : 10 * G;
            fg.AddRectFilled(popupRect.Min, popupRect.Max, ImGui.GetColorU32(WithAlpha(PopupBg, PopupBg.W * alpha)), rounding);
            fg.PushClipRect(popupRect.Min + new Vector2(1f, 1f), popupRect.Max - new Vector2(1f, 1f), false);
            for (var i = 0; i < items.Length; i++)
            {
                var itemTop = popupRect.Min.Y + padY + i * h - scrollY;
                if (itemTop + h < popupRect.Min.Y || itemTop > popupRect.Max.Y) continue;
                var selected = index == i;
                var itemHover = anim.IsOpen && i == hoveredIndex;
                if (selected || itemHover)
                    fg.AddRectFilled(new(popupRect.Min.X + 1f, itemTop), new(popupRect.Max.X - 1f, itemTop + h),
                        ImGui.GetColorU32(WithAlpha(selected ? Accent : Hover, alpha)));
                MarqueeLabel(fg, unchecked(key * 31u + (uint)(i + 2)), new Vector2(popupRect.Min.X + 10 * G, itemTop + h * 0.5f),
                    MathF.Max(0f, popupRect.Size.X - 10 * G - textPadRight), items[i], WithAlpha(Ink, alpha), itemHover, dt);
            }
            if (scrollable && contentHeight > fullHeight + 0.5f)
            {
                var trackTop = popupRect.Min.Y + 4 * G;
                var trackBottom = popupRect.Max.Y - 4 * G;
                var trackHeight = MathF.Max(8 * G, trackBottom - trackTop);
                var thumbHeight = Math.Clamp(trackHeight * (fullHeight / contentHeight), 18 * G, trackHeight);
                var maxScroll = MathF.Max(1f, items.Length * h - MathF.Max(h, fullHeight - padY * 2f));
                var ratio = Math.Clamp(scrollY / maxScroll, 0f, 1f);
                var thumbTop = trackTop + (trackHeight - thumbHeight) * ratio;
                fg.AddRectFilled(new(popupRect.Max.X - 5 * G, thumbTop), new(popupRect.Max.X - 2 * G, thumbTop + thumbHeight),
                    ImGui.GetColorU32(WithAlpha(Muted, 0.55f * alpha)), 2 * G);
            }
            fg.PopClipRect();
            fg.AddRect(popupRect.Min, popupRect.Max, ImGui.GetColorU32(WithAlpha(Edge, Edge.W * alpha)), rounding);
            if (anim.IsOpen && hoveredIndex >= 0 && itemHints != null && hoveredIndex < itemHints.Length &&
                itemHints[hoveredIndex] is { Length: > 0 } itemHint)
            {
                var (_, tipSize) = WrapTooltipLines(itemHint, 320 * G);
                var pad = 6 * G;
                var tipX = popupRect.Min.X - pad - tipSize.X;
                if (tipX < pad)
                {
                    tipX = popupRect.Max.X + pad;
                    if (display.X > 0f && tipX + tipSize.X > display.X - pad)
                        tipX = Math.Clamp(popupRect.Min.X - pad - tipSize.X, pad, MathF.Max(pad, display.X - tipSize.X - pad));
                }
                var rowTop = popupRect.Min.Y + padY + hoveredIndex * h - scrollY;
                var tipY = rowTop + (h - tipSize.Y) * 0.5f;
                if (display.Y > 0f)
                    tipY = Math.Clamp(tipY, pad, MathF.Max(pad, display.Y - tipSize.Y - pad));
                RequestAnchoredTooltip(itemHint, new(new(tipX, tipY), new(tipX + tipSize.X, tipY + tipSize.Y)),
                    ownerKey: key, wrapWidth: 320f, smoothPosition: true);
            }
        }

        return changed;
    }

    public static bool IconButton(string id, FontAwesomeIcon icon, string hint, float size = 30, bool primary = false, bool enabled = true, bool round = false)
    {
        var pos = ImGui.GetCursorScreenPos();
        var radius = size * G / 2;
        ImGui.BeginDisabled(!enabled);
        var result = ImGui.InvisibleButton(id, new Vector2(radius * 2));
        var hover = ImGui.IsItemHovered();
        var draw = ImGui.GetWindowDrawList();
        var pressed = ImGui.IsItemActive();
        var bg = primary && enabled ? (pressed ? AccentActive : hover ? AccentHover : Accent)
            : pressed ? Accent : hover ? Hover : round ? Raised : Vector4.Zero;
        draw.AddRectFilled(pos, pos + new Vector2(radius * 2), ImGui.GetColorU32(bg), round ? radius : 4 * G);
        Icon(icon, pos + new Vector2(radius), hover || round ? Ink : Muted);
        ImGui.EndDisabled();
        Hint(hint);
        return result;
    }

    public static void Bars(Vector2 center, float factor = 1) =>
        Bars(ImGui.GetWindowDrawList(), center, factor);

    public static void Bars(ImDrawListPtr draw, Vector2 center, float factor = 1)
    {
        ReadOnlySpan<float> heights = [6, 14, 21, 11, 16, 7];
        for (var i = 0; i < heights.Length; i++)
        {
            var p = center + new Vector2(i * 4 - 11.25f, -heights[i] / 2) * G * factor;
            draw.AddRectFilled(p, p + new Vector2(2.5f, heights[i]) * G * factor, ImGui.GetColorU32(Highlight), G);
        }
    }
}

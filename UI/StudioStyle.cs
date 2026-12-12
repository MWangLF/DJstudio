using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;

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
    public static readonly Vector4 Warning = new(.96f, .72f, .28f, 1);
    public static float CardRadius => 6 * G;
    private static Vector4 Rgb(int c, byte alpha = 255) => new((c >> 16) / 255f, (c >> 8 & 255) / 255f, (c & 255) / 255f, alpha / 255f);

    private static readonly (ImGuiCol, Vector4)[] Theme =
    [
        (ImGuiCol.ChildBg, Vector4.Zero), (ImGuiCol.PopupBg, Rgb(0x1C1C21, 252)),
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
        ImGui.PushStyleColor(ImGuiCol.WindowBg, mini ? Rgb(0x16161A, 232) : Rgb(0x19191B, 248));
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

    public static void DrawPanel(Vector2 min, Vector2 max, Vector4 background)
    {
        var draw = ImGui.GetWindowDrawList();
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

    public static void Icon(FontAwesomeIcon icon, Vector2 center, Vector4 color)
    {
        ImGui.PushFont(UiBuilder.IconFont);
        var text = icon.ToIconString();
        ImGui.GetWindowDrawList().AddText(center - ImGui.CalcTextSize(text) / 2, ImGui.GetColorU32(color), text);
        ImGui.PopFont();
    }

    // All coordinates are screen pixels. Clipping here also keeps long file names out of the scroll range.
    public static void Label(Vector2 start, float width, string text, Vector4 color)
    {
        if (width <= 0) return;
        var draw = ImGui.GetWindowDrawList();
        var h = ImGui.GetFontSize();
        var truncated = ImGui.CalcTextSize(text).X > width;
        var end = start.X + width - (truncated ? h : 0);
        draw.PushClipRect(new Vector2(start.X, start.Y - h), new Vector2(Math.Max(start.X, end), start.Y + h), true);
        draw.AddText(start - new Vector2(0, h / 2), ImGui.GetColorU32(color), text);
        draw.PopClipRect();
        if (truncated && width > h) draw.AddText(new Vector2(end, start.Y - h / 2), ImGui.GetColorU32(color), "…");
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

    public static void Hint(string text)
    {
        if (text.Length == 0 || !ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) return;
        BeginHint();
        ImGui.TextUnformatted(text);
        EndHint();
    }

    public static bool Combo(string label, ref int index, string[] items, bool highlight = false)
    {
        var preview = (uint)index < items.Length ? items[index] : "";
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 6) * G);
        if (highlight)
        {
            ImGui.PushStyleColor(ImGuiCol.FrameBg, Tint);
            ImGui.PushStyleColor(ImGuiCol.Text, Highlight);
        }
        var open = ImGui.BeginCombo(label, preview);
        if (highlight) ImGui.PopStyleColor(2);
        ImGui.PopStyleVar();
        if (!open) return false;

        // BeginCombo uses FramePadding.X as the horizontal inset of the popup. Selectable
        // extends by half the item spacing, but the default clip also trims half that inset.
        var style = ImGui.GetStyle();
        var inset = MathF.Ceiling(style.FramePadding.X);
        var border = style.PopupBorderSize;
        var draw = ImGui.GetWindowDrawList();
        var windowX = ImGui.GetWindowPos().X;
        var left = windowX + border;
        var right = windowX + ImGui.GetWindowWidth() - border;
        if (ImGui.GetScrollMaxY() > 0) right -= style.ScrollbarSize;
        ImGui.PushClipRect(new(left, draw.GetClipRectMin().Y), new(right, draw.GetClipRectMax().Y), false);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(2 * inset, 0));
        ImGui.PushStyleVar(ImGuiStyleVar.SelectableTextAlign, new Vector2(0, .5f));
        ImGui.PushStyleColor(ImGuiCol.Header, Accent);
        var changed = false;
        for (var i = 0; i < items.Length; i++)
        {
            ImGui.PushID(i);
            var selected = index == i;
            if (ImGui.Selectable(items[i], selected, ImGuiSelectableFlags.None, new Vector2(0, ImGui.GetFrameHeight())) && !selected)
            {
                index = i;
                changed = true;
            }
            if (selected) ImGui.SetItemDefaultFocus();
            ImGui.PopID();
        }
        ImGui.PopStyleColor();
        ImGui.PopStyleVar(2);
        ImGui.PopClipRect();
        ImGui.EndCombo();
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

    public static void Bars(Vector2 center, float factor = 1)
    {
        var draw = ImGui.GetWindowDrawList();
        ReadOnlySpan<float> heights = [6, 14, 21, 11, 16, 7];
        for (var i = 0; i < heights.Length; i++)
        {
            var p = center + new Vector2(i * 4 - 11.25f, -heights[i] / 2) * G * factor;
            draw.AddRectFilled(p, p + new Vector2(2.5f, heights[i]) * G * factor, ImGui.GetColorU32(Highlight), G);
        }
    }
}

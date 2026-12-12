using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using DJstudio.Game;

namespace DJstudio.UI;

internal sealed class EmotePicker(EmoteCatalog catalog, ITextureProvider textures, CancellationToken lifetime)
{
    private const string Popup = "选择表情##DJstudioEmotes";
    private IReadOnlyList<EmoteChoice>? entries;
    private Task<IReadOnlyList<EmoteChoice>>? loading;
    private string query = "";
    private string? error;
    private bool focusSearch;

    public void Open()
    {
        query = "";
        error = null;
        focusSearch = true;
        if (entries is null && loading is null)
            loading = Task.Run(() => catalog.Read(lifetime), lifetime);
        ImGui.OpenPopup(Popup);
    }

    public EmoteChoice? Draw()
    {
        if (loading is { IsCompleted: true } task)
        {
            loading = null;
            try { entries = task.GetAwaiter().GetResult(); }
            catch (Exception ex) { error = ex.Message; }
        }

        ImGui.SetNextWindowSize(new Vector2(550, 415), ImGuiCond.FirstUseEver);
        if (!ImGui.BeginPopupModal(Popup, ImGuiWindowFlags.NoSavedSettings))
            return null;
        if (focusSearch)
        {
            ImGui.SetKeyboardFocusHere();
            focusSearch = false;
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##EmoteSearch", "搜索表情名称、/指令或 ID", ref query, 256);
        if (loading is not null)
            ImGui.TextDisabled("正在读取表情…");
        if (error is not null)
            ImGui.TextWrapped(error);

        EmoteChoice? selected = null;
        if (ImGui.BeginChild("表情结果", new Vector2(0, -ImGui.GetFrameHeightWithSpacing())))
        {
            var search = query.Trim();
            var count = 0;
            foreach (var entry in entries ?? [])
            {
                if (!entry.Matches(search))
                    continue;
                count++;
                var height = ImGui.GetFrameHeight();
                var cursor = ImGui.GetCursorScreenPos();
                var width = ImGui.GetContentRegionAvail().X;
                ImGui.PushID(unchecked((int)entry.Id));
                if (ImGui.Selectable("##Emote", false, ImGuiSelectableFlags.None, new Vector2(0, height)))
                    selected = entry;
                if (ImGui.IsItemVisible())
                {
                    var offset = height + 6 * StudioStyle.G;
                    var text = $"{entry.Name}    {entry.Command}    #{entry.Id}";
                    StudioStyle.Label(cursor + new Vector2(offset, height / 2), width - offset, text, StudioStyle.Ink);
                    if (entry.Icon != 0 && textures.TryGetFromGameIcon(new GameIconLookup(entry.Icon), out var icon) &&
                        icon.TryGetWrap(out var texture, out _))
                        ImGui.GetWindowDrawList().AddImage(texture.Handle, cursor, cursor + new Vector2(height));
                    if (ImGui.IsItemHovered() && ImGui.CalcTextSize(text).X > width - offset) StudioStyle.Hint(text);
                }
                ImGui.PopID();
            }
            if (count == 0 && entries is not null)
                ImGui.TextDisabled("没有匹配的表情。");
        }
        ImGui.EndChild();
        if (ImGui.Button("关闭") || selected is not null)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
        return selected;
    }
}

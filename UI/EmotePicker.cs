using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using DJstudio.Game;
using static DJstudio.Core.I18n;

namespace DJstudio.UI;

internal sealed class EmotePicker(EmoteCatalog catalog, ITextureProvider textures, CancellationToken lifetime)
{
    private static string Popup => $"{T("picker.emote_title")}###DJstudioEmotes";
    private IReadOnlyList<EmoteChoice>? entries;
    private Task<IReadOnlyList<EmoteChoice>>? loading;
    private string query = "";
    private string? error;
    private bool focusSearch;
    private bool openRequested;

    public void Open()
    {
        query = "";
        error = null;
        focusSearch = true;
        if (entries is null && loading is null)
            loading = Task.Run(() => catalog.Read(lifetime), lifetime);
        openRequested = true;
    }

    public EmoteChoice? Draw()
    {
        if (loading is { IsCompleted: true } task)
        {
            loading = null;
            try { entries = task.GetAwaiter().GetResult(); }
            catch (Exception ex) { error = ex.Message; }
        }

        if (openRequested)
        {
            openRequested = false;
            ImGui.OpenPopup(Popup);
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
        ImGui.InputTextWithHint("##EmoteSearch", T("picker.emote_hint"), ref query, 256);
        if (loading is not null)
            ImGui.TextDisabled(T("picker.emote_loading"));
        if (error is not null)
            ImGui.TextWrapped(error);

        EmoteChoice? selected = null;
        if (ImGui.BeginChild("##emote_results", new Vector2(0, -ImGui.GetFrameHeightWithSpacing())))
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
                ImGui.TextDisabled(T("picker.emote_none"));
        }
        ImGui.EndChild();
        if (ImGui.Button($"{T("common.close")}##close_emotes") || selected is not null)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
        return selected;
    }
}

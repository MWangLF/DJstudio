using System.Numerics;
using Dalamud.Bindings.ImGui;
using DJstudio.Core;
using DJstudio.Core.Mods;
using DJstudio.Penumbra;
using static DJstudio.Core.I18n;

namespace DJstudio.UI;

internal sealed class ModPathPicker(PenumbraBrowse browse, CancellationToken lifetime)
{
    private static string Popup => $"{T("picker.mod_title")}###DJstudioModPaths";
    private Task<ModBrowseSnapshot>? listTask;
    private Task<(IReadOnlyList<PenumbraSoundPath> Paths, LocalizedText Error)>? pathTask;
    private ModBrowseSnapshot? snapshot;
    private ModBrowseItem? selected;
    private IReadOnlyList<PenumbraSoundPath> paths = [];
    private string? directoryToSelect;
    private LocalizedText error;
    private string modFilter = "";
    private string pathFilter = "";
    private bool openRequested;

    public void Open(string? directory)
    {
        modFilter = "";
        pathFilter = "";
        Refresh(directory);
        openRequested = true;
    }

    public string? Draw()
    {
        Poll();
        if (openRequested)
        {
            openRequested = false;
            ImGui.OpenPopup(Popup);
        }
        ImGui.SetNextWindowSize(new Vector2(760, 450), ImGuiCond.FirstUseEver);
        if (!ImGui.BeginPopupModal(Popup, ImGuiWindowFlags.NoSavedSettings))
            return null;

        ImGui.BeginDisabled(listTask is not null);
        if (ImGui.Button($"{T("picker.mod_refresh")}##refresh_mods"))
            Refresh(selected?.Directory);
        ImGui.EndDisabled();
        if (listTask is not null || pathTask is not null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(T("picker.mod_loading"));
        }
        if (!error.IsEmpty)
            ImGui.TextWrapped(error.Resolve());

        var available = ImGui.GetContentRegionAvail();
        var height = Math.Max(68, available.Y - ImGui.GetFrameHeightWithSpacing());
        if (ImGui.BeginChild("##installed_mods", new Vector2(Math.Max(155, available.X * 0.34f), height)))
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##ModFilter", T("picker.mod_filter"), ref modFilter, 256);
            if (ImGui.BeginChild("##mod_list", Vector2.Zero))
            {
                var filter = modFilter.Trim();
                foreach (var mod in snapshot?.Mods ?? [])
                {
                    if (!Matches(mod.Name, filter) && !Matches(mod.Directory, filter))
                        continue;
                    ImGui.PushID(mod.Directory);
                    if (ImGui.Selectable($"{Label(mod.Name)}###Mod", mod == selected))
                        SelectMod(mod);
                    StudioStyle.Hint(mod.Directory);
                    ImGui.PopID();
                }
            }
            ImGui.EndChild();
        }
        ImGui.EndChild();
        ImGui.SameLine();
        string? choice = null;
        if (ImGui.BeginChild("##path_filter_pane", new Vector2(0, height)))
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##PathFilter", T("picker.path_filter"), ref pathFilter, 256);
            if (ImGui.BeginChild("##sound_path_list", Vector2.Zero))
            {
                var filter = pathFilter.Trim();
                var count = 0;
                foreach (var path in paths)
                {
                    if (!Matches(path.GamePath, filter) && !Matches(path.Location, filter))
                        continue;
                    count++;
                    if (ImGui.Selectable(path.GamePath))
                        choice = path.GamePath;
                    StudioStyle.Hint(path.GamePath);
                    ImGui.TextDisabled(path.Location);
                }
                if (count == 0 && pathTask is null && listTask is null && error.IsEmpty)
                    ImGui.TextDisabled(T(selected is null ? "picker.mod_select_prompt" : paths.Count == 0 ? "picker.mod_no_scd" : "picker.mod_no_match"));
            }
            ImGui.EndChild();
        }
        ImGui.EndChild();

        if (ImGui.Button($"{T("common.close")}##close_modpaths") || choice is not null)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
        return choice;
    }

    private void Refresh(string? directory)
    {
        directoryToSelect = directory;
        selected = null;
        paths = [];
        pathTask = null;
        snapshot = null;
        error = LocalizedText.Empty;
        listTask ??= Task.Run(() => browse.GetModsAsync(lifetime), lifetime);
    }

    private void SelectMod(ModBrowseItem item)
    {
        var root = snapshot!.Root;
        selected = item;
        paths = [];
        error = LocalizedText.Empty;
        pathTask = Task.Run(() => ReadPaths(root, item.Directory), lifetime);
    }

    private (IReadOnlyList<PenumbraSoundPath>, LocalizedText) ReadPaths(string root, string directory)
    {
        try { return (PenumbraPathReader.Read(root, directory, lifetime), LocalizedText.Empty); }
        catch (Exception ex) { return ([], ex.Message); }
    }

    private void Poll()
    {
        if (listTask is { IsCompleted: true } getList)
        {
            listTask = null;
            try
            {
                snapshot = getList.GetAwaiter().GetResult();
                if (directoryToSelect is { } directory)
                {
                    var target = snapshot.Mods.FirstOrDefault(item => string.Equals(item.Directory, directory, StringComparison.OrdinalIgnoreCase));
                    if (target is not null)
                        SelectMod(target);
                    else
                        error = L("picker.mod_not_found");
                }
            }
            catch (Exception ex) { error = ex.Message; }
            directoryToSelect = null;
        }
        if (pathTask is { IsCompleted: true } read)
        {
            pathTask = null;
            if (!read.IsCanceled)
                (paths, error) = read.GetAwaiter().GetResult();
        }
    }

    private static bool Matches(string value, string filter) => value.Contains(filter, StringComparison.OrdinalIgnoreCase);
    private static string Label(string value) => value.Replace("##", "＃＃", StringComparison.Ordinal);
}

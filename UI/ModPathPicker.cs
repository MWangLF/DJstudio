using System.Numerics;
using Dalamud.Bindings.ImGui;
using DJstudio.Core.Mods;
using DJstudio.Penumbra;

namespace DJstudio.UI;

internal sealed class ModPathPicker(PenumbraBrowse browse, CancellationToken lifetime)
{
    private const string Popup = "选择 Penumbra 音效路径##DJstudioModPaths";
    private Task<ModBrowseSnapshot>? listTask;
    private Task<(IReadOnlyList<PenumbraSoundPath> Paths, string? Error)>? pathTask;
    private ModBrowseSnapshot? snapshot;
    private ModBrowseItem? selected;
    private IReadOnlyList<PenumbraSoundPath> paths = [];
    private string? directoryToSelect;
    private string? error;
    private string modFilter = "";
    private string pathFilter = "";

    public void Open(string? directory)
    {
        modFilter = "";
        pathFilter = "";
        Refresh(directory);
        ImGui.OpenPopup(Popup);
    }

    public string? Draw()
    {
        Poll();
        ImGui.SetNextWindowSize(new Vector2(760, 450), ImGuiCond.FirstUseEver);
        if (!ImGui.BeginPopupModal(Popup, ImGuiWindowFlags.NoSavedSettings))
            return null;

        ImGui.BeginDisabled(listTask is not null);
        if (ImGui.Button("刷新列表"))
            Refresh(selected?.Directory);
        ImGui.EndDisabled();
        if (listTask is not null || pathTask is not null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("正在读取…");
        }
        if (error is not null)
            ImGui.TextWrapped(error);

        var available = ImGui.GetContentRegionAvail();
        var height = Math.Max(68, available.Y - ImGui.GetFrameHeightWithSpacing());
        if (ImGui.BeginChild("已安装模组", new Vector2(Math.Max(155, available.X * 0.34f), height)))
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##ModFilter", "搜索模组", ref modFilter, 256);
            if (ImGui.BeginChild("模组列表", Vector2.Zero))
            {
                var filter = modFilter.Trim();
                foreach (var mod in snapshot?.Mods ?? [])
                {
                    if (!Matches(mod.Name, filter) && !Matches(mod.Directory, filter))
                        continue;
                    ImGui.PushID(mod.Directory);
                    if (ImGui.Selectable($"{Label(mod.Name)}###Mod", mod == selected))
                        SelectMod(mod);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(mod.Directory);
                    ImGui.PopID();
                }
            }
            ImGui.EndChild();
        }
        ImGui.EndChild();
        ImGui.SameLine();
        string? choice = null;
        if (ImGui.BeginChild("路径筛选", new Vector2(0, height)))
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##PathFilter", "搜索 SCD 路径或选项名称", ref pathFilter, 256);
            if (ImGui.BeginChild("音效路径列表", Vector2.Zero))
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
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(path.GamePath);
                    ImGui.TextDisabled(path.Location);
                }
                if (count == 0 && pathTask is null && listTask is null && error is null)
                    ImGui.TextDisabled(selected is null ? "请选择一个模组。" : paths.Count == 0 ? "该模组没有可用的 SCD 路径。" : "没有匹配的路径。");
            }
            ImGui.EndChild();
        }
        ImGui.EndChild();

        if (ImGui.Button("关闭") || choice is not null)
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
        error = null;
        listTask ??= Task.Run(() => browse.GetModsAsync(lifetime), lifetime);
    }

    private void SelectMod(ModBrowseItem item)
    {
        var root = snapshot!.Root;
        selected = item;
        paths = [];
        error = null;
        pathTask = Task.Run(() => ReadPaths(root, item.Directory), lifetime);
    }

    private (IReadOnlyList<PenumbraSoundPath>, string?) ReadPaths(string root, string directory)
    {
        try { return (PenumbraPathReader.Read(root, directory, lifetime), null); }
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
                        error = "Penumbra 已安装列表中找不到该模组。";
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

using System.Numerics;
using Dalamud.Bindings.ImGui;
using DJstudio.Core;
using DJstudio.Core.Mods;
using DJstudio.Penumbra;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed class ModAssociationPicker(PenumbraBrowse browse, PenumbraModLinker linker, CancellationToken lifetime)
{
    private static string EditPopup => $"{T("preset.mod_picker_title")}###DJstudioModAssoc";
    private static string ImportPopup => $"{T("preset.import_mods_title")}###DJstudioImportMods";

    private Task<ModBrowseSnapshot>? listTask;
    private Task<ModDetailsSnapshot>? detailTask;
    private ModBrowseSnapshot? snapshot;
    private ModBrowseItem? selectedMod;
    private ModDetailsSnapshot? details;
    private PenumbraModAssociation? draft;
    private string? editingOriginalDir;
    private bool useCustomPriority;
    private int customPriority;
    private Guid activeCollection;
    private string modFilter = "";
    private string? pendingSelectDir;
    private IReadOnlyList<PenumbraModAssociation> existingLinks = [];
    private LocalizedText error;
    private bool openEditRequested;

    // Import-current-collection modal state.
    private Task<IReadOnlyList<PenumbraModAssociation>>? captureTask;
    private IReadOnlyList<PenumbraModAssociation> capturedMods = [];
    private bool[] capturedChecked = [];
    private string importFilter = "";
    private LocalizedText importError;
    private bool openImportRequested;

    public void OpenAdd(Guid collectionId, IReadOnlyList<PenumbraModAssociation> currentLinks)
    {
        activeCollection = collectionId;
        existingLinks = currentLinks;
        editingOriginalDir = null;
        pendingSelectDir = null;
        selectedMod = null;
        details = null;
        draft = null;
        modFilter = "";
        error = LocalizedText.Empty;
        RefreshModList(null);
        openEditRequested = true;
    }

    public void OpenEdit(Guid collectionId, PenumbraModAssociation association, IReadOnlyList<PenumbraModAssociation> currentLinks)
    {
        activeCollection = collectionId;
        existingLinks = currentLinks;
        editingOriginalDir = association.ModDirectory;
        pendingSelectDir = association.ModDirectory;
        selectedMod = null;
        details = null;
        draft = association.Clone();
        useCustomPriority = draft.Priority.HasValue;
        customPriority = draft.Priority ?? 0;
        modFilter = "";
        error = LocalizedText.Empty;
        RefreshModList(association.ModDirectory);
        openEditRequested = true;
    }

    public void OpenImportCurrent(Guid collectionId, IReadOnlyList<PenumbraModAssociation> currentLinks)
    {
        activeCollection = collectionId;
        existingLinks = currentLinks;
        capturedMods = [];
        capturedChecked = [];
        importFilter = "";
        importError = LocalizedText.Empty;
        captureTask = Task.Run(() => linker.CaptureEnabledModsAsync(collectionId, lifetime), lifetime);
        openImportRequested = true;
    }

    public (string? OriginalDir, PenumbraModAssociation Association)? DrawEdit()
    {
        PollEdit();
        if (openEditRequested)
        {
            openEditRequested = false;
            ImGui.OpenPopup(EditPopup);
        }

        ImGui.SetNextWindowSize(new Vector2(740 * G, 460 * G), ImGuiCond.FirstUseEver);
        if (!ImGui.BeginPopupModal(EditPopup, ImGuiWindowFlags.NoSavedSettings))
            return null;

        ImGui.BeginDisabled(listTask != null);
        if (ImGui.Button($"{T("picker.mod_refresh")}##refresh_assoc_mods"))
            RefreshModList(selectedMod?.Directory ?? editingOriginalDir);
        ImGui.EndDisabled();
        if (listTask != null || detailTask != null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(T("picker.mod_loading"));
        }
        if (!error.IsEmpty)
            ImGui.TextColored(Warning, error.Resolve());

        var avail = ImGui.GetContentRegionAvail();
        var bodyH = MathF.Max(120 * G, avail.Y - ImGui.GetFrameHeightWithSpacing() - 6 * G);
        var leftW = MathF.Max(195 * G, avail.X * 0.36f);

        if (ImGui.BeginChild("##assoc_mod_list_pane", new Vector2(leftW, bodyH), true))
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##AssocModFilter", T("picker.mod_filter"), ref modFilter, 256);
            if (ImGui.BeginChild("##assoc_mod_list", Vector2.Zero))
            {
                var filter = modFilter.Trim();
                foreach (var mod in snapshot?.Mods ?? [])
                {
                    if (ActionPresetStore.IsSelfManagedModDirectory(mod.Directory))
                        continue;
                    if (!Matches(mod.Name, filter) && !Matches(mod.Directory, filter))
                        continue;
                    var linked = existingLinks.Any(x => string.Equals(x.ModDirectory, mod.Directory, StringComparison.OrdinalIgnoreCase));
                    var label = linked ? $"{Sanitize(mod.Name)}  [{T("preset.mod_linked_badge")}]" : Sanitize(mod.Name);
                    ImGui.PushID(mod.Directory);
                    if (ImGui.Selectable($"{label}###assoc_mod", selectedMod == mod))
                        SelectMod(mod, preserveExistingDraft: false);
                    Hint(mod.Directory);
                    ImGui.PopID();
                }
            }
            ImGui.EndChild();
        }
        ImGui.EndChild();

        ImGui.SameLine();
        if (ImGui.BeginChild("##assoc_mod_detail_pane", new Vector2(0, bodyH), true))
        {
            if (selectedMod == null || draft == null)
            {
                ImGui.TextDisabled(T("preset.mod_select_prompt"));
            }
            else
            {
                ImGui.TextColored(Highlight, draft.DisplayName);
                ImGui.TextDisabled(draft.ModDirectory);
                if (details != null)
                {
                    if (ImGui.SmallButton($"{T("preset.read_current_settings")}##read_cur_mod"))
                        ApplyCurrentFromDetails(details);
                    Hint(T("preset.read_current_hint"));
                }
                ImGui.Separator();
                var enabled = draft.Enabled;
                if (ImGui.Checkbox($"{T("preset.mod_enable_check")}##assoc_enabled", ref enabled))
                    draft.Enabled = enabled;
                ImGui.SameLine();
                if (ImGui.Checkbox($"{T("preset.override_priority")}##assoc_prio_chk", ref useCustomPriority))
                    draft.Priority = useCustomPriority ? customPriority : null;
                if (useCustomPriority)
                {
                    ImGui.SameLine();
                    ImGui.SetNextItemWidth(96 * G);
                    if (ImGui.InputInt("##assoc_prio_val", ref customPriority))
                        draft.Priority = customPriority;
                }

                ImGui.Separator();
                if (detailTask != null)
                {
                    ImGui.TextDisabled(T("picker.mod_loading"));
                }
                else if (details == null || details.Groups.Count == 0)
                {
                    ImGui.TextDisabled(T("preset.mod_no_groups"));
                }
                else
                {
                    if (ImGui.BeginChild("##assoc_groups_scroll", Vector2.Zero))
                        DrawOptionGroups(details, draft);
                    ImGui.EndChild();
                }
            }
        }
        ImGui.EndChild();

        (string? OriginalDir, PenumbraModAssociation Association)? result = null;
        if (ImGui.Button($"{T("common.cancel")}##cancel_assoc"))
            ImGui.CloseCurrentPopup();
        ImGui.SameLine();
        ImGui.BeginDisabled(draft == null || detailTask != null);
        if (Primary($"{T("preset.save_mod_btn")}##ok_assoc") && draft != null)
        {
            draft.Priority = useCustomPriority ? customPriority : null;
            result = (editingOriginalDir, draft.Clone());
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.EndPopup();
        return result;
    }

    public IReadOnlyList<PenumbraModAssociation>? DrawImportCurrent()
    {
        if (captureTask is { IsCompleted: true } done)
        {
            captureTask = null;
            try
            {
                capturedMods = done.GetAwaiter().GetResult();
                capturedChecked = new bool[capturedMods.Count];
                for (var i = 0; i < capturedMods.Count; i++)
                {
                    var dir = capturedMods[i].ModDirectory;
                    capturedChecked[i] = !existingLinks.Any(x => string.Equals(x.ModDirectory, dir, StringComparison.OrdinalIgnoreCase));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { importError = ex.Message; }
        }

        if (openImportRequested)
        {
            openImportRequested = false;
            ImGui.OpenPopup(ImportPopup);
        }

        ImGui.SetNextWindowSize(new Vector2(560 * G, 420 * G), ImGuiCond.FirstUseEver);
        if (!ImGui.BeginPopupModal(ImportPopup, ImGuiWindowFlags.NoSavedSettings))
            return null;

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##ImportModFilter", T("picker.mod_filter"), ref importFilter, 256);
        if (captureTask != null)
            ImGui.TextDisabled(T("picker.mod_loading"));
        if (!importError.IsEmpty)
            ImGui.TextColored(Warning, importError.Resolve());

        var avail = ImGui.GetContentRegionAvail();
        var listH = MathF.Max(100 * G, avail.Y - ImGui.GetFrameHeightWithSpacing() * 2 - 4 * G);
        if (ImGui.BeginChild("##import_mods_scroll", new Vector2(0, listH), true))
        {
            var filter = importFilter.Trim();
            var shown = 0;
            for (var i = 0; i < capturedMods.Count; i++)
            {
                var item = capturedMods[i];
                if (!Matches(item.DisplayName, filter) && !Matches(item.ModDirectory, filter))
                    continue;
                shown++;
                ImGui.PushID(i);
                ImGui.Checkbox($"##chk_{i}", ref capturedChecked[i]);
                ImGui.SameLine();
                var summary = item.OptionSummary(T("preset.mod_default_opts"));
                ImGui.TextUnformatted(item.DisplayName);
                Hint($"{item.ModDirectory}\n{summary}");
                ImGui.SameLine();
                ImGui.TextDisabled($"· {summary}");
                ImGui.PopID();
            }
            if (shown == 0 && captureTask == null && importError.IsEmpty)
                ImGui.TextDisabled(T("preset.import_mods_empty"));
        }
        ImGui.EndChild();

        if (ImGui.SmallButton($"{T("preset.select_all")}##imp_all"))
            Array.Fill(capturedChecked, true);
        ImGui.SameLine();
        if (ImGui.SmallButton($"{T("preset.select_none")}##imp_none"))
            Array.Fill(capturedChecked, false);

        IReadOnlyList<PenumbraModAssociation>? imported = null;
        if (ImGui.Button($"{T("common.cancel")}##cancel_imp"))
            ImGui.CloseCurrentPopup();
        ImGui.SameLine();
        var selectedCount = capturedChecked.Count(x => x);
        ImGui.BeginDisabled(selectedCount == 0 || captureTask != null);
        if (Primary($"{T("preset.import_confirm", selectedCount)}##ok_imp"))
        {
            var picked = new List<PenumbraModAssociation>(selectedCount);
            for (var i = 0; i < capturedMods.Count; i++)
                if (capturedChecked[i])
                    picked.Add(capturedMods[i].Clone());
            imported = picked;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.EndPopup();
        return imported;
    }

    private void DrawOptionGroups(ModDetailsSnapshot info, PenumbraModAssociation target)
    {
        for (var g = 0; g < info.Groups.Count; g++)
        {
            var group = info.Groups[g];
            if (group.Options.Length == 0) continue;
            ImGui.PushID(g);
            var hasOverride = target.Settings.TryGetValue(group.Name, out var chosen);
            var overrideChecked = hasOverride;
            if (ImGui.Checkbox($"{Sanitize(group.Name)}##grp_chk", ref overrideChecked))
            {
                if (overrideChecked)
                {
                    if (info.CurrentOptions.TryGetValue(group.Name, out var cur) && cur.Count > 0)
                        target.Settings[group.Name] = [..cur];
                    else
                        target.Settings[group.Name] = group.IsMulti ? [] : [group.Options[0]];
                }
                else
                {
                    target.Settings.Remove(group.Name);
                }
                hasOverride = overrideChecked;
                target.Settings.TryGetValue(group.Name, out chosen);
            }
            ImGui.SameLine();
            ImGui.TextDisabled(T(group.IsMulti ? "preset.group_multi" : "preset.group_single"));

            if (hasOverride && chosen != null)
            {
                ImGui.Indent(18 * G);
                if (!group.IsMulti)
                {
                    var idx = chosen.Count > 0 ? Array.IndexOf(group.Options, chosen[0]) : 0;
                    if (idx < 0) idx = 0;
                    var labels = group.Options.Select(Sanitize).ToArray();
                    ImGui.SetNextItemWidth(MathF.Max(160 * G, ImGui.GetContentRegionAvail().X - 4 * G));
                    if (ImGui.BeginCombo("##grp_single", labels[idx]))
                    {
                        for (var o = 0; o < labels.Length; o++)
                        {
                            var isSelected = o == idx;
                            if (ImGui.Selectable($"{labels[o]}##opt_{o}", isSelected))
                                target.Settings[group.Name] = [group.Options[o]];
                            if (isSelected)
                                ImGui.SetItemDefaultFocus();
                        }
                        ImGui.EndCombo();
                    }
                }
                else
                {
                    for (var o = 0; o < group.Options.Length; o++)
                    {
                        var opt = group.Options[o];
                        var on = chosen.Contains(opt, StringComparer.Ordinal);
                        if (ImGui.Checkbox($"{Sanitize(opt)}##opt_{o}", ref on))
                        {
                            if (on && !chosen.Contains(opt, StringComparer.Ordinal)) chosen.Add(opt);
                            else if (!on) chosen.RemoveAll(x => string.Equals(x, opt, StringComparison.Ordinal));
                        }
                    }
                }
                ImGui.Unindent(18 * G);
            }
            else
            {
                ImGui.SameLine();
                ImGui.TextDisabled($"· {T("preset.group_unchanged")}");
            }
            ImGui.Spacing();
            ImGui.PopID();
        }
    }

    private void RefreshModList(string? selectDir)
    {
        pendingSelectDir = selectDir;
        listTask = Task.Run(() => browse.GetModsAsync(lifetime), lifetime);
    }

    private void SelectMod(ModBrowseItem mod, bool preserveExistingDraft)
    {
        selectedMod = mod;
        details = null;
        error = LocalizedText.Empty;
        if (!preserveExistingDraft)
        {
            var existing = existingLinks.FirstOrDefault(x => string.Equals(x.ModDirectory, mod.Directory, StringComparison.OrdinalIgnoreCase));
            draft = existing != null
                ? existing.Clone()
                : new PenumbraModAssociation { ModDirectory = mod.Directory, ModName = mod.Name, Enabled = true };
            useCustomPriority = draft.Priority.HasValue;
            customPriority = draft.Priority ?? 0;
        }
        detailTask = Task.Run(() => linker.GetModDetailsAsync(activeCollection, mod.Directory, mod.Name, lifetime), lifetime);
    }

    private void ApplyCurrentFromDetails(ModDetailsSnapshot info)
    {
        if (draft == null) return;
        draft.Enabled = info.CurrentEnabled;
        useCustomPriority = info.CurrentPriority != 0;
        customPriority = info.CurrentPriority;
        draft.Priority = useCustomPriority ? customPriority : null;
        draft.Settings = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var group in info.Groups)
        {
            if (info.CurrentOptions.TryGetValue(group.Name, out var sel))
                draft.Settings[group.Name] = [..sel];
        }
    }

    private void PollEdit()
    {
        if (listTask is { IsCompleted: true } listDone)
        {
            listTask = null;
            try
            {
                snapshot = listDone.GetAwaiter().GetResult();
                if (pendingSelectDir is { } dir)
                {
                    var match = snapshot.Mods.FirstOrDefault(m => string.Equals(m.Directory, dir, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                        SelectMod(match, preserveExistingDraft: editingOriginalDir != null && string.Equals(editingOriginalDir, dir, StringComparison.OrdinalIgnoreCase));
                    else if (draft != null)
                        error = L("picker.mod_not_found");
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { error = ex.Message; }
            pendingSelectDir = null;
        }
        if (detailTask is { IsCompleted: true } detailDone)
        {
            detailTask = null;
            try
            {
                details = detailDone.GetAwaiter().GetResult();
                // For a brand-new unlinked mod, pre-populate its current game options for convenience.
                if (draft != null && draft.Settings.Count == 0 &&
                    !existingLinks.Any(x => string.Equals(x.ModDirectory, details.Directory, StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var group in details.Groups)
                    {
                        if (details.CurrentOptions.TryGetValue(group.Name, out var sel) && sel.Count > 0)
                            draft.Settings[group.Name] = [..sel];
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { error = ex.Message; }
        }
    }

    private static bool Matches(string value, string filter) =>
        filter.Length == 0 || value.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static string Sanitize(string value) => value.Replace("##", "＃＃", StringComparison.Ordinal);
}

using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using DJstudio.Audio;
using DJstudio.Core;
using DJstudio.Core.Audio;
using DJstudio.Core.Mods;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using DJstudio.Game;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private List<PenumbraModAssociation> draftMods = [];
    private Guid activePresetId;
    private string presetNameInput = "";
    private bool presetNameIsRename;
    private bool openPresetNamePopup;
    private bool showCandidates;
    private float coreCardMeasuredH;

    private static string PresetNamePopup => $"{T("preset.name_dialog_title")}###DJstudioPresetName";

    private void InitActionPresets()
    {
        var active = config.ActiveActionPresetId;
        var changed = ActionPresetStore.EnsureInitialized(
            config.ActionPresets,
            ref active,
            config.ActionId,
            config.Emote,
            config.ScdPath,
            config.CustomTimelinePath,
            config.AudioIndex,
            T("preset.default_name"));

        config.ActiveActionPresetId = activePresetId = active;
        LoadPresetIntoEditor(GetActivePreset(), notify: false);
        if (changed) Save();
    }

    private ActionPreset GetActivePreset()
    {
        var found = config.ActionPresets.FirstOrDefault(p => p.Id == activePresetId);
        if (found != null) return found;
        var fallback = config.ActionPresets.FirstOrDefault(p => p.IsDefault) ?? config.ActionPresets[0];
        activePresetId = config.ActiveActionPresetId = fallback.Id;
        return fallback;
    }

    private ActionPreset CaptureEditorPreset() => new()
    {
        Id = activePresetId,
        Name = GetActivePreset().Name,
        IsDefault = GetActivePreset().IsDefault,
        ActionId = actionId,
        IsEmote = emote,
        ScdPath = scdPath.Trim(),
        CustomTimelinePath = customTimelinePath.Trim(),
        AudioIndex = audioIndex,
        ModAssociations = ActionPresetStore.NormalizeAssociations(draftMods),
    };

    private bool IsActivePresetDirty() => !ActionPresetStore.SameContent(CaptureEditorPreset(), GetActivePreset());

    private void LoadPresetIntoEditor(ActionPreset preset, bool notify)
    {
        activePresetId = preset.Id;
        config.ActiveActionPresetId = preset.Id;
        actionId = preset.ActionId;
        emote = preset.IsEmote;
        scdPath = preset.ScdPath ?? "";
        customTimelinePath = preset.CustomTimelinePath ?? "";
        audioIndex = preset.AudioIndex;
        draftMods = ActionPresetStore.NormalizeAssociations(preset.ModAssociations);
        candidates = [];
        showCandidates = false;
        displayAction = null;
        if (notify)
        {
            Save();
            actionStatus = draftMods.Count > 0
                ? L("preset.loaded_with_mods", preset.Name, draftMods.Count)
                : L("preset.loaded", preset.Name);
        }
    }

    private void SaveCurrentPreset()
    {
        var target = GetActivePreset();
        var edited = CaptureEditorPreset();
        target.ActionId = edited.ActionId;
        target.IsEmote = edited.IsEmote;
        target.ScdPath = edited.ScdPath;
        target.CustomTimelinePath = edited.CustomTimelinePath;
        target.AudioIndex = edited.AudioIndex;
        target.ModAssociations = edited.ModAssociations;
        Save();
        actionStatus = L("preset.saved", target.Name);
    }

    private void DeleteOrResetCurrentPreset()
    {
        var target = GetActivePreset();
        if (target.IsDefault)
        {
            target.ActionId = 0;
            target.IsEmote = true;
            target.ScdPath = "";
            target.CustomTimelinePath = "";
            target.AudioIndex = 0;
            target.ModAssociations = [];
            LoadPresetIntoEditor(target, notify: false);
            Save();
            actionStatus = L("preset.reset_default");
            return;
        }
        var oldName = target.Name;
        config.ActionPresets.Remove(target);
        var fallback = config.ActionPresets.FirstOrDefault(p => p.IsDefault) ?? config.ActionPresets[0];
        LoadPresetIntoEditor(fallback, notify: false);
        Save();
        actionStatus = L("preset.deleted", oldName, fallback.Name);
    }

    private void DrawActions()
    {
        if (!morphRendering && !requestedCollection)
            RefreshCollection();

        var validCollection = collection is { } choice && choice.Id != Guid.Empty;
        var assigned = validCollection && collection?.Id == config.CollectionId;

        // 1. Header right: compact Collection status pill.
        DrawCollectionHeaderPill(validCollection, assigned);
        ImGui.Separator();

        // 2. Single-line Preset bar (switching loads into editor; effective on Apply).
        DrawPresetBar();
        ImGui.Spacing();

        var effectiveTrack = actionTrack ?? state.Current ?? selected;
        var busy = publication != null;
        var scanning = discovery != null || inspection != null;

        // Reserve sticky footer height so Apply / Disable / Status stay permanently visible.
        var footerH = ImGui.GetFrameHeightWithSpacing() + ImGui.GetTextLineHeightWithSpacing() + 14 * G;
        var scrollH = MathF.Max(100 * G, ImGui.GetContentRegionAvail().Y - footerH);
        var childFlags = morphRendering ? ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav : ImGuiWindowFlags.None;

        ImGui.BeginDisabled(busy);
        if (ImGui.BeginChild("##actions_scroll", new Vector2(0, scrollH), false, childFlags))
        {
            if (!morphRendering && penumbraDirectoryToBrowse is { } directory)
            {
                modPaths.Open(directory);
                penumbraDirectoryToBrowse = null;
            }

            // 3. Unified Core Card: Track + Action + SCD Path (+ inline candidates).
            ImGui.BeginDisabled(scanning);
            DrawCoreBindingCard(effectiveTrack);
            ImGui.EndDisabled();

            ImGui.Spacing();

            // 4. Penumbra Mod Associations (Glamourer-style temporary overrides).
            DrawModAssociationsSection(validCollection);

            // 5. Global Audio Settings (collapsed by default, live summary in header).
            var audioHeader = $"{T("action.audio_settings")} · {AudioSettingsSummary()}###action_audio";
            DrawAnimatedSection("action_audio", audioHeader, DrawGlobalAudioSettings);

            // 6. Advanced Settings (collapsed by default).
            ImGui.BeginDisabled(scanning);
            DrawAnimatedSection("action_advanced", $"{T("action.advanced")}###action_advanced", DrawAdvancedActionSettings);
            ImGui.EndDisabled();
        }
        ImGui.EndChild();
        ImGui.EndDisabled();

        // 7. Sticky Footer: Apply / Disable / Cancel + single-line status.
        ImGui.Separator();
        DrawActionFooter(assigned, effectiveTrack, busy, scanning);

        // Modals & pickers.
        if (!morphRendering)
        {
            DrawActionPopups();
            SyncPendingAnchoredBinding();
        }
    }

    private void DrawCollectionHeaderPill(bool validCollection, bool assigned)
    {
        var colName = collection?.DisplayName ?? T("action.collection_unread");
        var refreshW = 24 * G;
        var useLbl = T("action.use_collection");
        var useW = validCollection && !assigned ? ImGui.CalcTextSize(useLbl).X + ImGui.GetStyle().FramePadding.X * 2 + 6 * G : 0f;
        var pillText = T("action.collection_label", colName);
        var availX = ImGui.GetContentRegionAvail().X;
        var titleEndX = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X;
        var maxTextW = MathF.Max(80 * G, availX - titleEndX - refreshW - useW - 26 * G);
        var textW = MathF.Min(maxTextW, ImGui.CalcTextSize(pillText).X + 4 * G);
        var totalRight = textW + 14 * G + refreshW + useW;
        var targetX = MathF.Max(titleEndX + 10 * G, ImGui.GetWindowContentRegionMax().X - totalRight);

        ImGui.SameLine(targetX);
        var dotPos = ImGui.GetCursorScreenPos() + new Vector2(5 * G, ImGui.GetFrameHeight() * 0.5f);
        var dotCol = assigned ? new Vector4(0.30f, 0.76f, 0.54f, 1f) : Warning;
        ImGui.GetWindowDrawList().AddCircleFilled(dotPos, 3.5f * G, ImGui.GetColorU32(dotCol));
        ImGui.Dummy(new Vector2(12 * G, ImGui.GetFrameHeight()));
        ImGui.SameLine(0, 2 * G);
        var textPos = ImGui.GetCursorScreenPos() + new Vector2(0, ImGui.GetFrameHeight() * 0.5f);
        MarqueeLabel(ImGui.GetID("##col_pill_mq"), textPos, textW, pillText, assigned ? Muted : Warning, false, dragDt);
        ImGui.Dummy(new Vector2(textW, ImGui.GetFrameHeight()));
        Hint(pillText);
        if (validCollection && !assigned && collection is { } current)
        {
            ImGui.SameLine(0, 4 * G);
            ImGui.PushStyleColor(ImGuiCol.Button, WithAlpha(Warning, 0.22f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, WithAlpha(Warning, 0.34f));
            ImGui.PushStyleColor(ImGuiCol.Text, Warning);
            if (ImGui.SmallButton($"{useLbl}##use_col"))
            {
                config.CollectionId = current.Id;
                Save();
                actionStatus = L("action.collection_selected");
            }
            ImGui.PopStyleColor(3);
        }
        ImGui.SameLine(0, 4 * G);
        if (IconButton("refresh_col", FontAwesomeIcon.SyncAlt, T("common.refresh"), 22, enabled: collectionQuery == null))
            RefreshCollection();
    }

    private string[] BuildPresetComboLabels(out int idx)
    {
        var active = GetActivePreset();
        var dirty = IsActivePresetDirty();
        idx = config.ActionPresets.FindIndex(p => p.Id == active.Id);
        if (idx < 0) idx = 0;

        var labels = new string[config.ActionPresets.Count];
        for (var i = 0; i < config.ActionPresets.Count; i++)
        {
            var p = config.ActionPresets[i];
            var isCur = i == idx;
            var modCount = isCur ? draftMods.Count : p.ModAssociations.Count;
            var suffix = (isCur && dirty ? " *" : "") + (modCount > 0 ? $"  [{modCount}]" : "");
            labels[i] = $"{ImGuiLabel(p.Name)}{suffix}";
        }
        return labels;
    }

    private void DrawPresetBar()
    {
        var active = GetActivePreset();
        var dirty = IsActivePresetDirty();
        var labels = BuildPresetComboLabels(out var idx);

        var btnSize = ImGui.GetFrameHeight() / G;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var labelText = T("preset.label");
        var buttonsW = 4 * (btnSize * G + spacing);
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(labelText);
        ImGui.SameLine();
        var comboW = MathF.Max(110 * G, ImGui.GetContentRegionAvail().X - buttonsW);
        if (Combo("##action_preset_combo", ref idx, labels, comboW))
            LoadPresetIntoEditor(config.ActionPresets[idx], notify: true);
        Hint(T("preset.select_hint"));

        ImGui.SameLine();
        if (dirty)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, WithAlpha(Accent, 0.45f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, AccentHover);
        }
        if (IconButton("preset_save", FontAwesomeIcon.Save, T(dirty ? "preset.save_dirty_tip" : "preset.save_tip"), btnSize))
            SaveCurrentPreset();
        if (dirty) ImGui.PopStyleColor(2);

        ImGui.SameLine();
        if (IconButton("preset_new", FontAwesomeIcon.Plus, T("preset.new_tip"), btnSize))
        {
            presetNameIsRename = false;
            presetNameInput = T("preset.copy_name", active.Name);
            openPresetNamePopup = true;
        }

        ImGui.SameLine();
        if (IconButton("preset_rename", FontAwesomeIcon.Edit, T("preset.rename_tip"), btnSize))
        {
            presetNameIsRename = true;
            presetNameInput = active.Name;
            openPresetNamePopup = true;
        }

        ImGui.SameLine();
        if (IconButton("preset_del", active.IsDefault ? FontAwesomeIcon.Undo : FontAwesomeIcon.TrashAlt,
            T(active.IsDefault ? "preset.reset_default_tip" : "preset.delete_tip"), btnSize))
            DeleteOrResetCurrentPreset();
    }

    private void DrawCoreBindingCard(Track? effectiveTrack)
    {
        var pad = new Vector2(9, 8) * G;
        var cardStart = ImGui.GetCursorScreenPos();
        var availW = ImGui.GetContentRegionAvail().X;
        var labelW = MathF.Max(42 * G, MathF.Max(ImGui.CalcTextSize(T("preset.row_track")).X,
            MathF.Max(ImGui.CalcTextSize(T("preset.row_action")).X, ImGui.CalcTextSize(T("preset.row_path")).X)) + 10 * G);

        ImGui.PushStyleColor(ImGuiCol.ChildBg, Panel);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, pad);
        var cardFlags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        var fallbackH = MathF.Ceiling(pad.Y * 2 + ImGui.GetFrameHeight() * 3 + ImGui.GetStyle().ItemSpacing.Y * 4);
        var cardH = coreCardMeasuredH > 1f ? coreCardMeasuredH : fallbackH;
        if (ImGui.BeginChild("##action_core_card", new Vector2(availW, cardH), true, cardFlags))
        {
            var topY = ImGui.GetCursorPosY();
            var innerW = ImGui.GetContentRegionAvail().X;
            var labelStart = pad.X + labelW;
            var spacing = ImGui.GetStyle().ItemSpacing.X;
            var framePadX = ImGui.GetStyle().FramePadding.X * 2;

            // Row 1: Track
            var repickLbl = T("action.repick_track_short");
            var repickW = ImGui.CalcTextSize(repickLbl).X + framePadX;
            var authBadgeW = effectiveTrack?.Online != null ? 24 * G : 0f;
            var trackValW = MathF.Max(40 * G, innerW - labelW - repickW - authBadgeW - spacing * 2);

            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(T("preset.row_track"));
            ImGui.SameLine(labelStart);
            var tPos = ImGui.GetCursorScreenPos() + new Vector2(0, ImGui.GetFrameHeight() * 0.5f);
            var trackText = effectiveTrack?.Title ?? T("action.pick_track_prompt");
            ImGui.InvisibleButton("##track_lbl_hit", new Vector2(trackValW, ImGui.GetFrameHeight()));
            var trackHover = !morphRendering && ImGui.IsItemHovered();
            MarqueeLabel(ImGui.GetID("##act_track_mq"), tPos, trackValW, trackText, effectiveTrack != null ? Highlight : Muted, trackHover, dragDt);
            if (effectiveTrack != null) Hint(effectiveTrack.Title);
            if (effectiveTrack?.Online != null)
            {
                ImGui.SameLine(0, 4 * G);
                var warnPos = ImGui.GetCursorScreenPos() + new Vector2(10 * G, ImGui.GetFrameHeight() * 0.5f);
                ImGui.Dummy(new Vector2(20 * G, ImGui.GetFrameHeight()));
                Icon(FontAwesomeIcon.ExclamationTriangle, warnPos, Warning);
                Hint(T("action.mod_auth_note"));
            }
            ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - repickW);
            if (ImGui.Button($"{repickLbl}##repick_track", new Vector2(repickW, 0)))
                currentPage = lastLibrary;

            ImGui.Separator();

            // Row 2: Action / Emote
            var emoteLbl = T("action.search_emote");
            var emoteW = ImGui.CalcTextSize(emoteLbl).X + framePadX;
            var actionValW = MathF.Max(40 * G, innerW - labelW - emoteW - spacing);

            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(T("preset.row_action"));
            ImGui.SameLine(labelStart);
            var aPos = ImGui.GetCursorScreenPos() + new Vector2(0, ImGui.GetFrameHeight() * 0.5f);
            var actionText = ActionName();
            ImGui.InvisibleButton("##act_lbl_hit", new Vector2(actionValW, ImGui.GetFrameHeight()));
            var actHover = !morphRendering && ImGui.IsItemHovered();
            MarqueeLabel(ImGui.GetID("##act_name_mq"), aPos, actionValW, actionText, actionId > 0 ? Ink : Muted, actHover, dragDt);
            Hint(actionText);
            ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - emoteW);
            if (ImGui.Button($"{emoteLbl}##search_emote", new Vector2(emoteW, 0)))
                emotePicker.Open();

            ImGui.Separator();

            // Row 3: SCD Path + 3 compact source actions
            var pickLbl = T("action.pick_penumbra_short");
            var findLbl = T("action.find_sound_short");
            var newLbl = T("action.create_path_short");
            var pickW = ImGui.CalcTextSize(pickLbl).X + framePadX;
            var findW = ImGui.CalcTextSize(findLbl).X + framePadX;
            var newW = ImGui.CalcTextSize(newLbl).X + framePadX;
            var btnsW = pickW + findW + newW + spacing * 2;
            var pathValW = MathF.Max(40 * G, innerW - labelW - btnsW - spacing);

            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(T("preset.row_path"));
            ImGui.SameLine(labelStart);
            var pPos = ImGui.GetCursorScreenPos() + new Vector2(0, ImGui.GetFrameHeight() * 0.5f);
            var hasPath = scdPath.Trim().Length > 0;
            var pathText = hasPath
                ? T("action.path_summary", T(customTimelinePath.Length > 0 ? "action.badge_new" : "action.badge_template"),
                    Path.GetFileName(scdPath.Trim()), audioIndex)
                : T("preset.path_unset");
            ImGui.InvisibleButton("##path_lbl_hit", new Vector2(pathValW, ImGui.GetFrameHeight()));
            var pathHover = !morphRendering && ImGui.IsItemHovered();
            MarqueeLabel(ImGui.GetID("##act_path_mq"), pPos, pathValW, pathText, hasPath ? Ink : Muted, pathHover, dragDt);
            if (hasPath) Hint(scdPath.Trim());

            ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - btnsW);
            if (ImGui.Button($"{pickLbl}##pick_penumbra", new Vector2(pickW, 0)))
                modPaths.Open(null);
            Hint(T("action.pick_penumbra"));
            ImGui.SameLine();
            ImGui.BeginDisabled(actionId <= 0);
            if (ImGui.Button($"{findLbl}##find_sound", new Vector2(findW, 0)))
                FindSelectedAction();
            Hint(T("action.find_sound"));
            ImGui.SameLine();
            if (ImGui.Button($"{newLbl}##create_path", new Vector2(newW, 0)))
                CreateAudioPathForAction();
            Hint(T("action.create_path"));
            ImGui.EndDisabled();

            if (showCandidates && candidates.Count > 0)
            {
                ImGui.Separator();
                DrawCandidates();
            }

            var lastItemBottom = ImGui.GetCursorPosY() - ImGui.GetStyle().ItemSpacing.Y;
            if (!morphRendering && lastItemBottom > topY)
                coreCardMeasuredH = MathF.Ceiling(lastItemBottom + topY);
        }
        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
        _ = cardStart;
    }

    private void DrawModAssociationsSection(bool validCollection)
    {
        var header = $"{T("preset.mods_section", draftMods.Count)} · {T("preset.temp_mode_badge")}###action_mods";
        DrawAnimatedSection("action_mods", header, () =>
        {
            if (draftMods.Count == 0)
            {
                ImGui.PushTextWrapPos(0);
                ImGui.TextDisabled(T("preset.mods_empty"));
                ImGui.PopTextWrapPos();
            }
            else
            {
                var removeIdx = -1;
                var editIdx = -1;
                var availW = ImGui.GetContentRegionAvail().X;
                var spacing = ImGui.GetStyle().ItemSpacing.X;
                var framePadX = ImGui.GetStyle().FramePadding.X * 2;
                var optLbl = T("preset.mod_options_btn");
                var optW = ImGui.CalcTextSize(optLbl).X + framePadX;
                var delW = 24 * G;
                var stateOnLbl = T("preset.mod_on");
                var stateOffLbl = T("preset.mod_off");
                var stateW = MathF.Max(ImGui.CalcTextSize(stateOnLbl).X, ImGui.CalcTextSize(stateOffLbl).X) + framePadX;

                for (var i = 0; i < draftMods.Count; i++)
                {
                    var assoc = draftMods[i];
                    ImGui.PushID(i);
                    var onCol = new Vector4(0.30f, 0.76f, 0.54f, 1f);
                    ImGui.PushStyleColor(ImGuiCol.Button, assoc.Enabled ? WithAlpha(onCol, 0.20f) : Raised);
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered, assoc.Enabled ? WithAlpha(onCol, 0.32f) : Hover);
                    ImGui.PushStyleColor(ImGuiCol.Text, assoc.Enabled ? onCol : Muted);
                    if (ImGui.Button($"{(assoc.Enabled ? stateOnLbl : stateOffLbl)}##mod_tog", new Vector2(stateW, 0)))
                        assoc.Enabled = !assoc.Enabled;
                    ImGui.PopStyleColor(3);
                    Hint(T("preset.mod_toggle_hint"));

                    ImGui.SameLine();
                    var textW = MathF.Max(60 * G, availW - stateW - optW - delW - spacing * 3);
                    var rowPos = ImGui.GetCursorScreenPos();
                    var rowH = ImGui.GetFrameHeight();
                    ImGui.InvisibleButton("##mod_row_hit", new Vector2(textW, rowH));
                    var hovered = !morphRendering && ImGui.IsItemHovered();
                    var summary = assoc.OptionSummary(T("preset.mod_default_opts"));
                    var prioText = assoc.Priority.HasValue ? $"P{assoc.Priority.Value}" : "";
                    var line = prioText.Length > 0 ? $"{assoc.DisplayName} [{prioText}] · {summary}" : $"{assoc.DisplayName} · {summary}";
                    MarqueeLabel(ImGui.GetID("##mod_row_mq"), rowPos + new Vector2(0, rowH * 0.5f), textW, line, assoc.Enabled ? Ink : Muted, hovered, dragDt);
                    Hint($"{assoc.DisplayName}\n{assoc.ModDirectory}\n{(assoc.Priority.HasValue ? T("preset.priority_val", assoc.Priority.Value) : T("preset.priority_keep"))}\n{summary}");

                    ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - optW - delW - spacing);
                    if (ImGui.Button($"{optLbl}##mod_opt", new Vector2(optW, 0)))
                        editIdx = i;
                    ImGui.SameLine();
                    if (IconButton("mod_rm", FontAwesomeIcon.Times, T("common.remove"), delW / G))
                        removeIdx = i;
                    ImGui.PopID();
                }

                if (editIdx >= 0)
                    modAssocPicker.OpenEdit(collection?.Id ?? config.CollectionId, draftMods[editIdx], draftMods);
                else if (removeIdx >= 0)
                    draftMods.RemoveAt(removeIdx);
            }

            ImGui.Spacing();
            var colId = collection?.Id ?? config.CollectionId;
            if (ImGui.Button($"{T("preset.add_mod_btn")}##add_mod_assoc"))
                modAssocPicker.OpenAdd(colId, draftMods);
            ImGui.SameLine();
            ImGui.BeginDisabled(!validCollection && config.CollectionId == Guid.Empty);
            if (ImGui.Button($"{T("preset.import_mods_btn")}##import_mod_assoc"))
                modAssocPicker.OpenImportCurrent(colId, draftMods);
            ImGui.EndDisabled();
            Hint(T("preset.temp_mode_hint"));
        }, headerFlags: ImGuiTreeNodeFlags.DefaultOpen);
    }

    private string AudioSettingsSummary()
    {
        var forcedLoop = state.Order == PlayOrder.RepeatOne;
        var loopOn = forcedLoop || scdLoop;
        var loopPart = T(loopOn ? "action.summary_loop_on" : "action.summary_loop_off");
        var typePart = AudioTypeLabels()[Math.Clamp(scdAudioType, 0, AudioTypeCount - 1)];
        var volPart = scdOverrideVolume ? $"{scdVolume:0.00}x" : T("action.summary_vol_orig");
        return $"{loopPart} · {typePart} · {volPart}";
    }

    private void DrawGlobalAudioSettings()
    {
        var forcedLoop = state.Order == PlayOrder.RepeatOne;
        var loopVal = forcedLoop || scdLoop;
        ImGui.BeginDisabled(forcedLoop);
        if (ImGui.Checkbox($"{T("action.scd_loop")}##scd_loop", ref loopVal))
        {
            scdLoop = loopVal;
            config.ScdLoop = scdLoop;
            playback.SetScdLoop(scdLoop);
            Save();
        }
        ImGui.EndDisabled();
        Hint(T("action.scd_loop_hint"));
        ImGui.PushTextWrapPos(0);
        if (forcedLoop)
            ImGui.TextDisabled(T("action.scd_loop_forced"));
        else if (!scdLoop)
            ImGui.TextColored(Warning, T("action.scd_loop_off_warn"));
        ImGui.PopTextWrapPos();

        var audioTypeLbl = T("action.audio_type");
        if (Combo($"{audioTypeLbl}##scd_audio_type", ref scdAudioType, AudioTypeLabels(),
            MathF.Max(1f, ImGui.GetContentRegionAvail().X - MathF.Max(95 * G, ImGui.CalcTextSize(audioTypeLbl).X + 16 * G))))
        {
            config.ScdAudioType = scdAudioType;
            Save();
            ApplyGlobalSoundOptionsChanged();
        }
        if (ImGui.Checkbox($"{T("action.override_volume")}##scd_override_vol", ref scdOverrideVolume))
        {
            config.ScdOverrideVolume = scdOverrideVolume;
            Save();
            ApplyGlobalSoundOptionsChanged();
        }
        if (scdOverrideVolume)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderFloat("##scdVolume", ref scdVolume, 0.1f, 2.0f, "%.2fx"))
                config.ScdVolume = scdVolume;
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                config.ScdVolume = scdVolume;
                Save();
                ApplyGlobalSoundOptionsChanged();
            }
        }
        ImGui.TextDisabled(T("action.audio_global_note"));
    }

    private void DrawAdvancedActionSettings()
    {
        var changed = ImGui.Checkbox($"{T("action.emote_id_check")}##is_emote_id", ref emote);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(140 * G);
        if (ImGui.InputInt($"{T("action.action_emote_id")}##action_id", ref actionId) || changed)
        {
            candidates = [];
            showCandidates = false;
            if (customTimelinePath.Length > 0) scdPath = "";
            customTimelinePath = "";
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##scdPath", T("action.scd_path_hint"), ref scdPath, 255);
        if (customTimelinePath.Length > 0)
        {
            ImGui.TextWrapped(T("action.custom_timeline", customTimelinePath));
            if (ImGui.SmallButton($"{T("action.clear_timeline")}##clear_tl")) customTimelinePath = "";
        }
        ImGui.SetNextItemWidth(130 * G);
        ImGui.InputInt($"{T("action.audio_index")}##audio_index", ref audioIndex);
        ImGui.SameLine();
        ImGui.BeginDisabled(!HasTemplate());
        if (ImGui.Button($"{T("action.inspect_template")}##inspect_tpl")) InspectTemplate();
        ImGui.EndDisabled();
    }

    private void DrawActionFooter(bool assigned, Track? effectiveTrack, bool busy, bool scanning)
    {
        var pulsarMode = state.Mode == PlaybackMode.Pulsar;
        var pulsarHasWork = actionId > 0 || draftMods.Count > 0 || modLinker.TrackedCount > 0;
        var ready = pulsarMode
            ? assigned && pulsarHasWork && !scanning && !busy
            : assigned && effectiveTrack != null && HasTemplate() && !scanning && !busy;
        var disableLbl = T("action.disable_btn");
        var cancelLbl = T("common.cancel");
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var framePadX = ImGui.GetStyle().FramePadding.X * 2;
        var disableW = ImGui.CalcTextSize(disableLbl).X + framePadX + spacing;
        var cancelW = busy ? ImGui.CalcTextSize(cancelLbl).X + framePadX + spacing : 0f;

        var applyKey = pulsarMode ? "action.apply_pulsar" : actionId > 0 ? "action.apply_trigger" : "action.apply_takeover";
        var applyDescKey = pulsarMode ? "action.apply_desc_pulsar" : actionId > 0 ? "action.apply_desc_trigger" : "action.apply_desc_manual";
        var bindLbl = T("pulsar.bind_action_short");
        var bindW = pulsarMode ? ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(bindLbl).X + spacing : 0f;

        ImGui.BeginDisabled(!ready);
        if (Primary($"{T(applyKey)}##apply_action",
            MathF.Max(120 * G, ImGui.GetContentRegionAvail().X - disableW - cancelW - bindW)))
        {
            if (pulsarMode) ApplyPresetInPulsarMode(effectiveTrack);
            else if (effectiveTrack != null) EnableAnchoredAndTakeOver(effectiveTrack);
        }
        ImGui.EndDisabled();
        Hint(T(applyDescKey));

        if (pulsarMode)
        {
            ImGui.SameLine();
            var bindAction = config.PulsarBindAction;
            if (ImGui.Checkbox($"{bindLbl}##pulsar_bind_action_act", ref bindAction))
            {
                config.PulsarBindAction = bindAction;
                Save();
                pulsar.SetBoundAction(config.PulsarBindAction, actionId, emote);
            }
            Hint(T("pulsar.bind_action_hint"));
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(!assigned || busy);
        if (ImGui.Button($"{disableLbl}##disable_action"))
        {
            if (!pulsarMode)
                DeactivateAnchoredMode(L("action.disabled_local"), clearLinkedMods: false);
            var id = config.CollectionId;
            StartPublication(async token =>
            {
                var restored = await modLinker.ClearAllTemporaryAsync(token, id).ConfigureAwait(false);
                await penumbra.DisableAsync(id, token).ConfigureAwait(false);
                return restored > 0 ? L("action.disabled_future_restored", restored) : L("action.disabled_future");
            }, L("action.disabling"));
        }
        ImGui.EndDisabled();

        if (busy)
        {
            ImGui.SameLine();
            if (ImGui.Button($"{cancelLbl}##cancel_pub"))
                publicationCancellation?.Cancel();
        }

        if (!actionStatus.IsEmpty)
        {
            var text = actionStatus.Resolve();
            var w = ImGui.GetContentRegionAvail().X;
            var h = ImGui.GetTextLineHeight();
            var pos = ImGui.GetCursorScreenPos();
            Label(pos + new Vector2(0, h * 0.5f), w, text, Muted);
            ImGui.Dummy(new Vector2(w, h));
            Hint(text);
        }
    }

    private void DrawActionPopups()
    {
        if (emotePicker.Draw() is { } chosenEmote)
        {
            emote = true;
            actionId = checked((int)chosenEmote.Id);
            scdPath = "";
            customTimelinePath = "";
            audioIndex = 0;
            FindSelectedAction();
        }
        if (modPaths.Draw() is { } path)
        {
            candidates = [];
            showCandidates = false;
            customTimelinePath = "";
            scdPath = path;
            audioIndex = 0;
            InspectTemplate();
        }
        if (modAssocPicker.DrawEdit() is { } edited)
        {
            var (origDir, assoc) = edited;
            var idx = origDir != null
                ? draftMods.FindIndex(m => string.Equals(m.ModDirectory, origDir, StringComparison.OrdinalIgnoreCase))
                : draftMods.FindIndex(m => string.Equals(m.ModDirectory, assoc.ModDirectory, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) draftMods[idx] = assoc;
            else draftMods.Add(assoc);
            draftMods = ActionPresetStore.NormalizeAssociations(draftMods);
            actionStatus = L("preset.mod_updated", assoc.DisplayName);
        }
        if (modAssocPicker.DrawImportCurrent() is { } imported)
        {
            var added = 0;
            foreach (var item in imported)
            {
                var idx = draftMods.FindIndex(m => string.Equals(m.ModDirectory, item.ModDirectory, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) draftMods[idx] = item;
                else { draftMods.Add(item); added++; }
            }
            draftMods = ActionPresetStore.NormalizeAssociations(draftMods);
            actionStatus = L("preset.mods_imported", imported.Count, added);
        }

        if (openPresetNamePopup)
        {
            openPresetNamePopup = false;
            ImGui.OpenPopup(PresetNamePopup);
        }
        ImGui.SetNextWindowSize(new Vector2(360 * G, 0), ImGuiCond.Always);
        if (ImGui.BeginPopupModal(PresetNamePopup, ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoSavedSettings))
        {
            ImGui.TextUnformatted(T(presetNameIsRename ? "preset.rename_prompt" : "preset.new_prompt"));
            ImGui.SetNextItemWidth(-1);
            var enter = ImGui.InputText("##preset_name_input", ref presetNameInput, 64, ImGuiInputTextFlags.EnterReturnsTrue);
            var trimmed = presetNameInput.Trim();
            if (ImGui.Button($"{T("common.cancel")}##cancel_pname"))
                ImGui.CloseCurrentPopup();
            ImGui.SameLine();
            ImGui.BeginDisabled(trimmed.Length == 0);
            if ((Primary($"{T("common.confirm")}##ok_pname") || enter) && trimmed.Length > 0)
            {
                if (presetNameIsRename)
                {
                    var cur = GetActivePreset();
                    cur.Name = trimmed;
                    Save();
                    actionStatus = L("preset.renamed", trimmed);
                }
                else
                {
                    var created = CaptureEditorPreset();
                    created.Id = Guid.NewGuid();
                    created.Name = trimmed;
                    created.IsDefault = false;
                    config.ActionPresets.Add(created);
                    activePresetId = config.ActiveActionPresetId = created.Id;
                    Save();
                    actionStatus = L("preset.created", trimmed);
                }
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndDisabled();
            ImGui.EndPopup();
        }
    }

    private void FindSelectedAction()
    {
        candidates = [];
        showCandidates = true;
        customTimelinePath = "";
        var id = (uint)actionId;
        var isEmote = emote;
        discovery = Task.Run<IReadOnlyList<SoundCandidate>>(async () =>
        {
            var found = await actions.FindAsync(id, isEmote, penumbra, lifetime).ConfigureAwait(false);
            return found.Select(candidate => candidate with { AudioIndex = actions.FindAudioIndex(candidate) }).ToArray();
        }, lifetime);
        actionStatus = L("action.reading_client");
    }

    private void CreateAudioPathForAction()
    {
        if (actionId <= 0)
        {
            actionStatus = L("action.need_valid_id");
            return;
        }

        var timeline = actions.FindPrimaryTimeline((uint)actionId, emote);
        if (timeline is null)
        {
            actionStatus = L("action.no_timeline");
            return;
        }

        candidates = [];
        showCandidates = false;
        customTimelinePath = timeline.TimelinePath;
        scdPath = $"sound/djstudio/{(emote ? "emote" : "action")}_{actionId}.scd";
        audioIndex = 0;
        actionStatus = L(timeline.ExistsInGame ? "action.created_path_preserve" : "action.created_path_simple", scdPath, timeline.TimelinePath);
    }

    private void InspectTemplate()
    {
        var path = NormalizedScdPath();
        var index = audioIndex;
        inspection = Task.Run(() => replacement.InspectAsync(path, index, lifetime), lifetime);
        actionStatus = L("action.inspecting");
    }

    private void DrawCandidates()
    {
        if (candidates.Count == 0)
            return;
        ImGui.TextDisabled(T("action.candidates_header", candidates.Count));
        ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - 42 * G);
        if (ImGui.SmallButton($"{T("common.close")}##hide_cand"))
        {
            showCandidates = false;
            return;
        }
        if (ImGui.BeginChild("##action_candidates_list", new Vector2(0, Math.Min(candidates.Count, 5) * ImGui.GetTextLineHeightWithSpacing() + 4)))
        {
            for (var index = 0; index < candidates.Count; index++)
            {
                var candidate = candidates[index];
                ImGui.PushID(index);
                var sound = candidate.SoundIndex?.ToString() ?? T("common.unknown");
                if (ImGui.Selectable($"{ImGuiLabel(candidate.Stage)} · {ImGuiLabel(candidate.ScdPath)} · Sound {sound}###candidate",
                    candidate.ScdPath == NormalizedScdPath()))
                {
                    scdPath = candidate.ScdPath;
                    customTimelinePath = "";
                    audioIndex = candidate.AudioIndex ?? -1;
                    showCandidates = false;
                    if (audioIndex < 0)
                        actionStatus = L("action.candidate_ambiguous");
                }
                Hint(candidate.ResourcePath);
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    private void ApplyPresetInPulsarMode(Track? effectiveTrack)
    {
        var validCollection = collection is { } choice && choice.Id != Guid.Empty && choice.Id == config.CollectionId;
        if (!validCollection)
        {
            actionStatus = L("action.err_need_collection");
            return;
        }

        var mods = ActionPresetStore.NormalizeAssociations(draftMods);
        if (actionId <= 0 && mods.Count == 0 && modLinker.TrackedCount == 0)
        {
            actionStatus = L("action.need_valid_id");
            return;
        }

        var collectionId = config.CollectionId;
        var targetActionId = actionId;
        var targetIsEmote = emote;
        var displayName = ActionName();
        var binding = new AnchoredBinding(targetActionId, targetIsEmote, "", 0, collectionId, null, displayName, null, mods);

        config.ActionId = targetActionId;
        config.Emote = targetIsEmote;
        config.ActiveActionPresetId = activePresetId;
        Save();

        // Keep Pulsar mode active: use Pulsar to play the song without switching to Anchored mode.
        var snapshot = playback.Snapshot();
        var bindAction = config.PulsarBindAction;
        Track? trackToPlay = null;
        if (!snapshot.External)
        {
            if (actionTrack != null)
            {
                trackToPlay = actionTrack;
                actionTrack = null;
            }
            else if (snapshot.Current == null && effectiveTrack != null)
            {
                trackToPlay = effectiveTrack;
            }
            if (!bindAction && trackToPlay != null)
            {
                playback.PlayNow(trackToPlay);
                trackToPlay = null;
            }
        }
        else
        {
            actionTrack = null;
        }

        pulsar.SetBoundAction(bindAction, targetActionId, targetIsEmote);
        var transition = pulsar.BeginActionTransition();
        StartPublication(async token =>
        {
            try
            {
                var actor = await anchoredAction.ValidateAndCaptureAsync(binding, token).ConfigureAwait(false);
                // Guarantee DJstudio does not replace any .scd in Pulsar mode.
                await penumbra.DisableAsync(collectionId, token).ConfigureAwait(false);
                var report = await modLinker.ApplyTemporaryAsync(collectionId, mods, token).ConfigureAwait(false);
                if (report.AppliedCount > 0 || report.RemovedCount > 0)
                {
                    await penumbra.RedrawLocalOnlyAsync(
                        collectionId,
                        actor.ObjectId,
                        actor.ObjectIndex,
                        actor.Address,
                        token).ConfigureAwait(false);
                }
                if (targetActionId > 0)
                    await anchoredAction.TriggerAsync(binding, actor, token).ConfigureAwait(false);

                // In bind-action mode, start or resume Pulsar playback once the action is triggered.
                if (bindAction && !snapshot.External)
                {
                    if (trackToPlay != null) playback.PlayNow(trackToPlay);
                    else if (playback.Snapshot() is { State: PlaybackState.Paused } pausedSnap)
                        playback.SetPaused(false, pausedSnap.RunId);
                }

                return targetActionId > 0
                    ? L("action.applied_pulsar_action", displayName)
                    : L("action.applied_pulsar_mods", report.AppliedCount);
            }
            finally
            {
                transition.Dispose();
            }
        }, L("action.applying_pulsar"));
    }

    private void TransitionAnchoredToPulsar(Guid prevCollection, Track? resumeTrack)
    {
        var targetCollection = collection is { } choice && choice.Id != Guid.Empty && choice.Id == config.CollectionId
            ? choice.Id
            : prevCollection;
        var mods = ActionPresetStore.NormalizeAssociations(draftMods);
        var targetActionId = actionId;
        var targetIsEmote = emote;
        var displayName = ActionName();
        var bindAction = config.PulsarBindAction;
        var isExternal = config.PulsarBeefweb;
        var playIntent = playback.IntentVersion;

        pulsar.SetBoundAction(bindAction, targetActionId, targetIsEmote);
        if (targetCollection == Guid.Empty)
        {
            if (prevCollection != Guid.Empty || modLinker.TrackedCount > 0)
                _ = modLinker.ClearAllTemporaryAsync(lifetime, prevCollection);
            if (!isExternal && resumeTrack != null)
                playback.TryPlayNow(resumeTrack, playIntent);
            return;
        }

        var binding = new AnchoredBinding(targetActionId, targetIsEmote, "", 0, targetCollection, null, displayName, null, mods);
        var transition = pulsar.BeginActionTransition();
        publicationCancellation?.Cancel();
        StartPublication(async token =>
        {
            try
            {
                // Disable DJstudio's self-managed SCD replacement first so Pulsar never plays replaced .scd audio.
                if (prevCollection != Guid.Empty)
                    await penumbra.DisableAsync(prevCollection, token).ConfigureAwait(false);
                if (targetCollection != prevCollection)
                    await penumbra.DisableAsync(targetCollection, token).ConfigureAwait(false);

                var actor = await anchoredAction.ValidateAndCaptureAsync(binding, token).ConfigureAwait(false);
                var appliedCount = 0;
                if (mods.Count > 0)
                {
                    var report = await modLinker.ApplyTemporaryAsync(targetCollection, mods, token).ConfigureAwait(false);
                    appliedCount = report.AppliedCount;
                }
                else
                {
                    await modLinker.ClearAllTemporaryAsync(token, prevCollection != Guid.Empty ? prevCollection : targetCollection).ConfigureAwait(false);
                }

                // Always redraw when leaving Anchored mode so the disabled SCD unloads cleanly before triggering & playing.
                await penumbra.RedrawLocalOnlyAsync(
                    targetCollection,
                    actor.ObjectId,
                    actor.ObjectIndex,
                    actor.Address,
                    token).ConfigureAwait(false);

                if (targetActionId > 0)
                    await anchoredAction.TriggerAsync(binding, actor, token).ConfigureAwait(false);

                if (!isExternal)
                {
                    if (resumeTrack != null)
                        playback.TryPlayNow(resumeTrack, playIntent);
                    else if (playback.Snapshot() is { State: PlaybackState.Paused } pausedSnap)
                        playback.SetPaused(false, pausedSnap.RunId);
                }
                else if (pulsar.External is { Playing: false, Duration: > 0 } ext && !pulsar.Busy)
                {
                    pulsar.Control("play", ext.Epoch);
                }

                return targetActionId > 0
                    ? L("action.applied_pulsar_action", displayName)
                    : L("action.applied_pulsar_mods", appliedCount);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!bindAction && !isExternal && resumeTrack != null)
                    playback.TryPlayNow(resumeTrack, playIntent);
                throw;
            }
            finally
            {
                transition.Dispose();
            }
        }, L("action.applying_pulsar"));
    }

    private void EnableAnchoredAndTakeOver(Track track)
    {
        if (!TryBuildBinding(out var binding, out var error))
        {
            actionStatus = error;
            return;
        }

        SaveBindingToConfig(binding);
        ActivateAnchoredMode(binding);
        actionTrack = null;
        playback.PlayNow(track);
        actionStatus = L("action.takeover_status", track.Title);
        queueStatus = L("action.takeover_queue", LocalizedText.FromFunc(() => AnchoredDisplayName(binding)));
    }

    private void TryEnableAnchoredFromQueue(Track? currentTrack)
    {
        if (!TryBuildBinding(out var binding, out var error))
        {
            queueStatus = error;
            actionStatus = queueStatus;
            return;
        }

        SaveBindingToConfig(binding);
        ActivateAnchoredMode(binding);
        queueStatus = L("action.enabled_queue", LocalizedText.FromFunc(() => AnchoredDisplayName(binding)));
        if (currentTrack is not null)
            playback.PlayNow(currentTrack);
    }

    private ScdSoundOptions CurrentSoundOptions(bool loop) => new(
        Loop: loop,
        AudioType: (ScdAudioType)Math.Clamp(scdAudioType, 0, AudioTypeCount - 1),
        Volume: scdOverrideVolume ? Math.Clamp(scdVolume, 0.1f, 2.0f) : null);

    private void ApplyGlobalSoundOptionsChanged()
    {
        var effectiveLoop = playback.Snapshot().Order == PlayOrder.RepeatOne || scdLoop;
        var opts = CurrentSoundOptions(effectiveLoop);
        if (activeAnchored != null)
            activeAnchored = activeAnchored with { SoundOptions = opts };
        activeAnchoredSession?.UpdateSoundOptions(opts);
        playback.RefreshAnchoredOptions();
    }

    private void ActivateAnchoredMode(AnchoredBinding binding)
    {
        var session = new AnchoredSession(binding, anchoredAction, replacement, penumbra, modLinker, log, music);
        activeAnchored = binding;
        activeAnchoredSession = session;
        pulsar.End();
        playback.SetScdLoop(scdLoop);
        playback.EnableAnchored(
            session,
            async token =>
            {
                await modLinker.ClearAllTemporaryAsync(token, session.ActiveCollectionId).ConfigureAwait(false);
                await penumbra.DisableAsync(session.ActiveCollectionId, token).ConfigureAwait(false);
            });
    }

    private void StopCurrentPlayback(PlaybackSnapshot snapshot)
    {
        var colId = collection?.Id is { } c && c != Guid.Empty ? c : config.CollectionId;
        if (snapshot.External)
        {
            pulsar.Control("stop", pulsar.External?.Epoch ?? 0);
            if (modLinker.TrackedCount > 0 || colId != Guid.Empty)
            {
                publicationCancellation?.Cancel();
                _ = modLinker.ClearAllTemporaryAsync(lifetime, colId);
            }
            return;
        }

        if (snapshot.Current != null)
        {
            playback.Stop(snapshot.RunId);
            if (snapshot.Mode != PlaybackMode.Anchored &&
                (modLinker.TrackedCount > 0 || (snapshot.Mode == PlaybackMode.Pulsar && colId != Guid.Empty)))
            {
                publicationCancellation?.Cancel();
                _ = modLinker.ClearAllTemporaryAsync(lifetime, colId);
            }
        }
        else if (modLinker.TrackedCount > 0)
        {
            publicationCancellation?.Cancel();
            _ = modLinker.ClearAllTemporaryAsync(lifetime, colId);
        }
    }

    private Guid ResolveAnchoredCollectionForSync()
    {
        if (collection is { } choice && choice.Id != Guid.Empty && choice.Id == config.CollectionId)
            return choice.Id;
        if (collection == null && activeAnchored != null && config.CollectionId == activeAnchored.CollectionId && config.CollectionId != Guid.Empty)
            return config.CollectionId;
        return Guid.Empty;
    }

    private bool EditorMatchesBinding(AnchoredBinding current, Guid colId)
    {
        if (actionId != current.ActionId ||
            emote != current.IsEmote ||
            audioIndex != current.AudioIndex ||
            colId != current.CollectionId)
            return false;
        if (!string.Equals(NormalizedScdPath(), current.ScdPath, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(NormalizedTimelinePath(), current.TimelinePath ?? "", StringComparison.OrdinalIgnoreCase))
            return false;
        return ActionPresetStore.SameAssociations(draftMods, current.ModAssociations);
    }

    private void SyncPendingAnchoredBinding()
    {
        pulsar.SetBoundAction(config.PulsarBindAction, actionId, emote);
        if (activeAnchoredSession is not { } session) return;
        var colId = ResolveAnchoredCollectionForSync();
        if (colId == Guid.Empty || !HasTemplate()) return;
        var currentPending = session.PendingBinding;
        if (EditorMatchesBinding(currentPending, colId)) return;

        string validatedScd;
        try
        {
            validatedScd = PenumbraModFiles.ValidateGamePath(NormalizedScdPath());
        }
        catch (ArgumentException)
        {
            return;
        }

        string? validatedTimeline = null;
        var trimmedTimeline = NormalizedTimelinePath();
        if (trimmedTimeline.Length > 0)
        {
            try
            {
                validatedTimeline = PenumbraModFiles.ValidateTimelinePath(trimmedTimeline);
            }
            catch (ArgumentException)
            {
                return;
            }
        }

        var effectiveLoop = playback.Snapshot().Order == PlayOrder.RepeatOne || scdLoop;
        var next = new AnchoredBinding(
            actionId,
            emote,
            validatedScd,
            audioIndex,
            colId,
            validatedTimeline,
            ActionName(),
            CurrentSoundOptions(effectiveLoop),
            ActionPresetStore.NormalizeAssociations(draftMods));

        if (next.SameTargetAndMods(currentPending)) return;
        session.UpdatePendingBinding(next);
        playback.RefreshAnchoredPreparation();
    }

    private void SyncAppliedAnchoredBinding()
    {
        if (activeAnchoredSession is not { AppliedBinding: var applied } || ReferenceEquals(activeAnchored, applied))
            return;
        activeAnchored = applied;
        if (config.ScdPath != applied.ScdPath ||
            config.CustomTimelinePath != (applied.TimelinePath ?? "") ||
            config.AudioIndex != applied.AudioIndex ||
            config.ActionId != applied.ActionId ||
            config.Emote != applied.IsEmote)
        {
            SaveBindingToConfig(applied);
        }
    }

    private void DeactivateAnchoredMode(LocalizedText message, bool clearLinkedMods = true)
    {
        var wasAnchored = activeAnchored != null || playback.Snapshot().Mode == PlaybackMode.Anchored;
        activeAnchored = null;
        activeAnchoredSession = null;
        pulsar.End();
        playback.DisableAnchored();
        var colId = collection?.Id is { } c && c != Guid.Empty ? c : config.CollectionId;
        if (clearLinkedMods && (wasAnchored || modLinker.TrackedCount > 0 || colId != Guid.Empty))
            _ = modLinker.ClearAllTemporaryAsync(lifetime, colId);
        queueStatus = message;
    }

    private bool TryBuildBinding(out AnchoredBinding binding, out LocalizedText error)
    {
        binding = null!;
        var validCollection = collection is { } choice && choice.Id != Guid.Empty && choice.Id == config.CollectionId;
        if (!validCollection)
        {
            error = L("action.err_need_collection");
            return false;
        }

        if (!HasTemplate())
        {
            error = L("action.err_need_scd");
            return false;
        }

        string validatedScd;
        try
        {
            validatedScd = PenumbraModFiles.ValidateGamePath(NormalizedScdPath());
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }

        string? validatedTimeline = null;
        var trimmedTimeline = NormalizedTimelinePath();
        if (trimmedTimeline.Length > 0)
        {
            try
            {
                validatedTimeline = PenumbraModFiles.ValidateTimelinePath(trimmedTimeline);
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        var display = ActionName();
        var effectiveLoop = playback.Snapshot().Order == PlayOrder.RepeatOne || scdLoop;
        var soundOptions = CurrentSoundOptions(effectiveLoop);

        var mods = ActionPresetStore.NormalizeAssociations(draftMods);
        binding = new AnchoredBinding(actionId, emote, validatedScd, audioIndex, config.CollectionId, validatedTimeline, display, soundOptions, mods);
        error = LocalizedText.Empty;
        return true;
    }

    private void SaveBindingToConfig(AnchoredBinding binding)
    {
        config.ScdPath = binding.ScdPath;
        config.CustomTimelinePath = binding.TimelinePath ?? "";
        config.AudioIndex = binding.AudioIndex;
        config.ActionId = binding.ActionId;
        config.Emote = binding.IsEmote;
        config.ScdLoop = scdLoop;
        config.ScdAudioType = scdAudioType;
        config.ScdOverrideVolume = scdOverrideVolume;
        config.ScdVolume = scdVolume;
        config.ActiveActionPresetId = activePresetId;
        Save();
    }
}

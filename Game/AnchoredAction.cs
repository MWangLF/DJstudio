using Dalamud.Plugin.Services;
using DJstudio.Core;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using Lumina.Excel.Sheets;
using ActionRow = Lumina.Excel.Sheets.Action;

namespace DJstudio.Game;

internal sealed record ActorSnapshot(ulong ObjectId, int ObjectIndex, nint Address, uint TerritoryType);

internal sealed record AnchoredBinding(
    int ActionId,
    bool IsEmote,
    string ScdPath,
    int AudioIndex,
    Guid CollectionId,
    string? TimelinePath,
    string DisplayName,
    DJstudio.Core.Audio.ScdSoundOptions? SoundOptions = null,
    IReadOnlyList<DJstudio.Core.Mods.PenumbraModAssociation>? ModAssociations = null)
{
    public bool SameTargetAndMods(AnchoredBinding? other)
    {
        if (other is null) return false;
        return ActionId == other.ActionId
            && IsEmote == other.IsEmote
            && AudioIndex == other.AudioIndex
            && CollectionId == other.CollectionId
            && string.Equals(ScdPath, other.ScdPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(TimelinePath ?? "", other.TimelinePath ?? "", StringComparison.OrdinalIgnoreCase)
            && DJstudio.Core.Mods.ActionPresetStore.SameAssociations(ModAssociations, other.ModAssociations);
    }
}

internal sealed class AnchoredAction(
    IFramework framework,
    IClientState clientState,
    IObjectTable objects,
    IDataManager data,
    IUnlockState unlockState,
    ITargetManager targets)
{
    public Task<ActorSnapshot> ValidateAndCaptureAsync(AnchoredBinding binding, CancellationToken token)
        => framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            var actor = CaptureActor();
            if (binding.ActionId > 0)
                EnsureUnlocked(binding);
            return actor;
        });

    public Task<bool> TriggerAsync(AnchoredBinding binding, ActorSnapshot expectedActor, CancellationToken token)
        => framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            var current = CaptureActor();
            if (current != expectedActor)
                throw new InvalidOperationException(I18n.T("anchored.err_zone"));

            if (binding.ActionId <= 0)
                return false;

            EnsureUnlocked(binding);
            return Execute(binding);
        });

    private ActorSnapshot CaptureActor()
    {
        if (!clientState.IsLoggedIn || objects.LocalPlayer is not { } player)
            throw new InvalidOperationException(I18n.T("anchored.err_login"));
        return new ActorSnapshot(player.GameObjectId, player.ObjectIndex, player.Address, clientState.TerritoryType);
    }

    private void EnsureUnlocked(AnchoredBinding binding)
    {
        if (binding.IsEmote)
        {
            if (!data.GetExcelSheet<Emote>().TryGetRow((uint)binding.ActionId, out var row))
                throw new InvalidOperationException(I18n.T("anchored.err_emote_missing", binding.ActionId));
            if (!unlockState.IsEmoteUnlocked(row))
            {
                var name = row.Name.ExtractText();
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(name)
                    ? I18n.T("anchored.err_emote_id_locked", binding.ActionId)
                    : I18n.T("anchored.err_emote_locked", name));
            }
        }
        else
        {
            if (!data.GetExcelSheet<ActionRow>().TryGetRow((uint)binding.ActionId, out var row))
                throw new InvalidOperationException(I18n.T("anchored.err_action_missing", binding.ActionId));
            if (!unlockState.IsActionUnlocked(row))
            {
                var name = row.Name.ExtractText();
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(name)
                    ? I18n.T("anchored.err_action_id_locked", binding.ActionId)
                    : I18n.T("anchored.err_action_locked", name));
            }
        }
    }

    private unsafe bool Execute(AnchoredBinding binding)
    {
        if (binding.IsEmote)
        {
            var manager = EmoteManager.Instance();
            if (manager == null)
                throw new InvalidOperationException(I18n.T("anchored.err_emote_mgr"));
            if (binding.ActionId > ushort.MaxValue)
                throw new InvalidOperationException(I18n.T("anchored.err_emote_range", binding.ActionId));
            manager->ExecuteEmote((ushort)binding.ActionId);
            return true;
        }
        else
        {
            var manager = ActionManager.Instance();
            if (manager == null)
                throw new InvalidOperationException(I18n.T("anchored.err_action_mgr"));
            var actionId = (uint)binding.ActionId;
            var targetId = targets.Target?.GameObjectId ?? 0xE0000000UL;
            var status = manager->GetActionStatus(ActionType.Action, actionId, targetId);
            if (status != 0)
                throw new InvalidOperationException(I18n.T("anchored.err_action_status", binding.ActionId, status));
            if (!manager->UseAction(ActionType.Action, actionId, targetId))
                throw new InvalidOperationException(I18n.T("anchored.err_action_rejected", binding.ActionId));
            return true;
        }
    }
}

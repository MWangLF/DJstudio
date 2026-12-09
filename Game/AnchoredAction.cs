using Dalamud.Plugin.Services;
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
    DJstudio.Core.Audio.ScdSoundOptions? SoundOptions = null);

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
                throw new InvalidOperationException("当前角色或所在区域已变化，已取消触发动作。");

            if (binding.ActionId <= 0)
                return false;

            EnsureUnlocked(binding);
            return Execute(binding);
        });

    private ActorSnapshot CaptureActor()
    {
        if (!clientState.IsLoggedIn || objects.LocalPlayer is not { } player)
            throw new InvalidOperationException("请先登录角色。");
        return new ActorSnapshot(player.GameObjectId, player.ObjectIndex, player.Address, clientState.TerritoryType);
    }

    private void EnsureUnlocked(AnchoredBinding binding)
    {
        if (binding.IsEmote)
        {
            if (!data.GetExcelSheet<Emote>().TryGetRow((uint)binding.ActionId, out var row))
                throw new InvalidOperationException($"未找到表情 #{binding.ActionId}。");
            if (!unlockState.IsEmoteUnlocked(row))
            {
                var name = row.Name.ExtractText();
                var label = string.IsNullOrWhiteSpace(name) ? $"表情 #{binding.ActionId}" : $"表情「{name}」";
                throw new InvalidOperationException($"{label}未解锁。");
            }
        }
        else
        {
            if (!data.GetExcelSheet<ActionRow>().TryGetRow((uint)binding.ActionId, out var row))
                throw new InvalidOperationException($"未找到动作 #{binding.ActionId}。");
            if (!unlockState.IsActionUnlocked(row))
            {
                var name = row.Name.ExtractText();
                var label = string.IsNullOrWhiteSpace(name) ? $"动作 #{binding.ActionId}" : $"动作「{name}」";
                throw new InvalidOperationException($"{label}未解锁。");
            }
        }
    }

    private unsafe bool Execute(AnchoredBinding binding)
    {
        if (binding.IsEmote)
        {
            var manager = EmoteManager.Instance();
            if (manager == null)
                throw new InvalidOperationException("EmoteManager 尚未就绪。");
            if (binding.ActionId > ushort.MaxValue)
                throw new InvalidOperationException($"表情 ID 超出范围（#{binding.ActionId}）。");
            manager->ExecuteEmote((ushort)binding.ActionId);
            return true;
        }
        else
        {
            var manager = ActionManager.Instance();
            if (manager == null)
                throw new InvalidOperationException("ActionManager 尚未就绪。");
            var actionId = (uint)binding.ActionId;
            var targetId = targets.Target?.GameObjectId ?? 0xE0000000UL;
            var status = manager->GetActionStatus(ActionType.Action, actionId, targetId);
            if (status != 0)
                throw new InvalidOperationException($"当前无法使用动作 #{binding.ActionId}（客户端状态码 {status}）。");
            if (!manager->UseAction(ActionType.Action, actionId, targetId))
                throw new InvalidOperationException($"客户端拒绝触发动作 #{binding.ActionId}。");
            return true;
        }
    }
}

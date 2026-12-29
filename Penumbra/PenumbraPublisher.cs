using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DJstudio.Core;
using DJstudio.Core.Mods;

namespace DJstudio.Penumbra;

public sealed record CollectionChoice(Guid Id, string Name, bool IndividualSet, string? NameKey = null)
{
    public string DisplayName => NameKey != null ? I18n.T(NameKey) : Name;
}

public sealed class PenumbraPublisher(IDalamudPluginInterface pluginInterface, IFramework framework, IObjectTable objects)
{
    private const int DefaultModPriority = 999;
    private static readonly TimeSpan RedrawTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PostRedrawSettleDelay = TimeSpan.FromMilliseconds(250);
    private readonly PenumbraIpc ipc = new(pluginInterface);
    private readonly SemaphoreSlim operation = new(1, 1);

    private sealed record Context(Guid Collection, string Root, string Character, uint HomeWorld, ulong ObjectId, int ObjectIndex, nint Address)
    {
        public PenumbraModFiles OpenFiles() => new(Root, Collection, Character, HomeWorld);
    }

    public Task<CollectionChoice> GetLocalCollectionAsync(CancellationToken token) => OnFramework(() =>
    {
        ipc.CheckVersion();
        if (objects.LocalPlayer is not { } player)
            return new CollectionChoice(Guid.Empty, I18n.T("penumbra.login_first"), false, "penumbra.login_first");
        var (valid, individual, collection) = ipc.ForObject(player.ObjectIndex);
        return valid ? new(collection.Id, collection.Name, individual) : new(Guid.Empty, I18n.T("penumbra.char_not_ready"), false, "penumbra.char_not_ready");
    }, token);

    public Task<string?> ResolvePathAsync(string gamePath, CancellationToken token)
        => ResolvePathCoreAsync(gamePath, excludeSelf: false, token);

    public Task<string?> ResolveExternalPathAsync(string gamePath, CancellationToken token)
        => ResolvePathCoreAsync(gamePath, excludeSelf: true, token);

    private Task<string?> ResolvePathCoreAsync(string gamePath, bool excludeSelf, CancellationToken token) => OnFramework<string?>(() =>
    {
        try
        {
            ipc.CheckVersion();
            ipc.CheckPublishingEndpoints();
            if (objects.LocalPlayer is not { } player)
                return null;
            var resolved = ipc.Resolve(gamePath, player.ObjectIndex);
            if (string.IsNullOrWhiteSpace(resolved))
                return null;
            if (excludeSelf)
            {
                var (valid, _, choice) = ipc.ForObject(player.ObjectIndex);
                var root = ipc.Root;
                if (valid && choice.Id != Guid.Empty && !string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root))
                {
                    var files = new PenumbraModFiles(root, choice.Id, player.Name.TextValue, player.HomeWorld.RowId);
                    if (files.OwnsPath(resolved))
                        return null;
                }
            }
            return resolved;
        }
        catch
        {
            return null;
        }
    }, token);

    public Task<string> PublishAsync(string gamePath, byte[] scd, Guid expectedCollection, CancellationToken token,
        string? timelinePath = null, byte[]? timelineBytes = null)
        => PublishCoreAsync(gamePath, scd, expectedCollection, expectedActor: null, timelinePath, timelineBytes, token);

    public Task<string> PublishAsync(string gamePath, byte[] scd, Guid expectedCollection,
        ulong expectedObjectId, int expectedObjectIndex, nint expectedAddress, CancellationToken token,
        string? timelinePath = null, byte[]? timelineBytes = null)
        => PublishCoreAsync(gamePath, scd, expectedCollection,
            (expectedObjectId, expectedObjectIndex, expectedAddress), timelinePath, timelineBytes, token);

    private async Task<string> PublishCoreAsync(
        string gamePath,
        byte[] scd,
        Guid expectedCollection,
        (ulong ObjectId, int ObjectIndex, nint Address)? expectedActor,
        string? timelinePath,
        byte[]? timelineBytes,
        CancellationToken token)
    {
        PenumbraModFiles.ValidateGamePath(gamePath);
        if (timelinePath is not null)
            PenumbraModFiles.ValidateTimelinePath(timelinePath);
        if ((timelinePath is null) != (timelineBytes is null))
            throw new ArgumentException(I18n.T("penumbra.err_timeline_pair"));

        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var context = await OnFramework(() => GetContext(expectedCollection, expectedActor, publishing: true), token).ConfigureAwait(false);
            var files = context.OpenFiles();
            var registered = await OnFramework(() => ipc.Registered(files.DirectoryName), token).ConfigureAwait(false);
            var baseline = files.Read(registered) ?? files.Create();
            var asset = files.Store(gamePath, scd, token);
            var timelineAsset = timelinePath is not null && timelineBytes is not null
                ? files.StoreTimeline(timelinePath, timelineBytes, token)
                : null;
            var candidate = files.Build(baseline, asset, timelineAsset);
            var previous = await OnFramework(() =>
            {
                ValidateContext(context, publishing: true);
                if (ipc.Registered(files.DirectoryName) != registered)
                    throw new InvalidOperationException(I18n.T("penumbra.err_reg_changed"));
                if (registered)
                {
                    ipc.AssertNoTemporarySettings(context.Collection, files.DirectoryName);
                    ipc.AssertOtherCollectionsDisabled(context.Collection, files.DirectoryName);
                }
                return registered ? ipc.ReadSetting(context.Collection, files.DirectoryName, ownOnly: true) : null;
            }, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            files.Replace(baseline, candidate);
            var settingsTouched = false;
            var loadAttempted = false;
            try
            {
                files.Verify(candidate);
                await OnFramework(() =>
                {
                    ValidateContext(context, publishing: true);
                    if (ipc.Registered(files.DirectoryName) != registered ||
                        (registered && ipc.ReadSetting(context.Collection, files.DirectoryName, ownOnly: true) != previous))
                        throw new InvalidOperationException(I18n.T("penumbra.err_state_changed"));
                    loadAttempted = true;
                    ipc.Load(files.DirectoryName, registered);
                    ipc.AssertNoTemporarySettings(context.Collection, files.DirectoryName);
                    ipc.AssertOtherCollectionsDisabled(context.Collection, files.DirectoryName);
                    settingsTouched = true;
                    ipc.SetEnabled(context.Collection, files.DirectoryName, true);
                    EnsurePriorityWins(context, files.DirectoryName, registered, previous, asset, timelineAsset);
                    ipc.AssertOtherCollectionsDisabled(context.Collection, files.DirectoryName);
                    if (!SamePath(ipc.Resolve(gamePath, context.ObjectIndex), asset.FullPath))
                        throw new InvalidOperationException(I18n.T("penumbra.err_scd_not_resolved"));
                    if (timelineAsset is not null &&
                        !SamePath(ipc.Resolve(timelineAsset.GamePath, context.ObjectIndex), timelineAsset.FullPath))
                        throw new InvalidOperationException(I18n.T("penumbra.err_tmb_not_resolved"));
                    if (baseline.Mapping is { } old && old.GamePath != gamePath &&
                        SamePath(ipc.Resolve(old.GamePath, context.ObjectIndex), old.FullPath))
                        throw new InvalidOperationException(I18n.T("penumbra.err_prev_scd"));
                    if (baseline.Timeline is { } oldTimeline && oldTimeline.GamePath != timelineAsset?.GamePath &&
                        SamePath(ipc.Resolve(oldTimeline.GamePath, context.ObjectIndex), oldTimeline.FullPath))
                        throw new InvalidOperationException(I18n.T("penumbra.err_prev_tmb"));
                    return true;
                }, token).ConfigureAwait(false);
                files.PruneUnusedAssets(candidate);
                return asset.FullPath;
            }
            catch (Exception publishError)
            {
                try
                {
                    files.Replace(candidate, baseline);
                    if (loadAttempted)
                    {
                        await OnFramework(() =>
                        {
                            ipc.CheckVersion();
                            ipc.CheckPublishingEndpoints();
                            if (!SamePath(ipc.Root, context.Root))
                                throw new InvalidOperationException(I18n.T("penumbra.err_root_changed"));
                            var present = ipc.Registered(files.DirectoryName);
                            if (present || registered)
                                ipc.Load(files.DirectoryName, present);
                            if (settingsTouched && ipc.Registered(files.DirectoryName))
                                ipc.RestoreSetting(context.Collection, files.DirectoryName, previous);
                            return true;
                        }, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception rollbackError)
                {
                    throw new InvalidOperationException(I18n.T("penumbra.err_publish_rollback", publishError.Message, rollbackError.Message),
                        new AggregateException(publishError, rollbackError));
                }
                throw;
            }
        }
        finally { operation.Release(); }
    }

    public Task RedrawLocalAsync(
        Guid expectedCollection,
        ulong expectedObjectId,
        int expectedObjectIndex,
        nint expectedAddress,
        string gamePath,
        CancellationToken token)
    {
        PenumbraModFiles.ValidateGamePath(gamePath);
        return RedrawLocalCoreAsync(expectedCollection, expectedObjectId, expectedObjectIndex, expectedAddress, gamePath, token);
    }

    public Task RedrawLocalOnlyAsync(
        Guid expectedCollection,
        ulong expectedObjectId,
        int expectedObjectIndex,
        nint expectedAddress,
        CancellationToken token) =>
        RedrawLocalCoreAsync(expectedCollection, expectedObjectId, expectedObjectIndex, expectedAddress, gamePath: null, token);

    private async Task RedrawLocalCoreAsync(
        Guid expectedCollection,
        ulong expectedObjectId,
        int expectedObjectIndex,
        nint expectedAddress,
        string? gamePath,
        CancellationToken token)
    {
        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var expectedActor = (expectedObjectId, expectedObjectIndex, expectedAddress);
            var redrawn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            void OnRedrawn(nint address, int objectIndex)
            {
                if (objectIndex == expectedObjectIndex && address == expectedAddress)
                    redrawn.TrySetResult(true);
            }

            var context = await OnFramework(() =>
            {
                var captured = GetContext(expectedCollection, expectedActor, publishing: true);
                ipc.CheckRedrawEndpoints();
                if (gamePath is not null)
                {
                    var files = captured.OpenFiles();
                    var resolved = ipc.Resolve(gamePath, captured.ObjectIndex);
                    if (!files.OwnsPath(resolved))
                        throw new InvalidOperationException(I18n.T("penumbra.err_scd_unlinked_before"));
                }
                ipc.SubscribeRedrawn(OnRedrawn);
                try
                {
                    ipc.RedrawObject(captured.ObjectIndex);
                }
                catch
                {
                    ipc.UnsubscribeRedrawn(OnRedrawn);
                    throw;
                }
                return captured;
            }, token).ConfigureAwait(false);

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(RedrawTimeout);
                try
                {
                    await redrawn.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException(I18n.T("penumbra.err_redraw_timeout"));
                }
            }
            finally
            {
                await framework.RunOnFrameworkThread(() => ipc.UnsubscribeRedrawn(OnRedrawn)).ConfigureAwait(false);
            }

            // Allow the freshly recreated DrawObject and its VFX skeleton bind points to settle for a few
            // frames before TriggerAsync fires ExecuteEmote, preventing frame-0 / start VFX from being dropped.
            await Task.Delay(PostRedrawSettleDelay, token).ConfigureAwait(false);

            await OnFramework(() =>
            {
                ValidateContext(context, publishing: true);
                if (gamePath is not null)
                {
                    var files = context.OpenFiles();
                    if (!files.OwnsPath(ipc.Resolve(gamePath, context.ObjectIndex)))
                        throw new InvalidOperationException(I18n.T("penumbra.err_scd_unlinked_after"));
                }
                return true;
            }, token).ConfigureAwait(false);

            if (gamePath is not null)
            {
                var activeFiles = context.OpenFiles();
                if (activeFiles.Read(registered: true) is { } activeManifest)
                    activeFiles.PruneUnusedAssets(activeManifest);
            }
        }
        finally { operation.Release(); }
    }

    public async Task DisableAsync(Guid expectedCollection, CancellationToken token)
    {
        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var context = await OnFramework(() => GetContext(expectedCollection, expectedActor: null, publishing: false), token).ConfigureAwait(false);
            var files = context.OpenFiles();
            var registered = await OnFramework(() => ipc.Registered(files.DirectoryName), token).ConfigureAwait(false);
            if (files.Read(registered) is not { Mapping: var mapping, Timeline: var timeline } || !registered)
                return;
            await OnFramework(() =>
            {
                ValidateContext(context, publishing: false);
                if (!ipc.Registered(files.DirectoryName))
                    return true;
                ipc.AssertNoTemporarySettings(context.Collection, files.DirectoryName);
                ipc.SetEnabled(context.Collection, files.DirectoryName, false);
                if (ipc.ReadSetting(context.Collection, files.DirectoryName) is { Enabled: true } ||
                    (mapping is not null && SamePath(ipc.Resolve(mapping.GamePath, context.ObjectIndex), mapping.FullPath)) ||
                    (timeline is not null && SamePath(ipc.Resolve(timeline.GamePath, context.ObjectIndex), timeline.FullPath)))
                    throw new InvalidOperationException(I18n.T("penumbra.err_disable_unconfirmed"));
                return true;
            }, token).ConfigureAwait(false);
        }
        finally { operation.Release(); }
    }

    private void EnsurePriorityWins(
        Context context,
        string directoryName,
        bool wasRegistered,
        PenumbraIpc.Setting? previous,
        PenumbraModFiles.Asset audioAsset,
        PenumbraModFiles.Asset? timelineAsset)
    {
        var current = ipc.ReadSetting(context.Collection, directoryName)?.Priority ?? 0;
        if ((!wasRegistered || previous is null || previous.Value.Priority == 0) && current < DefaultModPriority)
        {
            ipc.SetPriority(context.Collection, directoryName, DefaultModPriority);
            current = DefaultModPriority;
        }

        var audioWins = SamePath(ipc.Resolve(audioAsset.GamePath, context.ObjectIndex), audioAsset.FullPath);
        var timelineWins = timelineAsset is null ||
            SamePath(ipc.Resolve(timelineAsset.GamePath, context.ObjectIndex), timelineAsset.FullPath);
        if (audioWins && timelineWins)
            return;

        // Automatically raise DJstudio's mod priority above other enabled mods in this collection
        // so borrowing a mod's SCD path overrides it cleanly without modifying the source mod.
        var highest = ipc.GetHighestEnabledPriority(context.Collection, directoryName);
        var target = highest is { } max
            ? Math.Max(DefaultModPriority, Math.Max(current, max) + 10)
            : Math.Max(DefaultModPriority, current + 10);
        if (target > current)
            ipc.SetPriority(context.Collection, directoryName, target);
    }

    private Context GetContext(Guid expectedCollection, (ulong ObjectId, int ObjectIndex, nint Address)? expectedActor, bool publishing)
    {
        ipc.CheckVersion();
        ipc.CheckPublishingEndpoints();
        if (publishing && !ipc.GloballyEnabled)
            throw new InvalidOperationException(I18n.T("penumbra.err_disabled"));
        if (objects.LocalPlayer is not { } player)
            throw new InvalidOperationException(I18n.T("anchored.err_login"));
        if (expectedActor is { } actor &&
            (player.GameObjectId != actor.ObjectId || player.ObjectIndex != actor.ObjectIndex || player.Address != actor.Address))
            throw new InvalidOperationException(I18n.T("penumbra.err_char_changed"));
        var (valid, _, choice) = ipc.ForObject(player.ObjectIndex);
        if (!valid || expectedCollection == Guid.Empty || choice.Id != expectedCollection)
            throw new InvalidOperationException(I18n.T("penumbra.err_collection_changed"));
        var root = ipc.Root;
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new InvalidOperationException(I18n.T("penumbra.err_need_root"));
        return new(choice.Id, root, player.Name.TextValue, player.HomeWorld.RowId, player.GameObjectId, player.ObjectIndex, player.Address);
    }

    private void ValidateContext(Context captured, bool publishing)
    {
        if (GetContext(captured.Collection, (captured.ObjectId, captured.ObjectIndex, captured.Address), publishing) != captured)
            throw new InvalidOperationException(I18n.T("penumbra.err_char_or_root_changed"));
    }

    private Task<T> OnFramework<T>(Func<T> action, CancellationToken token) => framework.RunOnFrameworkThread(() =>
    {
        token.ThrowIfCancellationRequested();
        try { return action(); }
        catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException != null)
        {
            var cause = ex.GetBaseException();
            var detail = cause is ArgumentOutOfRangeException { ParamName: "index" }
                ? I18n.T("penumbra.err_index_oob")
                : cause.Message;
            throw new InvalidOperationException(I18n.T("penumbra.err_call_failed", detail), ex);
        }
    });

    private static bool SamePath(string left, string right) =>
        string.Equals(left.Replace('\\', '/').TrimEnd('/'), right.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}

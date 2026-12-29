using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DJstudio.Core;
using DJstudio.Core.Mods;

namespace DJstudio.Penumbra;

internal sealed record ModOptionGroupInfo(string Name, string[] Options, int GroupType)
{
    public bool IsMulti => GroupType is 1 or 3;
}

internal sealed record ModDetailsSnapshot(
    string Directory,
    string Name,
    IReadOnlyList<ModOptionGroupInfo> Groups,
    bool CurrentEnabled,
    int CurrentPriority,
    Dictionary<string, List<string>> CurrentOptions);

internal sealed record ModApplyReport(int AppliedCount, int RemovedCount, IReadOnlyList<string> Warnings);

internal sealed class PenumbraModLinker(IDalamudPluginInterface pluginInterface, IFramework framework, IPluginLog log) : IDisposable
{
    private const string SourceName = "DJstudio";
    private const int LockKey = 0x444A5354;
    private readonly PenumbraIpc ipc = new(pluginInterface);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<Guid, HashSet<string>> appliedByCollection = [];
    private volatile bool disposed;

    public int TrackedCount
    {
        get
        {
            lock (appliedByCollection)
                return appliedByCollection.Values.Sum(set => set.Count);
        }
    }

    public Task<ModDetailsSnapshot> GetModDetailsAsync(Guid collectionId, string directory, string name, CancellationToken token) =>
        OnFramework(() =>
        {
            ipc.CheckVersion();
            ipc.CheckModLinkEndpoints();
            var rawGroups = ipc.GetAvailableSettings(directory);
            var groups = new List<ModOptionGroupInfo>();
            if (rawGroups != null)
            {
                foreach (var (groupName, (options, groupType)) in rawGroups)
                    groups.Add(new ModOptionGroupInfo(groupName, options ?? [], groupType));
            }
            var current = collectionId != Guid.Empty ? ipc.ReadFullSetting(collectionId, directory, ownOnly: false) : null;
            var currentOpts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (current?.Options != null)
            {
                foreach (var (k, v) in current.Options)
                    currentOpts[k] = v != null ? [..v] : [];
            }
            return new ModDetailsSnapshot(
                directory,
                string.IsNullOrWhiteSpace(name) ? directory : name,
                groups.AsReadOnly(),
                current?.Enabled ?? false,
                current?.Priority ?? 0,
                currentOpts);
        }, token);

    public Task<IReadOnlyList<PenumbraModAssociation>> CaptureEnabledModsAsync(Guid collectionId, CancellationToken token) =>
        OnFramework<IReadOnlyList<PenumbraModAssociation>>(() =>
        {
            ipc.CheckVersion();
            ipc.CheckModLinkEndpoints();
            if (collectionId == Guid.Empty)
                throw new InvalidOperationException(I18n.T("action.err_need_collection"));

            var list = new List<PenumbraModAssociation>();
            foreach (var (dir, name) in ipc.GetModList())
            {
                if (ActionPresetStore.IsSelfManagedModDirectory(dir)) continue;
                var current = ipc.ReadFullSetting(collectionId, dir, ownOnly: false);
                if (current is not { Enabled: true }) continue;
                var opts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                if (current.Options != null)
                {
                    foreach (var (group, selected) in current.Options)
                        opts[group] = selected != null ? [..selected] : [];
                }
                list.Add(new PenumbraModAssociation
                {
                    ModDirectory = dir,
                    ModName = string.IsNullOrWhiteSpace(name) ? dir : name,
                    Enabled = true,
                    Priority = current.Priority != 0 ? current.Priority : null,
                    Settings = opts,
                });
            }
            list.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName));
            return list.AsReadOnly();
        }, token);

    public async Task<ModApplyReport> ApplyTemporaryAsync(
        Guid collectionId,
        IReadOnlyList<PenumbraModAssociation> associations,
        CancellationToken token)
    {
        if (disposed) return new(0, 0, []);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (disposed) return new(0, 0, []);
            var desired = ActionPresetStore.NormalizeAssociations(associations);
            return await OnFramework(() =>
            {
                if (disposed) return new ModApplyReport(0, 0, []);
                if (desired.Count == 0 && TrackedCount == 0)
                    return new ModApplyReport(0, 0, []);

                ipc.CheckVersion();
                ipc.CheckModLinkEndpoints();

                var warnings = new List<string>();
                var removed = 0;
                var applied = 0;

                IReadOnlyList<(Guid CollectionId, string ModDirectory)> removals;
                lock (appliedByCollection)
                    removals = ActionPresetStore.ComputeTempRemovals(appliedByCollection, collectionId, desired);

                foreach (var (oldCollection, oldDir) in removals)
                {
                    var code = ipc.TryRemoveTemporarySetting(oldCollection, oldDir, LockKey);
                    if (code is 0 or 1 or 5) // Success, NothingChanged, ModMissing
                    {
                        Untrack(oldCollection, oldDir);
                        if (code == 0) removed++;
                    }
                    else
                    {
                        Untrack(oldCollection, oldDir);
                        warnings.Add(I18n.T("preset.warn_restore_failed", oldDir, code));
                    }
                }

                if (desired.Count == 0 || collectionId == Guid.Empty)
                    return new ModApplyReport(0, removed, warnings.AsReadOnly());

                var modMap = ipc.GetModList();
                foreach (var assoc in desired)
                {
                    if (!modMap.ContainsKey(assoc.ModDirectory))
                    {
                        Untrack(collectionId, assoc.ModDirectory);
                        warnings.Add(I18n.T("preset.warn_mod_missing", assoc.DisplayName));
                        continue;
                    }

                    // Remove DJstudio's own previous temporary layer first so ReadFullSetting reads the
                    // user's underlying permanent/inherited settings instead of re-baking stale overrides.
                    if (IsTracked(collectionId, assoc.ModDirectory))
                    {
                        var removeCode = ipc.TryRemoveTemporarySetting(collectionId, assoc.ModDirectory, LockKey);
                        if (removeCode is 0 or 1 or 5)
                            Untrack(collectionId, assoc.ModDirectory);
                    }

                    var available = ipc.GetAvailableSettings(assoc.ModDirectory);
                    var current = ipc.ReadFullSetting(collectionId, assoc.ModDirectory, ownOnly: false);
                    var priority = assoc.Priority ?? current?.Priority ?? 0;
                    var merged = MergeSettings(assoc, available, current?.Options, warnings);

                    var code = ipc.TrySetTemporarySetting(collectionId, assoc.ModDirectory, assoc.Enabled, priority, merged, SourceName, LockKey);
                    if (code is 0 or 1)
                    {
                        Track(collectionId, assoc.ModDirectory);
                        applied++;
                    }
                    else if (code == 19)
                    {
                        warnings.Add(I18n.T("preset.warn_mod_locked", assoc.DisplayName));
                    }
                    else
                    {
                        warnings.Add(I18n.T("preset.warn_mod_apply_failed", assoc.DisplayName, code));
                    }
                }

                if (warnings.Count > 0)
                    log.Warning("DJstudio Penumbra mod link warnings: {Warnings}", string.Join(" | ", warnings));
                return new ModApplyReport(applied, removed, warnings.AsReadOnly());
            }, token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task<int> ClearAllTemporaryAsync(CancellationToken token, Guid fallbackCollection = default)
    {
        if (disposed || (TrackedCount == 0 && fallbackCollection == Guid.Empty)) return 0;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (disposed) return 0;
            return await OnFramework(() => disposed ? 0 : ClearTrackedCore(fallbackCollection), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warning(ex, "DJstudio failed to clear temporary Penumbra mod settings");
            return 0;
        }
        finally { gate.Release(); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (TrackedCount > 0)
        {
            try
            {
                ClearTrackedCore();
            }
            catch (Exception ex)
            {
                log.Warning(ex, "DJstudio failed to clean up temporary Penumbra mod settings on dispose");
            }
        }
        // Do not dispose gate here: background tasks unwinding finally { gate.Release(); } would throw ObjectDisposedException,
        // and blocking on gate from the framework thread would deadlock with RunOnFrameworkThread.
    }

    private int ClearTrackedCore(Guid fallbackCollection = default)
    {
        List<(Guid CollectionId, string ModDirectory)> snapshot;
        HashSet<Guid> collections;
        lock (appliedByCollection)
        {
            snapshot = [];
            collections = [];
            foreach (var (col, dirs) in appliedByCollection)
            {
                if (col != Guid.Empty) collections.Add(col);
                foreach (var dir in dirs)
                    snapshot.Add((col, dir));
            }
            appliedByCollection.Clear();
        }
        if (fallbackCollection != Guid.Empty)
            collections.Add(fallbackCollection);
        if ((snapshot.Count == 0 && collections.Count == 0) || !ipc.HasModLinkEndpoints) return 0;

        var removed = 0;
        foreach (var (col, dir) in snapshot)
        {
            try
            {
                if (ipc.TryRemoveTemporarySetting(col, dir, LockKey) == 0)
                    removed++;
            }
            catch
            {
                // Best-effort cleanup during disable/dispose.
            }
        }
        if (ipc.HasRemoveAllTemporarySettings)
        {
            foreach (var col in collections)
            {
                try
                {
                    if (ipc.TryRemoveAllTemporarySettings(col, LockKey) == 0 && removed == 0)
                        removed++;
                }
                catch
                {
                    // Best-effort sweep for any remaining DJstudio-locked temporary settings.
                }
            }
        }
        return removed;
    }

    private bool IsTracked(Guid collectionId, string directory)
    {
        lock (appliedByCollection)
            return appliedByCollection.TryGetValue(collectionId, out var set) && set.Contains(directory);
    }

    private void Track(Guid collectionId, string directory)
    {
        lock (appliedByCollection)
        {
            if (!appliedByCollection.TryGetValue(collectionId, out var set))
                appliedByCollection[collectionId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(directory);
        }
    }

    private void Untrack(Guid collectionId, string directory)
    {
        lock (appliedByCollection)
        {
            if (!appliedByCollection.TryGetValue(collectionId, out var set)) return;
            set.Remove(directory);
            if (set.Count == 0) appliedByCollection.Remove(collectionId);
        }
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> MergeSettings(
        PenumbraModAssociation assoc,
        IReadOnlyDictionary<string, (string[] Options, int GroupType)>? available,
        Dictionary<string, List<string>>? currentOptions,
        List<string> warnings)
    {
        var merged = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (currentOptions != null)
        {
            foreach (var (group, selected) in currentOptions)
            {
                if (available == null || available.ContainsKey(group))
                    merged[group] = selected != null ? [..selected] : [];
            }
        }

        if (assoc.Settings == null) return merged;
        foreach (var (group, desiredOptions) in assoc.Settings)
        {
            if (available != null)
            {
                if (!available.TryGetValue(group, out var info))
                {
                    warnings.Add(I18n.T("preset.warn_group_missing", assoc.DisplayName, group));
                    continue;
                }
                var validSet = new HashSet<string>(info.Options ?? [], StringComparer.Ordinal);
                var filtered = new List<string>();
                foreach (var opt in desiredOptions ?? [])
                {
                    if (validSet.Contains(opt)) filtered.Add(opt);
                    else warnings.Add(I18n.T("preset.warn_option_missing", assoc.DisplayName, group, opt));
                }
                if (info.GroupType is 0 or 2 && filtered.Count == 0 && info.Options is { Length: > 0 })
                    continue; // Keep current valid single-select option if desired option disappeared.
                merged[group] = filtered;
            }
            else
            {
                merged[group] = desiredOptions != null ? [..desiredOptions] : [];
            }
        }
        return merged;
    }

    private Task<T> OnFramework<T>(Func<T> action, CancellationToken token) => framework.RunOnFrameworkThread(() =>
    {
        token.ThrowIfCancellationRequested();
        return action();
    });
}

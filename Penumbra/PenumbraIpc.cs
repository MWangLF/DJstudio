using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using DJstudio.Core;

namespace DJstudio.Penumbra;

internal sealed class PenumbraIpc(IDalamudPluginInterface pluginInterface)
{
    private readonly ICallGateSubscriber<(int Major, int Minor)> apiVersion =
        pluginInterface.GetIpcSubscriber<(int, int)>("Penumbra.ApiVersion.V5");
    private readonly ICallGateSubscriber<bool> enabled = pluginInterface.GetIpcSubscriber<bool>("Penumbra.GetEnabledState");
    private readonly ICallGateSubscriber<string> modDirectory = pluginInterface.GetIpcSubscriber<string>("Penumbra.GetModDirectory");
    private readonly ICallGateSubscriber<int, (bool ObjectValid, bool IndividualSet, (Guid Id, string Name) Collection)> objectCollection =
        pluginInterface.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5");
    private readonly ICallGateSubscriber<byte, (Guid Id, string Name)?> specialCollection =
        pluginInterface.GetIpcSubscriber<byte, (Guid, string)?>("Penumbra.GetCollection");
    private readonly ICallGateSubscriber<string, int, string> resolve =
        pluginInterface.GetIpcSubscriber<string, int, string>("Penumbra.ResolveGameObjectPath");
    private readonly ICallGateSubscriber<Dictionary<string, string>> modList =
        pluginInterface.GetIpcSubscriber<Dictionary<string, string>>("Penumbra.GetModList");
    private readonly ICallGateSubscriber<string, int> add = pluginInterface.GetIpcSubscriber<string, int>("Penumbra.AddMod.V5");
    private readonly ICallGateSubscriber<string, string, int> reload =
        pluginInterface.GetIpcSubscriber<string, string, int>("Penumbra.ReloadMod.V5");
    private readonly ICallGateSubscriber<Guid, string, string, bool, int> setEnabled =
        pluginInterface.GetIpcSubscriber<Guid, string, string, bool, int>("Penumbra.TrySetMod.V5");
    private readonly ICallGateSubscriber<Guid, string, string, bool, int> setInherited =
        pluginInterface.GetIpcSubscriber<Guid, string, string, bool, int>("Penumbra.TryInheritMod.V5");
    private readonly ICallGateSubscriber<Guid, string, string, int, int> setPriority =
        pluginInterface.GetIpcSubscriber<Guid, string, string, int, int>("Penumbra.TrySetModPriority.V5");
    private readonly ICallGateSubscriber<Guid, string, string, bool, (int Code, (bool Enabled, int Priority, Dictionary<string, List<string>> Options, bool Inherited)? Settings)> currentSettings =
        pluginInterface.GetIpcSubscriber<Guid, string, string, bool, (int, (bool, int, Dictionary<string, List<string>>, bool)?)>("Penumbra.GetCurrentModSettings.V5");
    private readonly ICallGateSubscriber<string, string, bool, (int Code, Dictionary<Guid, (bool Enabled, int Priority, Dictionary<string, List<string>> Options, bool Inherited, bool Temporary)> Settings)> allSettings =
        pluginInterface.GetIpcSubscriber<string, string, bool, (int, Dictionary<Guid, (bool, int, Dictionary<string, List<string>>, bool, bool)>)>("Penumbra.GetSettingsInAllCollections");
    private readonly ICallGateSubscriber<Guid, string, string, int, (int Code, (bool ForceInherit, bool Enabled, int Priority, Dictionary<string, List<string>> Options)? Settings, string Source)> temporarySettings =
        pluginInterface.GetIpcSubscriber<Guid, string, string, int, (int, (bool, bool, int, Dictionary<string, List<string>>)?, string)>("Penumbra.QueryTemporaryModSettings.V5");
    private readonly ICallGateSubscriber<string, string, IReadOnlyDictionary<string, (string[], int)>?> availableSettings =
        pluginInterface.GetIpcSubscriber<string, string, IReadOnlyDictionary<string, (string[], int)>?>("Penumbra.GetAvailableModSettings.V5");
    private readonly ICallGateSubscriber<Guid, string, string, (bool, bool, int, IReadOnlyDictionary<string, IReadOnlyList<string>>), string, int, int> setTemporarySettings =
        pluginInterface.GetIpcSubscriber<Guid, string, string, (bool, bool, int, IReadOnlyDictionary<string, IReadOnlyList<string>>), string, int, int>("Penumbra.SetTemporaryModSettings.V5");
    private readonly ICallGateSubscriber<Guid, string, string, int, int> removeTemporarySettings =
        pluginInterface.GetIpcSubscriber<Guid, string, string, int, int>("Penumbra.RemoveTemporaryModSettings.V5");
    private readonly ICallGateSubscriber<Guid, int, int> removeAllTemporarySettings =
        pluginInterface.GetIpcSubscriber<Guid, int, int>("Penumbra.RemoveAllTemporaryModSettings.V5");
    private readonly ICallGateSubscriber<int, int, object> redrawObject =
        pluginInterface.GetIpcSubscriber<int, int, object>("Penumbra.RedrawObject.V5");
    private readonly ICallGateSubscriber<nint, int, object> gameObjectRedrawn =
        pluginInterface.GetIpcSubscriber<nint, int, object>("Penumbra.GameObjectRedrawn");

    internal readonly record struct Setting(bool Enabled, int Priority);
    internal sealed record FullSetting(bool Enabled, int Priority, Dictionary<string, List<string>> Options, bool Inherited);

    public void CheckVersion()
    {
        if (!apiVersion.HasFunction || !objectCollection.HasFunction)
            throw new InvalidOperationException(I18n.T("penumbra.err_ipc_collection"));
        var version = apiVersion.InvokeFunc();
        if (version.Major != 5 || version.Minor < 19)
            throw new NotSupportedException(I18n.T("penumbra.err_ipc_version", version.Major, version.Minor));
    }

    public void CheckPublishingEndpoints()
    {
        if (!enabled.HasFunction || !modDirectory.HasFunction || !specialCollection.HasFunction || !resolve.HasFunction ||
            !modList.HasFunction || !add.HasFunction || !reload.HasFunction || !setEnabled.HasFunction ||
            !setInherited.HasFunction || !setPriority.HasFunction || !currentSettings.HasFunction ||
            !allSettings.HasFunction || !temporarySettings.HasFunction)
            throw new InvalidOperationException(I18n.T("penumbra.err_ipc_publish"));
    }

    public void CheckBrowseEndpoints()
    {
        if (!modDirectory.HasFunction || !modList.HasFunction)
            throw new InvalidOperationException(I18n.T("penumbra.err_ipc_browse"));
    }

    public void CheckRedrawEndpoints()
    {
        if (!redrawObject.HasAction)
            throw new InvalidOperationException(I18n.T("penumbra.err_ipc_redraw"));
    }

    public bool HasModLinkEndpoints =>
        modList.HasFunction && availableSettings.HasFunction && currentSettings.HasFunction &&
        setTemporarySettings.HasFunction && removeTemporarySettings.HasFunction;

    public bool HasRemoveAllTemporarySettings => removeAllTemporarySettings.HasFunction;

    public void CheckModLinkEndpoints()
    {
        if (!HasModLinkEndpoints)
            throw new InvalidOperationException(I18n.T("penumbra.err_ipc_modlink"));
    }

    public IReadOnlyDictionary<string, (string[] Options, int GroupType)>? GetAvailableSettings(string directory)
        => availableSettings.InvokeFunc(directory, string.Empty);

    public FullSetting? ReadFullSetting(Guid collection, string directory, bool ownOnly = false)
    {
        var (code, setting) = currentSettings.InvokeFunc(collection, directory, string.Empty, ownOnly);
        if (code != 0 || setting is not { } result) return null;
        return new FullSetting(result.Enabled, result.Priority, result.Options ?? [], result.Inherited);
    }

    public int TrySetTemporarySetting(Guid collection, string directory, bool enabled, int priority,
        IReadOnlyDictionary<string, IReadOnlyList<string>> settings, string source, int key)
        => setTemporarySettings.InvokeFunc(collection, directory, string.Empty, (false, enabled, priority, settings), source, key);

    public int TryRemoveTemporarySetting(Guid collection, string directory, int key)
        => removeTemporarySettings.InvokeFunc(collection, directory, string.Empty, key);

    public int TryRemoveAllTemporarySettings(Guid collection, int key)
        => removeAllTemporarySettings.InvokeFunc(collection, key);

    public void RedrawObject(int objectIndex) => redrawObject.InvokeAction(objectIndex, 0);

    public void SubscribeRedrawn(Action<nint, int> handler) => gameObjectRedrawn.Subscribe(handler);

    public void UnsubscribeRedrawn(Action<nint, int> handler) => gameObjectRedrawn.Unsubscribe(handler);

    public void SetPriority(Guid collection, string directory, int priority)
        => RequireSuccess("TrySetModPriority", setPriority.InvokeFunc(collection, directory, string.Empty, priority), allowUnchanged: true);

    public int? GetHighestEnabledPriority(Guid collection, string excludeDirectory)
    {
        int? highest = null;
        foreach (var modDirectoryName in GetModList().Keys)
        {
            if (string.Equals(modDirectoryName, excludeDirectory, StringComparison.OrdinalIgnoreCase))
                continue;
            var (code, setting) = currentSettings.InvokeFunc(collection, modDirectoryName, string.Empty, false);
            if (code == 0 && setting is { Enabled: true } enabledSetting)
                highest = highest is { } current ? Math.Max(current, enabledSetting.Priority) : enabledSetting.Priority;
        }
        return highest;
    }

    public bool GloballyEnabled => enabled.InvokeFunc();

    public string Root => modDirectory.InvokeFunc();

    public (bool ObjectValid, bool IndividualSet, (Guid Id, string Name) Collection) ForObject(int index)
        => objectCollection.InvokeFunc(index);

    public (Guid Id, string Name)? SpecialCollection(byte type) => specialCollection.InvokeFunc(type);

    public string Resolve(string path, int index) => resolve.InvokeFunc(path, index);

    public IReadOnlyDictionary<string, string> GetModList() => modList.InvokeFunc();

    public bool Registered(string directory)
        => GetModList().Keys.Contains(directory, StringComparer.OrdinalIgnoreCase);

    public void Load(string directory, bool registered)
    {
        if (registered)
            RequireSuccess("ReloadMod", reload.InvokeFunc(directory, string.Empty));
        else
            RequireSuccess("AddMod", add.InvokeFunc(directory));
        if (!Registered(directory))
            throw new InvalidOperationException(I18n.T("penumbra.err_load_mod", directory));
    }

    public void SetEnabled(Guid collection, string directory, bool value)
        => RequireSuccess("TrySetMod", setEnabled.InvokeFunc(collection, directory, string.Empty, value), allowUnchanged: true);

    public Setting? ReadSetting(Guid collection, string directory, bool ownOnly = false)
    {
        var (code, setting) = currentSettings.InvokeFunc(collection, directory, string.Empty, ownOnly);
        RequireSuccess("GetCurrentModSettings", code);
        return setting is { } result ? new Setting(result.Enabled, result.Priority) : null;
    }

    public void RestoreSetting(Guid collection, string directory, Setting? previous)
    {
        var current = ReadSetting(collection, directory, ownOnly: true);
        if (current == previous)
            return;
        if (previous is { } setting)
        {
            if (current is null)
                RequireSuccess("TryInheritMod", setInherited.InvokeFunc(collection, directory, string.Empty, false), allowUnchanged: true);
            SetEnabled(collection, directory, setting.Enabled);
            if (current?.Priority != setting.Priority)
                RequireSuccess("TrySetModPriority", setPriority.InvokeFunc(collection, directory, string.Empty, setting.Priority), allowUnchanged: true);
        }
        else
        {
            RequireSuccess("TryInheritMod", setInherited.InvokeFunc(collection, directory, string.Empty, true), allowUnchanged: true);
        }

        if (ReadSetting(collection, directory, ownOnly: true) != previous)
            throw new InvalidOperationException(I18n.T("penumbra.err_restore_settings"));
    }

    public void AssertNoTemporarySettings(Guid collection, string directory)
    {
        var (code, settings, source) = temporarySettings.InvokeFunc(collection, directory, string.Empty, 0);
        // A locked temporary setting returns TemporarySettingDisallowed (19), with its source.
        if (code == 19 || settings.HasValue)
            throw new InvalidOperationException(I18n.T("penumbra.err_temp_override", directory, source));
        RequireSuccess("QueryTemporaryModSettings", code);
    }

    public void AssertOtherCollectionsDisabled(Guid collection, string directory)
    {
        try
        {
            CheckCollections(collection, directory, ignoreTemporaryCollections: false);
        }
        catch (TargetInvocationException ex) when (ex.GetBaseException() is ArgumentOutOfRangeException { ParamName: "index" })
        {
            // Penumbra 1.7.2.4 can index past a temporary collection's mod list. The persistent
            // query still includes inherited and temporary settings on installed collections.
            CheckCollections(collection, directory, ignoreTemporaryCollections: true);
        }
    }

    private void CheckCollections(Guid collection, string directory, bool ignoreTemporaryCollections)
    {
        var (code, settings) = allSettings.InvokeFunc(directory, string.Empty, ignoreTemporaryCollections);
        RequireSuccess("GetSettingsInAllCollections", code);
        foreach (var pair in settings)
        {
            if (pair.Key != collection && pair.Value.Enabled)
                throw new InvalidOperationException(I18n.T("penumbra.err_other_collection", pair.Key));
        }
    }

    private static void RequireSuccess(string operation, int code, bool allowUnchanged = false)
    {
        // The V5 provider exposes the PenumbraApiEc value as a raw Int32.
        if (code != 0 && !(allowUnchanged && code == 1))
            throw new InvalidOperationException(I18n.T("penumbra.err_ipc_code", operation, code));
    }
}

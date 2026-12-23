using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;
using DJstudio.Core;

namespace DJstudio.Penumbra;

internal sealed record ModBrowseSnapshot(string Root, IReadOnlyList<ModBrowseItem> Mods);

internal sealed record ModBrowseItem(string Directory, string Name);

internal sealed class PenumbraBrowse : IDisposable
{
    private readonly PenumbraIpc ipc;
    private readonly IFramework framework;
    private readonly Action<string> openForMod;
    private readonly ICallGateSubscriber<string, object?> postEnabledDraw;
    private volatile bool disposed;

    public PenumbraBrowse(IDalamudPluginInterface pluginInterface, IFramework framework, Action<string> openForMod)
    {
        this.framework = framework;
        this.openForMod = openForMod;
        ipc = new PenumbraIpc(pluginInterface);
        postEnabledDraw = pluginInterface.GetIpcSubscriber<string, object?>("Penumbra.PostEnabledDraw");
        postEnabledDraw.Subscribe(DrawBrowseButton);
    }

    public Task<ModBrowseSnapshot> GetModsAsync(CancellationToken token) => framework.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        ipc.CheckBrowseEndpoints();
        var root = ipc.Root;
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new InvalidOperationException(I18n.T("penumbra.err_need_root"));

        var mods = ipc.GetModList()
            .Select(mod => new ModBrowseItem(mod.Key, mod.Value))
            .OrderBy(mod => mod.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(mod => mod.Directory, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new ModBrowseSnapshot(root, Array.AsReadOnly(mods));
    }, token);

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        postEnabledDraw.Unsubscribe(DrawBrowseButton);
    }

    private void DrawBrowseButton(string directory)
    {
        if (disposed || string.IsNullOrWhiteSpace(directory))
            return;

        if (ImGui.Button($"{I18n.T("penumbra.browse_btn")}##DJstudioPenumbraBrowse"))
            _ = framework.RunOnFrameworkThread(() => OpenRegisteredMod(directory));
    }

    private void OpenRegisteredMod(string directory)
    {
        if (disposed)
            return;

        try
        {
            if (!ipc.Registered(directory))
                return;
        }
        catch (IpcNotReadyError)
        {
            return;
        }

        openForMod(directory);
    }
}

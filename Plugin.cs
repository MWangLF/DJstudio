using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DJstudio.Audio;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using DJstudio.Game;
using DJstudio.Penumbra;
using DJstudio.UI;

namespace DJstudio;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/djstudio";
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly WindowSystem windows = new("DJstudio");
    private readonly StudioWindow window;
    private readonly PlaybackQueue playback;
    private readonly PenumbraBrowse browse;
    private readonly CancellationTokenSource lifetime = new();

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commands,
        IDataManager data,
        IFramework framework,
        IClientState clientState,
        IObjectTable objects,
        IUnlockState unlockState,
        ITargetManager targets,
        IPluginLog log,
        ITextureProvider textures)
    {
        this.pluginInterface = pluginInterface;
        this.commands = commands;
        var config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        var local = new LocalTrackSource();
        var sources = new TrackSources([local]);
        var audio = new LocalPlayback(sources, Path.Combine(pluginInterface.GetPluginConfigDirectory(), "preview"));
        playback = new PlaybackQueue(audio.OpenAsync);
        var publisher = new PenumbraPublisher(pluginInterface, framework, objects);
        var anchoredAction = new AnchoredAction(framework, clientState, objects, data, unlockState, targets);
        browse = new PenumbraBrowse(pluginInterface, framework, OpenPenumbraMod);
        window = new StudioWindow(config, () => pluginInterface.SavePluginConfig(config), local, playback,
            new ActionSoundCatalog(data), new ActionReplacement(data, sources, publisher), publisher, anchoredAction, log,
            new EmotePicker(new EmoteCatalog(data), textures, lifetime.Token), new ModPathPicker(browse, lifetime.Token), lifetime.Token);
        windows.AddWindow(window);

        commands.AddHandler(Command, new CommandInfo((_, _) => Open()) { HelpMessage = "打开 DJstudio。" });
        pluginInterface.UiBuilder.Draw += Draw;
        pluginInterface.UiBuilder.OpenMainUi += Open;
        pluginInterface.UiBuilder.OpenConfigUi += Open;
    }

    private void Open() => window.RequestOpen();
    private void OpenPenumbraMod(string directory) => window.OpenPenumbraMod(directory);

    private void Draw()
    {
        window.Poll();
        windows.Draw();
        window.DrawDialogs();
    }

    public void Dispose()
    {
        pluginInterface.UiBuilder.Draw -= Draw;
        pluginInterface.UiBuilder.OpenMainUi -= Open;
        pluginInterface.UiBuilder.OpenConfigUi -= Open;
        commands.RemoveHandler(Command);
        browse.Dispose();
        windows.RemoveAllWindows();
        window.Dispose();
        lifetime.Cancel();
        lifetime.Dispose();
        playback.Dispose();
    }
}

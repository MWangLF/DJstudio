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
    private readonly IFramework framework;
    private readonly CharacterMusic music;
    private readonly HonorificTitles titles;
    private readonly WindowSystem windows = new("DJstudio");
    private readonly StudioWindow window;
    private readonly PlaybackQueue playback;
    private readonly PulsarSender pulsar;
    private readonly MusicHttp musicHttp = new();
    private readonly TrackSources sources;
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
        this.framework = framework;
        var config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        var local = new LocalTrackSource();
        sources = new TrackSources([local]);
        _ = sources.Cache.ConfigureAsync(config.MusicCacheFolder, config.MusicCacheLimit);
        var audio = new LocalPlayback(sources, Path.Combine(pluginInterface.GetPluginConfigDirectory(), "preview"));
        playback = new PlaybackQueue(audio.OpenAsync);
        if (config.PlaybackOrder is { } order && Enum.IsDefined(order)) playback.SetOrder(order);
        pulsar = new PulsarSender(pluginInterface, clientState, playback);
        var publisher = new PenumbraPublisher(pluginInterface, framework, objects);
        var anchoredAction = new AnchoredAction(framework, clientState, objects, data, unlockState, targets);
        var actions = new ActionSoundCatalog(data);
        var previous = config.PublishedTrack;
        if (previous == null && config.PublishedSource is { Length: > 0 } path)
            previous = new Track(local.Id, path, Path.GetFileNameWithoutExtension(path), "");
        var replacement = new ActionReplacement(data, sources, publisher)
        {
            LastPublished = config.PublishedScd != null && previous != null
                ? new(config.PublishedScd, config.PublishedAudioIndex, previous) : null,
        };
        music = new CharacterMusic(clientState, objects, actions, publisher, replacement, log);
        titles = new HonorificTitles(pluginInterface, objects, log, config, music, playback, pulsar, sources);
        browse = new PenumbraBrowse(pluginInterface, framework, OpenPenumbraMod);
        window = new StudioWindow(config, () => pluginInterface.SavePluginConfig(config), local, sources, musicHttp, playback,
            actions, replacement, publisher, anchoredAction, music, titles, pulsar, log,
            new EmotePicker(new EmoteCatalog(data), textures, lifetime.Token), new ModPathPicker(browse, lifetime.Token),
            new AlbumCover(sources, textures, lifetime.Token), pluginInterface.UiBuilder, lifetime.Token);
        windows.AddWindow(window);
        windows.AddWindow(window.Mini);
        windows.AddWindow(window.Transition);
        windows.AddWindow(window.LyricEditor);
        windows.AddWindow(window.FloatingLyrics);

        commands.AddHandler(Command, new CommandInfo((_, args) => HandleCommand(args))
        {
            HelpMessage = "打开 DJstudio。可用参数：lyrics（开关悬浮歌词）、lock / unlock（锁定/解锁悬浮歌词）。",
        });
        framework.Update += music.Update;
        framework.Update += pulsar.Update;
        framework.Update += titles.Update;
        pluginInterface.UiBuilder.Draw += Draw;
        pluginInterface.UiBuilder.OpenMainUi += Open;
        pluginInterface.UiBuilder.OpenConfigUi += Open;
    }

    private void Open() => window.RequestOpen();

    private void HandleCommand(string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "lyrics" or "float" or "floating":
                window.ToggleFloatingLyrics();
                break;
            case "lock":
                window.SetFloatingLyricsLocked(true);
                break;
            case "unlock":
                window.SetFloatingLyricsLocked(false);
                break;
            default:
                Open();
                break;
        }
    }
    private void OpenPenumbraMod(string directory) => window.OpenPenumbraMod(directory);

    private void Draw()
    {
        window.Poll();
        windows.Draw();
        window.DrawDialogs();
    }

    public void Dispose()
    {
        framework.Update -= pulsar.Update;
        pulsar.Dispose();
        framework.Update -= titles.Update;
        titles.Dispose();
        framework.Update -= music.Update;
        music.Dispose();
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
        sources.Cache.Dispose();
        musicHttp.Dispose();
    }
}

using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DJstudio.Audio;
using DJstudio.Core;
using DJstudio.Core.Audio;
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
    private readonly IClientState clientState;
    private readonly CharacterMusic music;
    private readonly HonorificTitles titles;
    private readonly WindowSystem windows = new("DJstudio");
    private readonly StudioWindow window;
    private readonly PlaybackQueue playback;
    private readonly PulsarSender pulsar;
    private readonly MusicHttp musicHttp = new();
    private readonly TrackSources sources;
    private readonly ScdCache scdCache = new();
    private readonly PenumbraBrowse browse;
    private readonly PenumbraModLinker modLinker;
    private readonly CancellationTokenSource lifetime = new();
    private volatile bool disposed;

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
        this.clientState = clientState;
        var config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (config.Version < 2)
        {
            config.ScdLoop = true;
            config.Version = 2;
            pluginInterface.SavePluginConfig(config);
        }
        I18n.Initialize(config.Language, clientState.ClientLanguage.ToString(), (int)clientState.ClientLanguage, pluginInterface.UiLanguage);
        var local = new LocalTrackSource();
        sources = new TrackSources([local]);
        _ = sources.Cache.ConfigureAsync(config.MusicCacheFolder, config.MusicCacheLimit);
        _ = scdCache.ConfigureAsync(config.MusicCacheFolder, config.ScdCacheLimit);
        var audio = new LocalPlayback(sources, Path.Combine(pluginInterface.GetPluginConfigDirectory(), "preview"));
        playback = new PlaybackQueue(audio.OpenAsync);
        playback.SetScdLoop(config.ScdLoop);
        if (config.PlaybackOrder is { } order && Enum.IsDefined(order)) playback.SetOrder(order);
        var publisher = new PenumbraPublisher(pluginInterface, framework, objects);
        modLinker = new PenumbraModLinker(pluginInterface, framework, log);
        var anchoredAction = new AnchoredAction(framework, clientState, objects, data, unlockState, targets);
        var actions = new ActionSoundCatalog(data);
        pulsar = new PulsarSender(pluginInterface, clientState, objects, actions, playback);
        var previous = config.PublishedTrack;
        if (previous == null && config.PublishedSource is { Length: > 0 } path)
            previous = new Track(local.Id, path, Path.GetFileNameWithoutExtension(path), "");
        var replacement = new ActionReplacement(data, sources, publisher, scdCache)
        {
            LastPublished = config.PublishedScd != null && previous != null
                ? new(config.PublishedScd, config.PublishedAudioIndex, previous) : null,
        };
        music = new CharacterMusic(clientState, objects, actions, publisher, replacement, log);
        titles = new HonorificTitles(pluginInterface, objects, log, config, music, playback, pulsar, sources);
        browse = new PenumbraBrowse(pluginInterface, framework, OpenPenumbraMod);
        window = new StudioWindow(config, () => pluginInterface.SavePluginConfig(config), local, sources, scdCache, musicHttp, playback,
            actions, replacement, publisher, modLinker, anchoredAction, music, titles, pulsar, log,
            new EmotePicker(new EmoteCatalog(data), textures, lifetime.Token), new ModPathPicker(browse, lifetime.Token),
            new ModAssociationPicker(browse, modLinker, lifetime.Token),
            new AlbumCover(sources, textures, lifetime.Token), pluginInterface.UiBuilder, lifetime.Token);
        windows.AddWindow(window);
        windows.AddWindow(window.Mini);
        windows.AddWindow(window.Transition);
        windows.AddWindow(window.LyricEditor);
        windows.AddWindow(window.FloatingLyrics);

        RegisterCommand();
        I18n.LanguageChanged += OnI18nLanguageChanged;
        pluginInterface.LanguageChanged += OnDalamudLanguageChanged;
        framework.Update += music.Update;
        framework.Update += pulsar.Update;
        framework.Update += titles.Update;
        pluginInterface.UiBuilder.Draw += Draw;
        pluginInterface.UiBuilder.OpenMainUi += Open;
        pluginInterface.UiBuilder.OpenConfigUi += Open;
    }

    private void RegisterCommand() => commands.AddHandler(Command, new CommandInfo((_, args) => HandleCommand(args))
    {
        HelpMessage = I18n.T("plugin.command_help"),
    });

    private void OnI18nLanguageChanged()
    {
        if (disposed) return;
        _ = framework.RunOnFrameworkThread(() =>
        {
            if (disposed) return;
            commands.RemoveHandler(Command);
            RegisterCommand();
        });
    }

    private void OnDalamudLanguageChanged(string langCode) =>
        I18n.UpdateGameLanguage(clientState.ClientLanguage.ToString(), (int)clientState.ClientLanguage, langCode);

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
        disposed = true;
        I18n.LanguageChanged -= OnI18nLanguageChanged;
        pluginInterface.LanguageChanged -= OnDalamudLanguageChanged;
        pluginInterface.UiBuilder.Draw -= Draw;
        pluginInterface.UiBuilder.OpenMainUi -= Open;
        pluginInterface.UiBuilder.OpenConfigUi -= Open;
        commands.RemoveHandler(Command);
        framework.Update -= pulsar.Update;
        pulsar.Dispose();
        framework.Update -= titles.Update;
        titles.Dispose();
        framework.Update -= music.Update;
        music.Dispose();
        lifetime.Cancel();
        playback.Dispose();
        windows.RemoveAllWindows();
        window.Dispose();
        browse.Dispose();
        modLinker.Dispose();
        lifetime.Dispose();
        scdCache.Dispose();
        sources.Cache.Dispose();
        musicHttp.Dispose();
    }
}

using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using DJstudio.Core;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;

namespace DJstudio.Game;

// Lightless consumes the change notification directly. Do not register Pulsar's functions or
// lifecycle events: the real plugin may also be loaded on a DJ's machine for listening.
internal sealed class PulsarSender : IDisposable
{
    private readonly IClientState client;
    private readonly PlaybackQueue queue;
    private readonly PulsarBroadcast broadcast;
    private readonly ICallGateProvider<BroadcastData?, object?> changed;
    private readonly ICallGateSubscriber<BroadcastData?> original;
    private readonly ICallGateSubscriber<List<nint>> lightless;
    private BeefwebClient? beefweb;
    private long nextProbe, nextUpdate;
    private bool conflict, running;
    private string? commandError;
    private Task? command;
    private CancellationTokenSource? control;
    private string statusKey = "sender.off";
    private string? dynamicStatus;
    public bool Ready => lightless.HasFunction && changed.SubscriptionCount > 0;
    public string Status => dynamicStatus ?? I18n.T(statusKey);
    public BeefwebSnapshot? External => beefweb?.Current;
    public string? CommandError => commandError;
    public bool Busy => command is { IsCompleted: false };

    public PulsarSender(IDalamudPluginInterface pi, IClientState client, PlaybackQueue queue)
    {
        this.client = client;
        this.queue = queue;
        changed = pi.GetIpcProvider<BroadcastData?, object?>("Pulsar.OnPlayerDataChanged");
        original = pi.GetIpcSubscriber<BroadcastData?>("Pulsar.GetPlayerData");
        lightless = pi.GetIpcSubscriber<List<nint>>("LightlessSync.GetHandledAddresses");
        broadcast = new(Path.Combine(pi.GetPluginConfigDirectory(), "broadcast"), data => changed.SendMessage(data));
    }

    public void Begin(Configuration config, string password)
    {
        End();
        if (config.PulsarBeefweb)
        {
            beefweb = new(config.BeefwebPort, config.BeefwebUser, password, config.BeefwebSse);
            control = new();
        }
        queue.UsePlayer(true, beefweb != null);
        running = true;
        nextProbe = nextUpdate = 0;
        dynamicStatus = null;
        statusKey = "sender.checking";
    }

    public void End()
    {
        running = false;
        broadcast.Clear(!conflict);
        if (control != null)
        {
            control.Cancel();
            control.Dispose();
            control = null;
        }
        beefweb?.Dispose();
        beefweb = null;
        command = null;
        commandError = null;
        dynamicStatus = null;
        statusKey = "sender.off";
    }

    public void Control(string action, long epoch, double? seconds = null)
    {
        if (beefweb is not { } player || control == null || Busy) return;
        var token = control.Token;
        commandError = null;
        command = Task.Run(async () =>
        {
            try
            {
                if (seconds.HasValue) await player.SeekAsync(seconds.Value, epoch, token).ConfigureAwait(false);
                else await player.ControlAsync(action, epoch, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested) { commandError = ex.Message; }
            catch (Exception) { }
        });
    }

    public void Resend() => broadcast.Resend();

    public void Update(IFramework framework)
    {
        if (!running) return;
        var now = Environment.TickCount64;
        if (now < nextUpdate) return;
        nextUpdate = now + 75;
        try
        {
            if (!client.IsLoggedIn)
            {
                End();
                queue.UsePlayer(false);
                return;
            }
            if (!Ready)
            {
                broadcast.Clear();
                dynamicStatus = null;
                statusKey = "sender.waiting_ll";
                return;
            }
            if (now >= nextProbe)
            {
                nextProbe = now + 1500;
                conflict = original.HasFunction && original.InvokeFunc() != null;
            }
            if (conflict)
            {
                broadcast.Clear(false);
                dynamicStatus = null;
                statusKey = "sender.pulsar_conflict";
                return;
            }
            var external = External;
            BroadcastFrame? frame = null;
            if (external is { Path: { } file })
            {
                var name = string.IsNullOrWhiteSpace(external.Artist) ? external.Title : $"{external.Artist} - {external.Title}";
                frame = new(file, name, external.Playing, external.Position, external.Duration, external.Epoch);
            }
            else if (external == null && queue.LocalPosition() is { WavePath: { } wav, Seconds: double pos, Duration: double total } local)
                frame = new(wav, local.Track.Title, local.Playing, pos, total, local.Epoch);
            broadcast.Update(frame);
            dynamicStatus = frame == null && external != null ? external.Status : broadcast.Status;
        }
        catch (Exception)
        {
            conflict = true;
            broadcast.Clear(false);
            dynamicStatus = null;
            statusKey = "sender.unavail";
        }
    }

    public void Dispose() => End();
}

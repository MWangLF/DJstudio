using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using DJstudio.Core;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace DJstudio.Game;

// Lightless consumes the change notification directly. Do not register Pulsar's functions or
// lifecycle events: the real plugin may also be loaded on a DJ's machine for listening.
internal sealed class PulsarSender : IDisposable
{
    private sealed record BoundActionConfig(bool Enabled, int ActionId, bool IsEmote, ushort[] TimelineIds);

    private sealed class TransitionScope(PulsarSender owner) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            Interlocked.Exchange(ref owner.actionTransitionGraceUntil, Environment.TickCount64 + TriggerGraceMs);
            Interlocked.Decrement(ref owner.actionTransitionDepth);
        }
    }

    private const long ActionStopGraceMs = 350;
    private const long TriggerGraceMs = 1500;
    private readonly IClientState client;
    private readonly IObjectTable objects;
    private readonly ActionSoundCatalog actions;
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
    private volatile BoundActionConfig boundAction = new(false, 0, true, []);
    private int actionTransitionDepth;
    private long actionTransitionGraceUntil;
    private bool wasPerformingAction;
    private bool pausedByAction;
    private long actionInactiveSince;
    public bool Ready => lightless.HasFunction && changed.SubscriptionCount > 0;
    public string Status => dynamicStatus ?? I18n.T(statusKey);
    public BeefwebSnapshot? External => beefweb?.Current;
    public string? CommandError => commandError;
    public bool Busy => command is { IsCompleted: false };

    public PulsarSender(IDalamudPluginInterface pi, IClientState client, IObjectTable objects, ActionSoundCatalog actions, PlaybackQueue queue)
    {
        this.client = client;
        this.objects = objects;
        this.actions = actions;
        this.queue = queue;
        changed = pi.GetIpcProvider<BroadcastData?, object?>("Pulsar.OnPlayerDataChanged");
        original = pi.GetIpcSubscriber<BroadcastData?>("Pulsar.GetPlayerData");
        lightless = pi.GetIpcSubscriber<List<nint>>("LightlessSync.GetHandledAddresses");
        broadcast = new(Path.Combine(pi.GetPluginConfigDirectory(), "broadcast"), data => changed.SendMessage(data));
    }

    public void SetBoundAction(bool enabled, int actionId, bool isEmote)
    {
        var cur = boundAction;
        if (cur.Enabled == enabled && cur.ActionId == actionId && cur.IsEmote == isEmote)
            return;
        var timelines = enabled && actionId > 0 ? actions.FindTimelineIds((uint)actionId, isEmote) : [];
        boundAction = new(enabled, actionId, isEmote, timelines);
        actionInactiveSince = 0;
        if (!enabled)
        {
            var resume = pausedByAction;
            pausedByAction = false;
            wasPerformingAction = false;
            if (resume && running)
            {
                if (External is { Playing: false, Duration: > 0 } ext && !Busy) Control("play", ext.Epoch);
                else if (External == null) queue.SetPaused(false);
            }
        }
    }

    public IDisposable BeginActionTransition()
    {
        Interlocked.Increment(ref actionTransitionDepth);
        return new TransitionScope(this);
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
        wasPerformingAction = false;
        pausedByAction = false;
        actionInactiveSince = 0;
        nextProbe = nextUpdate = 0;
        dynamicStatus = null;
        statusKey = "sender.checking";
    }

    public void End()
    {
        running = false;
        wasPerformingAction = false;
        pausedByAction = false;
        actionInactiveSince = 0;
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
            var actionStatusOverride = EnforceBoundAction(now, external);
            BroadcastFrame? frame = null;
            if (external is { Path: { } file })
            {
                var name = string.IsNullOrWhiteSpace(external.Artist) ? external.Title : $"{external.Artist} - {external.Title}";
                frame = new(file, name, external.Playing, external.Position, external.Duration, external.Epoch);
            }
            else if (external == null && queue.LocalPosition() is { WavePath: { } wav, Seconds: double pos, Duration: double total } local)
                frame = new(wav, local.Track.Title, local.Playing, pos, total, local.Epoch);
            broadcast.Update(frame);
            dynamicStatus = actionStatusOverride ?? (frame == null && external != null ? external.Status : broadcast.Status);
        }
        catch (Exception)
        {
            conflict = true;
            broadcast.Clear(false);
            dynamicStatus = null;
            statusKey = "sender.unavail";
        }
    }

    private string? EnforceBoundAction(long now, BeefwebSnapshot? external)
    {
        var bind = boundAction;
        if (!bind.Enabled) return null;
        if (bind.ActionId <= 0)
            return I18n.T("sender.action_unbound");

        var inTransition = Volatile.Read(ref actionTransitionDepth) > 0 || now < Interlocked.Read(ref actionTransitionGraceUntil);
        var performing = IsPerformingBoundAction(bind.ActionId, bind.IsEmote, bind.TimelineIds);
        if (performing || inTransition)
            actionInactiveSince = 0;
        else if (actionInactiveSince == 0)
            actionInactiveSince = now;

        var active = performing || inTransition || (actionInactiveSince != 0 && now - actionInactiveSince < ActionStopGraceMs);
        var startedNow = performing && !wasPerformingAction;
        wasPerformingAction = performing;

        if (!active)
        {
            if (external != null)
            {
                if (external.Playing && !Busy)
                {
                    Control("pause", external.Epoch);
                    pausedByAction = true;
                }
            }
            else if (queue.LocalPosition() is { Playing: true } local)
            {
                queue.SetPaused(true, local.Id);
                pausedByAction = true;
            }
            return I18n.T("sender.waiting_action");
        }

        if (startedNow && Volatile.Read(ref actionTransitionDepth) == 0)
        {
            if (external != null)
            {
                if (!external.Playing && external.Duration > 0 && !Busy)
                    Control("play", external.Epoch);
                pausedByAction = false;
            }
            else
            {
                var snap = queue.Snapshot();
                if (snap.State == PlaybackState.Paused)
                    queue.SetPaused(false, snap.RunId);
                else if (snap.Current == null && snap.HasNext)
                    queue.Next();
                pausedByAction = false;
            }
        }
        return null;
    }

    private unsafe bool IsPerformingBoundAction(int targetActionId, bool isEmote, ushort[] timelineIds)
    {
        if (targetActionId <= 0 || !client.IsLoggedIn || objects.LocalPlayer is not { } player || player.Address == 0)
            return false;
        var character = (Character*)player.Address;
        if (isEmote && character->EmoteController.EmoteId == targetActionId)
            return true;
        if (timelineIds.Length > 0)
        {
            var active = character->Timeline.TimelineSequencer.TimelineIds;
            for (var i = 0; i < active.Length; i++)
            {
                var id = active[i];
                if (id != 0 && Array.IndexOf(timelineIds, id) >= 0)
                    return true;
            }
        }
        return false;
    }

    public void Dispose() => End();
}

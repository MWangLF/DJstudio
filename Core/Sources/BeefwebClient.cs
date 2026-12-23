using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

[assembly: InternalsVisibleTo("DJstudio.SmokeTests")]

namespace DJstudio.Core.Sources;

public sealed record BeefwebSnapshot(string? Path, string Title, string Artist, bool Playing,
    double Position, double Duration, long Epoch, string Status);

public sealed class BeefwebClient : IDisposable
{
    private const string Columns = "%25path%25,%25artist%25,%25title%25";
    private const int ResponseLimit = 64 * 1024;
    private readonly HttpClient http;
    private readonly TimeProvider clock;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken shutdown;
    private readonly SemaphoreSlim refresh = new(0, 1);
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly object sync = new();
    private bool disposed;
    private Sample latest = EmptyKey(0, "beefweb.connecting");

    private sealed record Sample(BeefwebSnapshot Snapshot, BeefwebTrack? Track, bool Connected, long Timestamp, string? StatusKey = null);
    private sealed class RequestError(string message) : InvalidOperationException(message);

    public BeefwebClient(int port = 8880, string username = "", string password = "", bool useSse = true)
        : this(port, username, password, useSse, null, TimeProvider.System) { }

    internal BeefwebClient(int port, string username, string password, bool useSse, HttpMessageHandler? handler, TimeProvider clock)
    {
        if (port == 0) port = 8880;
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        this.clock = clock;
        shutdown = lifetime.Token;
        http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            MaxResponseHeadersLength = 32, MaxResponseDrainSize = 0,
            ConnectTimeout = TimeSpan.FromSeconds(2),
        })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/api/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        if (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
        _ = Task.Run(PollAsync);
        if (useSse) _ = Task.Run(ListenAsync);
    }

    public BeefwebSnapshot Current
    {
        get
        {
            lock (sync)
            {
                var value = latest.Snapshot;
                if (latest.StatusKey is { } key) value = value with { Status = I18n.T(key) };
                if (!value.Playing) return value;
                return value with { Position = PositionAt(latest, clock.GetTimestamp()) };
            }
        }
    }

    private double PositionAt(Sample sample, long now)
    {
        var value = sample.Snapshot;
        if (!value.Playing) return value.Position;
        var seconds = value.Position + clock.GetElapsedTime(sample.Timestamp, now).TotalSeconds;
        return value.Duration > 0 ? Math.Min(seconds, value.Duration) : seconds;
    }

    private static Sample Empty(long epoch, string status) =>
        new(new(null, "", "", false, 0, 0, epoch, status), null, false, 0);

    private static Sample EmptyKey(long epoch, string statusKey) =>
        new(new(null, "", "", false, 0, 0, epoch, I18n.T(statusKey)), null, false, 0, statusKey);

    private void Disconnect(string status)
    {
        lock (sync)
        {
            if (!disposed) latest = Empty(latest.Snapshot.Epoch + (latest.Connected ? 1 : 0), status);
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            latest = EmptyKey(latest.Snapshot.Epoch + 1, "beefweb.closed");
        }
        lifetime.Cancel();
        http.Dispose();
        lifetime.Dispose();
    }

    private async Task PollAsync()
    {
        try
        {
            while (true)
            {
                await serial.WaitAsync(shutdown).ConfigureAwait(false);
                try { await ReadAsync(shutdown).ConfigureAwait(false); }
                catch (RequestError ex) { Disconnect(ex.Message); }
                finally { serial.Release(); }
                // Coalesce bursts of events and keep polling even if the stream silently stalls.
                await Task.Delay(75, shutdown).ConfigureAwait(false);
                await refresh.WaitAsync(925, shutdown).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (disposed) { }
    }

    private async Task ListenAsync()
    {
        var buffer = new byte[4096];
        var prefix = new byte[5];
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "query/updates?player=true&trcolumns=" + Columns);
                request.Headers.Accept.Add(new("text/event-stream"));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                timeout.CancelAfter(5000);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                // Events invalidate the cached sample. Only serialized GETs publish state, so a
                // delayed event (or a partial query update) cannot undo a verified command.
                int frameBytes = 0, lineBytes = 0;
                bool data = false;
                while (true)
                {
                    timeout.CancelAfter(30000);
                    var count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    foreach (var b in buffer.AsSpan(0, count))
                    {
                        if (++frameBytes > ResponseLimit) throw new InvalidDataException();
                        if (b == '\r') continue;
                        if (b == '\n')
                        {
                            if (lineBytes == 0)
                            {
                                if (data && refresh.CurrentCount == 0) refresh.Release();
                                data = false;
                                frameBytes = 0;
                            }
                            lineBytes = 0;
                        }
                        else if (lineBytes < prefix.Length)
                        {
                            prefix[lineBytes++] = b;
                            if (lineBytes == prefix.Length && prefix.AsSpan().SequenceEqual("data:"u8)) data = true;
                        }
                    }
                }
            }
            catch (Exception) { /* Polling remains authoritative when SSE is unavailable. */ }
            try { await Task.Delay(2000, shutdown).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private readonly record struct Seek(long Epoch, double Target, long SentAt);

    private bool Reached(Seek seek, BeefwebSnapshot value, long now)
    {
        var elapsed = value.Playing ? clock.GetElapsedTime(seek.SentAt, now).TotalSeconds : 0;
        return value.Position >= seek.Target - 0.05 && value.Position <= seek.Target + elapsed + 0.05;
    }

    private async Task<Sample> ReadAsync(CancellationToken token, Seek? seek = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "player?columns=" + Columns);
        var bytes = await SendAsync(request, token).ConfigureAwait(false);
        var now = clock.GetTimestamp();
        BeefwebTrack? track;
        BeefwebSnapshot value;
        try { (track, value) = BeefwebTrack.Parse(bytes); }
        catch (Exception) { throw new RequestError(I18n.T("beefweb.bad_state")); }
        lock (sync)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            var old = latest.Snapshot;
            // Publish the new position and epoch together, even for seeks smaller than playback jitter.
            var changed = !latest.Connected || latest.Track != track || old.Path != value.Path || old.Playing != value.Playing ||
                Math.Abs(value.Position - PositionAt(latest, now)) > (old.Playing ? 0.65 : 0.01) ||
                (seek is { } pending && old.Epoch == pending.Epoch && Reached(pending, value, now));
            value = value with { Epoch = old.Epoch + (changed ? 1 : 0) };
            return latest = new(value, track, true, now);
        }
    }

    private async Task<byte[]> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(3000);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                throw new RequestError(code is 401 or 403 ? I18n.T("beefweb.auth_err", code) :
                    I18n.T("beefweb.http_err", code));
            }
            if (request.Method == HttpMethod.Post) return [];
            await response.Content.LoadIntoBufferAsync(ResponseLimit, timeout.Token).ConfigureAwait(false);
            return await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (RequestError) { throw; }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            throw new RequestError(ex switch
            {
                OperationCanceledException => I18n.T("beefweb.timeout"),
                HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } => I18n.T("beefweb.too_large"),
                _ => I18n.T("beefweb.unreachable"),
            });
        }
    }

    public Task SeekAsync(double seconds, long expectedEpoch, CancellationToken token)
    {
        if (!double.IsFinite(seconds) || seconds < 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        return CommandAsync("seek", seconds, expectedEpoch, token);
    }

    public Task ControlAsync(string action, long expectedEpoch, CancellationToken token)
    {
        if (action is not ("pause" or "play" or "next" or "stop"))
            throw new ArgumentException(I18n.T("beefweb.bad_action"), nameof(action));
        return CommandAsync(action, 0, expectedEpoch, token);
    }

    private async Task CommandAsync(string action, double seconds, long expectedEpoch, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown);
        var ct = linked.Token;
        try
        {
            await serial.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Check on both sides of a fresh sample: the player may have changed between polls.
                CheckEpoch(Current.Epoch);
                var before = await ReadAsync(ct).ConfigureAwait(false);
                CheckEpoch(before.Snapshot.Epoch);
                if (action == "seek" && (before.Track == null || before.Snapshot.Duration <= 0 || seconds > before.Snapshot.Duration))
                    throw new InvalidOperationException(I18n.T("beefweb.cant_seek"));
                using var request = new HttpRequestMessage(HttpMethod.Post, action == "seek" ? "player" : "player/" + action);
                Seek? seek = null;
                if (action == "seek")
                {
                    request.Content = new StringContent(JsonSerializer.Serialize(new { position = seconds }), Encoding.UTF8, "application/json");
                    seek = new(expectedEpoch, seconds, clock.GetTimestamp());
                }
                await SendAsync(request, ct).ConfigureAwait(false);
                // foobar2000 can acknowledge before the new state is visible. Never retry a POST.
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    if (attempt > 0) await Task.Delay(100, ct).ConfigureAwait(false);
                    var after = await ReadAsync(ct, seek).ConfigureAwait(false);
                    var same = before.Track == after.Track;
                    var ok = action switch
                    {
                        "pause" => same && after.Track != null && !after.Snapshot.Playing,
                        "play" => (before.Track == null || same) && after.Snapshot.Playing,
                        "next" => !same && after.Track != null,
                        "stop" => after.Track == null,
                        _ => seek is { } pending && same && after.Snapshot.Playing == before.Snapshot.Playing &&
                            Reached(pending, after.Snapshot, after.Timestamp),
                    };
                    if (ok) return;
                }
                throw new InvalidOperationException(I18n.T("beefweb.state_mismatch", action));
            }
            catch (RequestError ex) { Disconnect(ex.Message); throw; }
            finally { serial.Release(); }
        }
        catch (OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            throw new ObjectDisposedException(nameof(BeefwebClient));
        }

        void CheckEpoch(long epoch)
        {
            if (epoch != expectedEpoch) throw new InvalidOperationException(I18n.T("beefweb.epoch_changed"));
        }
    }
}

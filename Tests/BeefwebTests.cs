using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using DJstudio.Core.Sources;

public static class BeefwebTests
{
    private const string Columns = "%25path%25,%25artist%25,%25title%25";
    private const string Secret = "never-include-this";
    private const string Stopped = """{"player":{"playbackState":"stopped"}}""";

    public static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("DJstudio-Beefweb-");
        try
        {
            var path = Path.Combine(directory.FullName, "本机音乐 #1.WAV");
            File.WriteAllBytes(path, Convert.FromHexString("524946462600000057415645666D74201000000001000100401F0000803E00000200100064617461020000000000"));
            CheckFiles(path);
            await Commands(path);
            await EventsAndPolling(path);
            await Failures(path);
            Console.WriteLine("PASS: Beefweb local files, timing, epochs, controls, event stream, polling, reconnect and cancellation");
        }
        finally { directory.Delete(true); }
    }

    private static string State(string path, double position = 12, string playbackState = "playing", int index = 0,
        string artist = "测试歌手", string title = "曲目") => JsonSerializer.Serialize(new
    {
        player = new { playbackState, activeItem = new { position, duration = 120, playlistId = "p1", index, columns = new[] { path, artist, title } } },
    });

    private static void CheckFiles(string path)
    {
        BeefwebSnapshot Parse(string source) => BeefwebTrack.Parse(Encoding.UTF8.GetBytes(State(source, artist: "?", title: "?"))).Item2;
        Require(Parse(path) is { Artist: "", Title: "本机音乐 #1" }, "missing metadata");
        File.WriteAllText(path + ".mp3", "ID3 but no audio");
        File.WriteAllBytes(path + ".wav", []);
        File.Copy(path, path + ".ogg");
        File.Copy(path, path + ".txt");
        foreach (var invalid in new[]
        {
            "", "?", "song.wav", "C:song.wav", "http://localhost/song.wav", new Uri(path).AbsoluteUri,
            "unpack://archive|song.wav", "cdda://track.wav", "resource://music/song.wav", @"\\server\share\song.wav",
            @"\\.\pipe\song.wav", @"\\?\" + path, path + ":track.wav", path + "|1.wav", path + ".missing.wav",
            path + ".mp3", path + ".wav", path + ".ogg", path + ".txt", Path.Join(Path.GetDirectoryName(path), ".", Path.GetFileName(path)),
        }) Require(Parse(invalid).Path == null, "invalid file accepted");
        var url = "https://invalid.example/?key=" + Secret;
        var remote = BeefwebTrack.Parse(Encoding.UTF8.GetBytes(State(url, artist: url, title: url))).Item2;
        Require(remote.Path == null && !remote.ToString().Contains(Secret), "stream URL leaked");
    }

    private static async Task Commands(string path)
    {
        var clock = new ManualClock();
        var fake = new Fake(State(path));
        using var client = new BeefwebClient(0, "用户", Secret, false, fake, clock);
        await Until(() => client.Current.Path == path);
        var first = client.Current;
        Require(first is { Title: "曲目", Artist: "测试歌手", Playing: true, Duration: 120, Position: 12 }, "initial sample");
        Require(fake.Requests.TryPeek(out var get) && get == $"GET http://127.0.0.1:8880/api/player?columns={Columns}", "GET endpoint");
        Require(fake.Authorization == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("用户:" + Secret)), "basic auth");
        clock.Advance(1.25);
        fake.Body = State(path, 13.25);
        Require(client.Current.Position == 13.25 && client.Current.Epoch == first.Epoch, "extrapolated progress");
        fake.OnPost = (uri, _) => fake.Body = uri switch
        {
            "/api/player/pause" => State(path, 13.25, "paused"),
            "/api/player/play" => State(path, 13.25),
            "/api/player/next" => State(path, 0, index: 1),
            "/api/player/stop" => Stopped,
            _ => throw new Exception("unknown command"),
        };
        await client.ControlAsync("pause", first.Epoch, default);
        var paused = client.Current;
        clock.Advance(10);
        Require(!paused.Playing && paused.Position == client.Current.Position && paused.Epoch > first.Epoch, "pause");
        await Reject(() => client.ControlAsync("play", first.Epoch, default), "已变化");
        await Reject(() => client.ControlAsync("../other", paused.Epoch, default), "仅支持");
        await Reject(() => client.SeekAsync(double.NaN, paused.Epoch, default), "seconds");
        await Reject(() => client.SeekAsync(121, paused.Epoch, default), "时长");
        Require(fake.Posts == 1, "stale or invalid command was sent");
        await client.ControlAsync("play", paused.Epoch, default);
        var resumed = client.Current;
        Require(resumed.Playing && resumed.Epoch > paused.Epoch, "resume");
        await client.ControlAsync("next", resumed.Epoch, default);
        var next = client.Current;
        Require(next.Epoch > resumed.Epoch && next.Position == 0, "next with identical path");
        fake.OnPost = (uri, body) =>
        {
            using var json = JsonDocument.Parse(body);
            Require(uri == "/api/player" && json.RootElement.GetProperty("position").GetDouble() == 53.125, "seek payload");
            fake.Body = State(path, 53.125, index: 1);
        };
        await client.SeekAsync(53.125, next.Epoch, default);
        var jumped = client.Current;
        Require(jumped.Epoch > next.Epoch && jumped.Position == 53.125, "seek readback");
        fake.OnPost = null;
        await Reject(() => client.SeekAsync(5, jumped.Epoch, default), "回读");
        await Reject(() => client.ControlAsync("next", jumped.Epoch, default), "回读");
        Require(fake.Posts == 6, "POST was retried");
        fake.Body = State(path, 119, index: 1);
        await Reject(() => client.ControlAsync("pause", jumped.Epoch, default), "已变化");
        Require(fake.Posts == 6 && client.Current.Epoch > jumped.Epoch, "external jump before command");
        var prior = client.Current.Epoch;
        fake.OnPost = (_, _) => fake.Body = State(path, 119.2, index: 1);
        fake.BlockPost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var shortSeek = client.SeekAsync(119.2, prior, default);
        await fake.BlockPost.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var queued = client.ControlAsync("next", prior, default);
        fake.ReleasePost.SetResult();
        await shortSeek;
        await Reject(() => queued, "已变化");
        Require(client.Current.Epoch == prior + 1 && fake.Posts == 7, "short seek invalidates queued command");
        clock.Advance(3);
        Require(client.Current.Position == 120, "duration cap");
        fake.Body = State(path, 120, index: 1);
        fake.OnPost = (uri, _) => { if (uri == "/api/player/stop") fake.Body = Stopped; };
        var end = client.Current.Epoch;
        await client.ControlAsync("stop", end, default);
        Require(client.Current is { Path: null, Title: "", Artist: "", Playing: false, Duration: 0, Position: 0 } &&
            client.Current.Epoch > end && fake.Streams == 0, "stop clears state");
    }

    private static async Task EventsAndPolling(string path)
    {
        var fake = new Fake(State(path));
        using var client = new BeefwebClient(18080, "", "", true, fake, new ManualClock());
        await Until(() => client.Current.Playing && fake.Streams == 1);
        Require(fake.Authorization == null && fake.Requests.Contains($"GET http://127.0.0.1:18080/api/query/updates?player=true&trcolumns={Columns}"), "SSE endpoint");
        var first = client.Current.Epoch;
        fake.Body = State(path, 12, "paused");
        await fake.Events.Writer.WriteAsync(": heartbeat\r\n\r\nda"u8.ToArray());
        await fake.Events.Writer.WriteAsync("ta: {}\r\n\r\n"u8.ToArray());
        await Until(() => !client.Current.Playing, 850);
        Require(client.Current.Epoch > first && client.Current.Path == path, "event refresh");
        var paused = client.Current.Epoch;
        fake.Body = State(path, 12, "paused", index: 1);
        await Until(() => client.Current.Epoch > paused);
        Require(client.Current.Path == path, "polling continues with a quiet stream");
        await fake.Events.Writer.WriteAsync(new byte[70000]);
        await Until(() => fake.Streams >= 2, 4000);
        client.Dispose();
        await fake.Events.Writer.CompleteAsync();
        Require(client.Current.Path == null, "dispose clears state");
    }

    private static async Task Failures(string path)
    {
        var fake = new Fake(State(path));
        using var client = new BeefwebClient(8880, "", "", false, fake, new ManualClock());
        await Until(() => client.Current.Playing);
        var epoch = client.Current.Epoch;
        fake.Error = HttpStatusCode.Unauthorized;
        await Until(() => client.Current.Status.Contains("401"));
        Require(client.Current is { Path: null, Playing: false, Position: 0 } && client.Current.Epoch > epoch &&
            !client.Current.Status.Contains(Secret), "disconnect clears metadata");
        fake.Error = null;
        await Until(() => client.Current.Playing);
        Require(client.Current.Epoch > epoch, "reconnected");
        fake.Error = HttpStatusCode.Redirect;
        await Reject(() => client.ControlAsync("pause", client.Current.Epoch, default), "302");
        fake.Error = null;
        fake.Body = new string(' ', 70000) + State(path);
        await Reject(() => client.ControlAsync("play", client.Current.Epoch, default), "限制");
        fake.Body = "{\"player\":\"" + Secret + "\"}";
        await Reject(() => client.ControlAsync("play", client.Current.Epoch, default), "无效");
        fake.Body = State(path);
        await Until(() => client.Current.Playing);
        Require(fake.Posts == 0, "preflight failure still sent command");
        using var cancelled = new CancellationTokenSource();
        fake.BlockPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = client.ControlAsync("pause", client.Current.Epoch, cancelled.Token);
        await fake.BlockPost.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancelled.Cancel();
        try { await pending; throw new Exception("cancellation ignored"); }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancelled.Token) { }
        fake.BlockPost = null;
        fake.OnPost = (_, _) => throw new HttpRequestException(Secret, new IOException(Secret));
        await Reject(() => client.ControlAsync("stop", client.Current.Epoch, default), "连接");
        Require(client.Current.Path == null && !client.Current.Status.Contains(Secret), "unsafe transport error");
    }

    private static async Task Until(Func<bool> predicate, int timeout = 3000)
    {
        using var stop = new CancellationTokenSource(timeout);
        while (!predicate()) await Task.Delay(10, stop.Token);
    }

    private static async Task Reject(Func<Task> action, string expected)
    {
        try { await action(); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            Require(ex.Message.Contains(expected) && !ex.ToString().Contains(Secret), "unsafe or unexpected error for " + expected);
            return;
        }
        throw new Exception("Expected rejection for " + expected);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception("Beefweb: " + message);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public void Advance(double seconds) => Interlocked.Add(ref ticks, TimeSpan.FromSeconds(seconds).Ticks);
    }

    private sealed class Fake(string initial) : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Requests = new();
        public readonly Pipe Events = new();
        public volatile string Body = initial;
        public volatile string? Authorization;
        public HttpStatusCode? Error;
        public Action<string, string>? OnPost;
        public TaskCompletionSource? BlockPost;
        public readonly TaskCompletionSource ReleasePost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Posts, Streams;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Requests.Enqueue($"{request.Method} {uri.AbsoluteUri}");
            Authorization = request.Headers.Authorization?.ToString();
            if (uri.AbsolutePath == "/api/query/updates")
            {
                if (Interlocked.Increment(ref Streams) > 1) return new(HttpStatusCode.NotFound);
                return new() { Content = new StreamContent(Events.Reader.AsStream()) };
            }
            if (Error is { } error) return new(error) { ReasonPhrase = Secret, Content = new StringContent(Secret) };
            if (request.Method == HttpMethod.Get) return new() { Content = new StringContent(Body) };
            Interlocked.Increment(ref Posts);
            if (BlockPost is { } waiting)
            {
                waiting.TrySetResult();
                await ReleasePost.Task.WaitAsync(token);
            }
            OnPost?.Invoke(uri.AbsolutePath, request.Content == null ? "" : await request.Content.ReadAsStringAsync(token));
            return new(HttpStatusCode.NoContent);
        }
    }
}

using DJstudio.Audio;
using DJstudio.Core.Sources;
using NAudio.Wave;

internal static class LocalSeekTests
{
    public static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("DJstudio-seek-");
        try
        {
            var source = new SilentSource();
            var devices = new List<SilentOutput>();
            var playback = new LocalPlayback(new TrackSources([source]), temp.FullName, () =>
            {
                var device = new SilentOutput();
                devices.Add(device);
                return device;
            });
            var track = new Track(source.Id, "pcm", "silent", "");
            using var session = await playback.OpenAsync(track, default);
            var path = session.WavePath!;
            Check(session.CanSeek && session.DurationSeconds == 2 && File.Exists(path), "decoded session");
            using (var reader = File.OpenRead(path))
            {
                var first = devices.Single();
                Check(first.Volume == 0.5f && session.PositionSeconds == 0, "ignore buffered bytes");
                first.Volume = 0.31f;
                first.DelayStop = true;
                var staleCallback = first.CaptureCallback();
                var pending = session.SeekAsync(0.25, default);
                await first.StopRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var last = session.SeekAsync(48_001.2 / 48_000, default);
                first.Finish();
                await Task.WhenAll(pending, last).WaitAsync(TimeSpan.FromSeconds(5));
                staleCallback();
                var next = devices.Last();
                Check(first.Disposed && devices.Count == 2 && !session.Completion.IsCompleted, "ignore old stop");
                Check(next.Start == 48_001 * 4 && next.Volume == 0.31f && next.Plays == 1, "restart at latest frame");
                next.Played = 12_000 * 4;
                Check(session.PositionSeconds == 60_001 / 48_000d, "start plus device position");
                Check(reader.ReadByte() == 'R' && source.Opens == 1 && session.WavePath == path, "shared WAV, single decode");
            }

            session.SetPaused(true);
            await session.SeekAsync(1.5, default);
            Check(devices.Last().Plays == 0 && session.PositionSeconds == 1.5, "seek while paused");
            await session.SeekAsync(-1, default);
            Check(devices.Last().Plays == 0 && session.PositionSeconds == 0, "paused rewind");
            session.SetPaused(false);
            Check(devices.Last().Plays == 1 && devices.Last().Volume == 0.31f, "resume");
            try
            {
                await session.SeekAsync(1, new CancellationToken(true));
                throw new InvalidOperationException("Local seek ignored cancellation");
            }
            catch (OperationCanceledException) { }
            Check(session.PositionSeconds == 0, "cancelled seek preserves position");
            var count = devices.Count;
            await session.SeekAsync(3, default);
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Check(session.PositionSeconds == 2 && devices.Count == count && devices.Last().Disposed, "end of track");
            session.Dispose();
            await session.SeekAsync(0, default);
            Check(!File.Exists(path) && devices.Count == count, "dispose and late seek");

            using var active = await playback.OpenAsync(track, default);
            var current = devices.Last();
            current.DelayStop = true;
            var seek = active.SeekAsync(1, default);
            await current.StopRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var dispose = Task.Run(active.Dispose);
            try { await active.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
            finally { current.Finish(); }
            await Task.WhenAll(dispose, seek).WaitAsync(TimeSpan.FromSeconds(5));
            Check(current.Disposed && devices.Last() == current && !File.Exists(active.WavePath), "dispose during seek");

            using var lifetime = new CancellationTokenSource();
            using var cancelled = await playback.OpenAsync(track, lifetime.Token);
            var retiring = devices.Last();
            retiring.DelayStop = true;
            var restart = cancelled.SeekAsync(1, lifetime.Token);
            await retiring.StopRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            lifetime.Cancel();
            retiring.Finish();
            await restart.WaitAsync(TimeSpan.FromSeconds(5));
            Check(devices.Last() == retiring && cancelled.Completion.IsCanceled, "stop prevents restart");
            using (var broadcast = File.Open(cancelled.WavePath!, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                cancelled.Dispose();
                Check(broadcast.ReadByte() == 'R', "broadcast continues reading after dispose");
            }
            Check(!File.Exists(cancelled.WavePath), "remove WAV after broadcast");

            using var natural = await playback.OpenAsync(track, default);
            await natural.SeekAsync(1, default);
            devices.Last().Finish();
            await natural.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Check(natural.PositionSeconds == 2, "natural completion after seek");
        }
        finally { temp.Delete(true); }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Local seek failed: " + message);
    }

    private sealed class SilentSource : ITrackSource
    {
        public string Id => "silent";
        public int Opens { get; private set; }
        public ValueTask<IReadOnlyList<Track>> SearchAsync(string query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<Stream> OpenAudioAsync(Track track, CancellationToken cancellationToken)
        {
            Opens++;
            using var data = new MemoryStream();
            using (var writer = new WaveFileWriter(data, new WaveFormat(48_000, 16, 2)))
                writer.Write(new byte[384_000], 0, 384_000);
            return ValueTask.FromResult<Stream>(new MemoryStream(data.ToArray()));
        }
    }

    private sealed class SilentOutput : IWavePlayer, IWavePosition
    {
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;
        public WaveFormat OutputWaveFormat { get; private set; } = null!;
        public float Volume { get; set; }
        public PlaybackState PlaybackState { get; private set; }
        public long Start { get; private set; }
        public long Played { get; set; }
        public int Plays { get; private set; }
        public bool Disposed { get; private set; }
        public bool DelayStop { get; set; }
        public TaskCompletionSource StopRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long GetPosition() => Played;
        public void Init(IWaveProvider provider)
        {
            OutputWaveFormat = provider.WaveFormat;
            Start = ((WaveFileReader)provider).Position;
            provider.Read(new byte[4096], 0, 4096);
        }
        public void Play() { Plays++; PlaybackState = PlaybackState.Playing; }
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop()
        {
            PlaybackState = PlaybackState.Stopped;
            StopRequested.TrySetResult();
            if (!DelayStop) Finish();
        }
        public Action CaptureCallback()
        {
            var callback = PlaybackStopped;
            return () => callback?.Invoke(this, new StoppedEventArgs(new IOException("stale")));
        }
        public void Finish()
        {
            PlaybackState = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        }
        public void Dispose() => Disposed = true;
    }
}

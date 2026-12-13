using DJstudio.Core.Audio;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using NAudio.Wave;

namespace DJstudio.Audio;

internal sealed class LocalPlayback(TrackSources sources, string temporaryDirectory, Func<IWavePlayer>? createOutput = null)
{
    public async Task<IPlaybackSession> OpenAsync(Track track, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(temporaryDirectory);
        var wavePath = Path.Combine(temporaryDirectory, $"{Guid.NewGuid():N}.wav");
        try
        {
            await sources.DecodeAsync(track, async input =>
            {
                await new AudioTranscoder().DecodePcmAsync(input, wavePath, cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            // WaveOutEvent must not capture a UI context that Dispose could be waiting on.
            cancellationToken.ThrowIfCancellationRequested();
            return new Session(wavePath, createOutput ?? (() => new WaveOutEvent()), cancellationToken);
        }
        catch
        {
            DeleteTemporaryWave(wavePath);
            throw;
        }
    }

    private static void DeleteTemporaryWave(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class Session : IPlaybackSession
    {
        private readonly string path;
        private readonly WaveFileReader wave;
        private readonly Func<IWavePlayer> createOutput;
        private readonly CancellationToken lifetime;
        private readonly object sync = new();
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IWavePlayer? output;
        private TaskCompletionSource? stopped;
        private Task? seeking;
        private long startBytes;
        private bool paused;
        private bool disposed;

        public Task Completion => completion.Task;
        public bool CanSeek => true;
        public string? WavePath => path;
        public double? DurationSeconds { get; }
        public double? PositionSeconds
        {
            get
            {
                lock (sync)
                {
                    if (completion.Task.IsCompletedSuccessfully) return DurationSeconds;
                    if (disposed || completion.Task.IsCompleted) return null;
                    // The reader is ahead by the queued buffers. Only count bytes actually played.
                    var played = seeking is null && stopped != null ? ((IWavePosition)output!).GetPosition() : 0;
                    return Math.Min(wave.Length, startBytes + Math.Max(0, played)) / (double)wave.WaveFormat.AverageBytesPerSecond;
                }
            }
        }

        public Session(string path, Func<IWavePlayer> createOutput, CancellationToken lifetime)
        {
            this.path = path;
            this.createOutput = createOutput;
            this.lifetime = lifetime;
            wave = new WaveFileReader(path); // File.OpenRead shares the decoded WAV with other readers.
            DurationSeconds = wave.Length / (double)wave.WaveFormat.AverageBytesPerSecond;
            try { OpenOutput(0.5f); }
            catch
            {
                try { CloseOutput(); }
                finally { wave.Dispose(); }
                throw;
            }
        }

        public Task SeekAsync(double seconds, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!double.IsFinite(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
            lock (sync)
            {
                if (disposed || lifetime.IsCancellationRequested || completion.Task.IsCompleted) return Task.CompletedTask;
                var format = wave.WaveFormat;
                var frames = (long)Math.Round(Math.Clamp(seconds, 0, DurationSeconds!.Value) * format.SampleRate);
                startBytes = Math.Min(wave.Length, frames * format.BlockAlign);
                // Requests arriving while the old device drains share one restart at the latest frame.
                return seeking ??= Task.Run(RestartAsync);
            }
        }

        private async Task RestartAsync()
        {
            try
            {
                Task drain;
                lock (sync)
                {
                    if (disposed) return;
                    drain = StopOutput();
                }
                await drain.ConfigureAwait(false);
                lock (sync)
                {
                    if (disposed) return;
                    if (lifetime.IsCancellationRequested)
                    {
                        completion.TrySetCanceled(lifetime);
                        return;
                    }
                    var volume = output!.Volume;
                    CloseOutput();
                    if (startBytes >= wave.Length)
                    {
                        completion.TrySetResult();
                        return;
                    }
                    wave.Position = startBytes;
                    OpenOutput(volume);
                }
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
                throw;
            }
        }

        public void SetPaused(bool paused)
        {
            lock (sync)
            {
                if (disposed || lifetime.IsCancellationRequested || completion.Task.IsCompleted || this.paused == paused) return;
                if (seeking is null)
                {
                    if (paused) output!.Pause();
                    else Play();
                }
                this.paused = paused;
            }
        }

        private void OpenOutput(float volume)
        {
            output = createOutput();
            output.Init(wave);
            output.Volume = volume;
            output.PlaybackStopped += OnStopped;
            seeking = null;
            if (lifetime.IsCancellationRequested) completion.TrySetCanceled(lifetime);
            else if (!paused) Play();
        }

        private void Play()
        {
            var previous = stopped;
            stopped ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            try { output!.Play(); }
            catch
            {
                stopped = previous;
                throw;
            }
        }

        // Stop resets WinMM buffers, but the playback thread may still be reading the WAV.
        private Task StopOutput()
        {
            if (stopped is null || stopped.Task.IsCompleted) return Task.CompletedTask;
            try
            {
                if (output!.PlaybackState != NAudio.Wave.PlaybackState.Stopped) output.Stop();
                return stopped.Task;
            }
            catch
            {
                stopped.TrySetResult();
                throw;
            }
        }

        private void CloseOutput()
        {
            if (output is not { } old) return;
            output = null;
            stopped = null;
            old.PlaybackStopped -= OnStopped;
            old.Dispose();
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                completion.TrySetCanceled();
            }
            try
            {
                Task drain;
                lock (sync) drain = StopOutput();
                drain.GetAwaiter().GetResult();
            }
            finally
            {
                try { lock (sync) CloseOutput(); }
                finally
                {
                    wave.Dispose();
                    DeleteTemporaryWave(path);
                }
            }
        }

        private void OnStopped(object? sender, StoppedEventArgs args)
        {
            lock (sync)
            {
                if (!ReferenceEquals(sender, output)) return;
                stopped?.TrySetResult();
                if (disposed || seeking is not null) return;
                if (args.Exception is { } exception)
                    completion.TrySetException(exception);
                else
                    completion.TrySetResult();
            }
        }
    }
}

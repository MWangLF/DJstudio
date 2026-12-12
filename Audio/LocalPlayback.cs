using DJstudio.Core.Audio;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using NAudio.Wave;

namespace DJstudio.Audio;

internal sealed class LocalPlayback(TrackSources sources, string temporaryDirectory)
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
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new Session(wavePath);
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
        private readonly WaveOutEvent output;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Completion => completion.Task;
        public double? DurationSeconds => wave.TotalTime.TotalSeconds;
        public double? PositionSeconds => output.GetPosition() / (double)wave.WaveFormat.AverageBytesPerSecond;

        public Session(string path)
        {
            this.path = path;
            wave = new WaveFileReader(path);
            output = new WaveOutEvent();
            try
            {
                output.PlaybackStopped += OnStopped;
                output.Init(wave);
                output.Volume = 0.5f;
                output.Play();
            }
            catch
            {
                output.PlaybackStopped -= OnStopped;
                try { output.Dispose(); }
                finally { wave.Dispose(); }
                throw;
            }
        }

        public void SetPaused(bool paused)
        {
            if (paused)
                output.Pause();
            else if (!completion.Task.IsCompleted)
                output.Play();
        }

        public void Dispose()
        {
            output.PlaybackStopped -= OnStopped;
            try { output.Dispose(); }
            finally
            {
                wave.Dispose();
                DeleteTemporaryWave(path);
            }
        }

        private void OnStopped(object? sender, StoppedEventArgs args)
        {
            if (args.Exception is { } exception)
                completion.TrySetException(exception);
            else
                completion.TrySetResult();
        }
    }
}

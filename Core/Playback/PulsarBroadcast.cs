using System.Security.Cryptography;
using System.Text.Json;
using DJstudio.Core.Audio;

namespace DJstudio.Core.Playback;

// Public IPC contract: https://github.com/Drovolon/Pulsar/blob/main/API.md
// The absolute path stays on this PC. Only Payload and hashes travel with the character data.
public sealed record BroadcastFile(string Path, string Blake3Hash, string Sha1Hash);
public sealed record BroadcastData(BroadcastFile Current, BroadcastFile? Prefetch, string Payload);
public sealed record BroadcastFrame(string File, string Name, bool Playing, double Position, double Duration, long Epoch);

public sealed class PulsarBroadcast(string directory, Action<BroadcastData?> publish) : IDisposable
{
    private CancellationTokenSource? cancel;
    private Task<BroadcastFile>? encoding;
    private string? source;
    private long? sentEpoch;
    private long cursor = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private bool sent;
    private long retryAt;
    private string statusKey = "player.waiting_play";
    public string Status => I18n.T(statusKey);

    public static BroadcastData Describe(BroadcastFile file, BroadcastFrame frame, long epoch)
    {
        var name = frame.Name.Trim();
        if (name.Length > 256) name = name[..256];
        if (name.Length == 0 || Path.IsPathRooted(name) || name.Contains('\\') || name.Contains("://")) name = "DJstudio";
        var payload = JsonSerializer.Serialize(new
        {
            positionMs = (long)(1000 * Math.Clamp(frame.Position, 0, frame.Duration)),
            isPlaying = frame.Playing,
            asOfUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            cursorEpoch = epoch,
            meta = new { displayName = name, album = "", durationMs = (long)(frame.Duration * 1000),
                originalFileName = "DJstudio.ogg", replayGainDb = 0d },
        });
        return new(file, null, payload);
    }

    // Called on the framework thread. Re-read the clock after encoding, including any intervening seeks.
    public void Update(BroadcastFrame? frame)
    {
        if (frame == null || frame.Duration <= 0 || !double.IsFinite(frame.Duration) || !double.IsFinite(frame.Position))
        {
            Clear();
            return;
        }
        if (source != frame.File)
        {
            Clear();
            source = frame.File;
            cancel = new();
            var token = cancel.Token;
            statusKey = "broadcast.preparing";
            encoding = Task.Run(() => EncodeAsync(frame.File, token), token);
        }
        if (encoding is not { IsCompleted: true } job) return;
        if (!job.IsCompletedSuccessfully)
        {
            _ = job.Exception;
            statusKey = "broadcast.encode_failed";
            return;
        }
        if (sentEpoch == frame.Epoch || Environment.TickCount64 < retryAt) return;
        try
        {
            publish(Describe(job.Result, frame, ++cursor));
            sent = true;
            sentEpoch = frame.Epoch;
            statusKey = frame.Playing ? "broadcast.sent_play" : "broadcast.sent_pause";
        }
        catch (Exception)
        {
            retryAt = Environment.TickCount64 + 3000;
            statusKey = "broadcast.send_failed";
        }
    }

    public void Resend()
    {
        if (encoding is { IsFaulted: true }) Clear();
        sentEpoch = null;
        retryAt = 0;
    }

    public void Clear(bool notify = true)
    {
        statusKey = "player.waiting_play";
        if (sent && notify)
        {
            try { publish(null); }
            catch (Exception) { statusKey = "broadcast.stop_failed"; }
        }
        sent = false;
        source = null;
        sentEpoch = null;
        retryAt = 0;
        if (cancel != null && encoding != null) _ = RetireAsync(cancel, encoding);
        cancel = null;
        encoding = null;
    }

    private async Task<BroadcastFile> EncodeAsync(string path, CancellationToken token)
    {
        // Strip source tags, artwork and private paths by encoding only the actual PCM content.
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var audio = await new AudioTranscoder().EncodeVorbisAsync(input, 2, 48000, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var b3 = Convert.ToHexString(Blake3.Hasher.Hash(audio).AsSpan());
        var sha1 = Convert.ToHexString(SHA1.HashData(audio));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, $"{Guid.NewGuid():N}.ogg");
        try
        {
            await File.WriteAllBytesAsync(target, audio, token).ConfigureAwait(false);
            return new(target, b3, sha1);
        }
        catch { Delete(target); throw; }
    }

    private static async Task RetireAsync(CancellationTokenSource cancel, Task<BroadcastFile> job)
    {
        try
        {
            await cancel.CancelAsync().ConfigureAwait(false);
            var file = await job.ConfigureAwait(false);
            Delete(file.Path);
        }
        catch (Exception) { /* Cancelled and failed encodes remove their own partial files. */ }
        finally { cancel.Dispose(); }
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() => Clear();
}

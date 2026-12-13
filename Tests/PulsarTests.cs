using System.Security.Cryptography;
using System.Text.Json;
using DJstudio.Core.Playback;

internal static class PulsarTests
{
    public static async Task RunAsync(string temp)
    {
        var messages = new List<BroadcastData?>();
        var folder = Path.Combine(temp, "broadcast");
        using var sender = new PulsarBroadcast(folder, messages.Add);
        var first = new BroadcastFrame(Path.Combine(temp, "A.ogg"), "本地曲目", true, 0.2, 2, 1);
        sender.Update(first);
        var latest = first with { Position = 1.1, Playing = false, Epoch = 2 };
        using var timeout = new CancellationTokenSource(10000);
        while (messages.Count == 0)
        {
            await Task.Delay(10, timeout.Token);
            sender.Update(latest);
        }
        var data = messages.Single()!;
        var file = data.Current;
        var audio = await File.ReadAllBytesAsync(file.Path);
        if (file.Blake3Hash != Convert.ToHexString(Blake3.Hasher.Hash(audio).AsSpan()) ||
            file.Sha1Hash != Convert.ToHexString(SHA1.HashData(audio)) || !audio.AsSpan().StartsWith("OggS"u8) ||
            !Path.IsPathFullyQualified(file.Path) || data.Prefetch != null) throw new Exception("incorrect sync file");
        using var cursor = JsonDocument.Parse(data.Payload);
        var root = cursor.RootElement;
        if (root.GetProperty("positionMs").GetInt64() != 1100 || root.GetProperty("isPlaying").GetBoolean() ||
            root.GetProperty("meta").GetProperty("displayName").GetString() != "本地曲目" ||
            root.GetProperty("meta").GetProperty("durationMs").GetInt64() != 2000 ||
            root.GetProperty("asOfUnixMs").GetInt64() <= 0 || data.Payload.Contains(".ogg\\") ||
            data.Payload.Contains(Path.GetFileName(temp))) throw new Exception("incorrect Pulsar cursor");
        sender.Update(latest);
        sender.Update(latest with { Playing = true, Position = 1.4, Epoch = 3 });
        using var moved = JsonDocument.Parse(messages.Last()!.Payload);
        if (messages.Count != 2 || messages.Last()!.Current != file ||
            moved.RootElement.GetProperty("cursorEpoch").GetInt64() <= root.GetProperty("cursorEpoch").GetInt64())
            throw new Exception("seek or pause rebroadcast");
        sender.Update(null);
        sender.Update(null);
        if (messages.Count != 3 || messages.Last() != null) throw new Exception("stop must clear exactly once");
        while (File.Exists(file.Path)) await Task.Delay(10, timeout.Token);
        Console.WriteLine("PASS: Pulsar IPC file hashes, Ogg, cursor timestamps, seek and stop cleanup");
    }
}

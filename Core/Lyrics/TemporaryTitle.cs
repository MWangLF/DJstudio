using System.Text.Json.Nodes;

namespace DJstudio.Core.Lyrics;

/// <summary>Honorific shares one IPC override per player across all plugins.</summary>
public sealed class TemporaryTitle(Func<string> read, Action<string> write, Action clear)
{
    private enum Retry { None, Empty, Foreign }
    private const int RetryMs = 500, CheckMs = 1000;
    private JsonObject? original;
    private string? applied;
    private string? confirmed;
    private long nextCheck;
    private Retry retry;
    public bool Active => applied != null;
    public bool Superseded { get; private set; }

    public void Show(string text) => Show(text, Environment.TickCount64);

    public void Show(string text, long now, bool resume = false)
    {
        // Changing lines bypass the normal heartbeat, but never a pending retry.
        if (!resume && now < nextCheck && (applied == text || retry != Retry.None))
            return;

        var data = Read();
        var current = Text(data);
        var owned = !IsOriginal(data) && (current == applied || current == confirmed);
        if (!resume && original != null && !owned && !IsOriginal(data))
        {
            // A redraw can hide even a foreign override for one read.
            if (current.Length == 0 && retry != Retry.Empty)
            {
                retry = Retry.Empty;
                nextCheck = now + (Superseded ? CheckMs : RetryMs);
                return;
            }
            if (current.Length != 0 && (current != Text(original) || IsOriginal(original)))
            {
                if (retry == Retry.Foreign)
                {
                    Superseded = true;
                    applied = confirmed = null;
                }
                retry = Retry.Foreign;
                nextCheck = now + (Superseded ? CheckMs : RetryMs);
                return;
            }
        }

        retry = Retry.None;
        Superseded = false;
        nextCheck = now + CheckMs;
        // Verify on the next line or heartbeat. Immediate readback can still be stale.
        confirmed = owned ? current : null;
        if (confirmed == text && applied == text)
            return;

        // Keep the pre-playback title across tracks, including a custom title or no title.
        original ??= data.DeepClone().AsObject();
        foreach (var (key, value) in original)
            if (!data.ContainsKey(key))
                data[key] = value?.DeepClone();
        data["Title"] = text;
        data["IsOriginal"] = false;
        data["IsPrefix"] ??= false;
        write(data.ToJsonString());
        applied = text;
    }

    public void Release() => Release(null);

    public void Release(long? now)
    {
        if (!Active || (retry == Retry.Empty && now < nextCheck))
            return;
        var data = Read();
        // A delayed read of the previous line is sufficient to retry, never to clear.
        if (Text(data) == applied && !IsOriginal(data))
            clear();
        else if (!IsOriginal(data))
        {
            if (now.HasValue && Text(data).Length == 0 && retry != Retry.Empty)
            {
                retry = Retry.Empty;
                nextCheck = now.Value + RetryMs;
                return;
            }
            // Keep the baseline through a stop/start gap so replay cannot claim a foreign title.
            applied = confirmed = null;
            return;
        }
        Forget();
    }

    public void Forget()
    {
        original = null;
        applied = confirmed = null;
        retry = Retry.None;
        Superseded = false;
        nextCheck = 0;
    }

    private JsonObject Read()
    {
        var json = read();
        return string.IsNullOrWhiteSpace(json) ? new() : JsonNode.Parse(json)?.AsObject() ?? new();
    }

    private static string Text(JsonObject data) => data["Title"]?.GetValue<string>() ?? "";
    private static bool IsOriginal(JsonObject data) => data["IsOriginal"]?.GetValue<bool>() ?? false;
}

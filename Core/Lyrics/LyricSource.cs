using DJstudio.Core.Sources;

namespace DJstudio.Core.Lyrics;

/// <summary>Only the currently selected song may supply a result, including after rapid song changes.</summary>
public sealed class LyricSource(Func<Track, CancellationToken, Task<string?>>? fetch = null) : IDisposable
{
    private string? path;
    private Track? online;
    private CancellationTokenSource? cancellation;
    private Task<TimedLyrics?>? loading;
    private string? statusKey;
    private string? statusArg;
    public bool Loading => loading != null;
    public TimedLyrics? Lyrics { get; private set; }
    public string Status => statusKey == null ? "" : statusArg == null ? I18n.T(statusKey) : I18n.T(statusKey, statusArg);
    public string? ActiveFilePath => path;

    public void Select(string? audio, string? binding, Track? track = null, bool force = false)
    {
        var remote = binding == null && track?.Online != null ? track : null;
        var next = binding ?? (remote == null ? Path.ChangeExtension(track?.Id ?? audio, ".lrc") : null);
        if (!force && SameRemote(remote, online) && string.Equals(next, path, StringComparison.OrdinalIgnoreCase))
            return;
        Dispose();
        if (next == null && remote == null)
            return;
        path = next;
        online = remote;
        cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        statusKey = "lyric.reading";
        statusArg = null;
        loading = Task.Run(async () =>
        {
            if (next != null)
                return await TimedLyrics.LoadAsync(next, token).ConfigureAwait(false);
            if (remote == null || fetch == null)
                return null;
            var text = await fetch(remote, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return string.IsNullOrWhiteSpace(text) ? null : TimedLyrics.Parse(text);
        }, token);
        // Observe errors even if a new song replaces this task before the next update.
        _ = loading.ContinueWith(t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public void Poll()
    {
        if (loading is not { IsCompleted: true } task)
            return;
        loading = null;
        try
        {
            Lyrics = task.GetAwaiter().GetResult();
            if (Lyrics == null)
            {
                statusKey = "lyric.online_not_found";
                statusArg = null;
            }
            else if (path == null)
            {
                statusKey = "lyric.source_online";
                statusArg = null;
            }
            else
            {
                statusKey = "lyric.source_file";
                statusArg = Path.GetFileName(path);
            }
        }
        catch (Exception ex)
        {
            (statusKey, statusArg) = ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => ("lyric.err_not_found", (string?)null),
                System.Text.DecoderFallbackException => ("lyric.err_utf8", (string?)null),
                InvalidDataException => ("lyric.err_invalid_fallback", ex.Message),
                _ => ("lyric.err_read_fallback", (string?)null),
            };
        }
    }

    public void Dispose()
    {
        if (cancellation != null)
            _ = CancelAsync(cancellation);
        cancellation = null;
        loading = null;
        path = null;
        online = null;
        statusKey = null;
        statusArg = null;
        Lyrics = null;
    }

    private static bool SameRemote(Track? a, Track? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return string.Equals(a.LyricKey, b.LyricKey, StringComparison.Ordinal) &&
               string.Equals(a.Online?.LyricId, b.Online?.LyricId, StringComparison.Ordinal);
    }

    private static async Task CancelAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { }
        finally { source.Dispose(); }
    }
}

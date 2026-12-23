using DJstudio.Core.Sources;

namespace DJstudio.Core.Lyrics;

/// <summary>Only the currently selected song may supply a result, including after rapid song changes.</summary>
public sealed class LyricSource(Func<Track, CancellationToken, Task<string?>>? fetch = null) : IDisposable
{
    private string? path;
    private Track? online;
    private CancellationTokenSource? cancellation;
    private Task<TimedLyrics?>? loading;
    public bool Loading => loading != null;
    public TimedLyrics? Lyrics { get; private set; }
    public string Status { get; private set; } = "";
    public string? ActiveFilePath => path;

    public void Select(string? audio, string? binding, Track? track = null, bool force = false)
    {
        var remote = binding == null && track?.Online != null ? track : null;
        var next = binding ?? (remote == null ? Path.ChangeExtension(track?.Id ?? audio, ".lrc") : null);
        if (!force && remote == online && string.Equals(next, path, StringComparison.OrdinalIgnoreCase))
            return;
        Dispose();
        if (next == null && remote == null)
            return;
        path = next;
        online = remote;
        cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        Status = "正在读取歌词…";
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
            Status = Lyrics == null ? "未找到在线歌词，显示歌名" :
                path == null ? "歌词 · 在线" : $"歌词 · {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            Status = ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => "未找到 LRC，显示歌名",
                System.Text.DecoderFallbackException => "请将歌词另存为 UTF-8，当前显示歌名",
                InvalidDataException => ex.Message + " 当前显示歌名",
                _ => "无法读取歌词，当前显示歌名",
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
        Status = "";
        Lyrics = null;
    }

    private static async Task CancelAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { }
        finally { source.Dispose(); }
    }
}

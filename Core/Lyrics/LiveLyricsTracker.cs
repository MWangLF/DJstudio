namespace DJstudio.Core.Lyrics;

/// <summary>Coordinates live lyric edits and saved-file reload notifications across UI and Framework threads.</summary>
public sealed class LiveLyricsTracker
{
    private readonly object sync = new();
    private string? primaryPath;
    private string? secondaryPath;
    private TimedLyrics? liveLyrics;
    private string? changedPath;
    private int fileVersion;

    public void SetLive(string? primary, string? secondary, TimedLyrics? lyrics)
    {
        var p1 = Normalize(primary);
        var p2 = Normalize(secondary);
        lock (sync)
        {
            if (lyrics == null || (p1 == null && p2 == null))
            {
                primaryPath = null;
                secondaryPath = null;
                liveLyrics = null;
                return;
            }
            primaryPath = p1;
            secondaryPath = p2;
            liveLyrics = lyrics;
        }
    }

    public void ClearLive()
    {
        lock (sync)
        {
            primaryPath = null;
            secondaryPath = null;
            liveLyrics = null;
        }
    }

    public bool TryGetLive(string? effectivePath, out TimedLyrics? lyrics)
    {
        var target = Normalize(effectivePath);
        if (target == null)
        {
            lyrics = null;
            return false;
        }
        lock (sync)
        {
            if (liveLyrics != null &&
                (Same(target, primaryPath) || Same(target, secondaryPath)))
            {
                lyrics = liveLyrics;
                return true;
            }
            lyrics = null;
            return false;
        }
    }

    public void NotifyFileChanged(string? path)
    {
        var normalized = Normalize(path);
        lock (sync)
        {
            changedPath = normalized;
            fileVersion++;
        }
    }

    public bool ConsumeReloadNeeded(string? effectivePath, ref int seenVersion)
    {
        var target = Normalize(effectivePath);
        lock (sync)
        {
            if (seenVersion == fileVersion) return false;
            seenVersion = fileVersion;
            return target != null && (changedPath == null || Same(target, changedPath));
        }
    }

    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception) { return null; }
    }

    private static bool Same(string a, string? b) =>
        b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

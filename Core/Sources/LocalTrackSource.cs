namespace DJstudio.Core.Sources;

public sealed class LocalTrackSource : ITrackSource
{
    public const int CatalogLimit = 20_000;
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".wav", ".flac", ".aac", ".m4a", ".aiff", ".aif", ".wma"
    };

    private readonly object sync = new();
    private Dictionary<string, Track> tracks = new(StringComparer.OrdinalIgnoreCase);

    public string Id => "local";

    public Track ImportFile(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!IsAudio(fullPath) || !File.Exists(fullPath))
            throw new IOException(I18n.T("local.err_unsupported"));
        var track = CreateTrack(fullPath);
        lock (sync)
        {
            if (tracks.Count >= CatalogLimit && !tracks.ContainsKey(fullPath))
                throw new InvalidOperationException(I18n.T("local.err_limit"));
            tracks[fullPath] = track;
        }
        return track;
    }

    public (int Added, bool LimitReached) ImportFolder(string folder, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(folder);
        var pending = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MaxRecursionDepth = 64,
        };

        foreach (var path in Directory.EnumerateFiles(root, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsAudio(path))
                pending[path] = CreateTrack(path);
            if (pending.Count >= CatalogLimit)
                break;
        }

        lock (sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = tracks.Count;
            foreach (var (path, track) in pending)
            {
                if (tracks.Count >= CatalogLimit)
                    break;
                tracks.TryAdd(path, track);
            }
            return (tracks.Count - before, tracks.Count >= CatalogLimit);
        }
    }

    // Rebuild off-thread and swap once so playback never observes a half-loaded catalog.
    public int Reload(string[] files, string[] folders, string storage, CancellationToken token)
    {
        var next = new LocalTrackSource();
        var failed = 0;
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            try { next.ImportFile(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { failed++; }
        }
        foreach (var folder in folders)
        {
            token.ThrowIfCancellationRequested();
            try { next.ImportFolder(folder, token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { failed++; }
        }
        if (!string.IsNullOrWhiteSpace(storage))
        {
            foreach (var gd in new[] { true, false })
            {
                var directory = MusicStorage.DownloadDirectory(storage, gd);
                try
                {
                    token.ThrowIfCancellationRequested();
                    MusicStorage.EnsureDirectory(storage, gd);
                    next.ImportFolder(directory, token);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { failed++; }
            }
        }
        token.ThrowIfCancellationRequested();
        lock (sync) tracks = next.tracks;
        return failed;
    }

    public ValueTask<IReadOnlyList<Track>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        Track[] snapshot;
        lock (sync)
            snapshot = tracks.Values.ToArray();

        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<Track>>(snapshot
            .Where(track => track.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(track => track.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(track => track.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray());
    }

    public ValueTask<Stream> OpenAudioAsync(Track requested, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Track track;
        lock (sync)
        {
            if (requested.Online != null || !tracks.TryGetValue(requested.Id, out track!))
                throw new FileNotFoundException(I18n.T("local.err_removed"));
        }
        return ValueTask.FromResult<Stream>(new FileStream(track.Id, FileMode.Open, FileAccess.Read,
            FileShare.Read, bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
    }

    private Track CreateTrack(string path) => new(Id, path, MusicDownload.DisplayTitle(Path.GetFileNameWithoutExtension(path)), Path.GetDirectoryName(path) ?? "");
    private static bool IsAudio(string path) => Extensions.Contains(Path.GetExtension(path));
}

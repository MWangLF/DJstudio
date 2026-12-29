using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DJstudio.Core.Lyrics;

namespace DJstudio.Core.Sources;

public sealed record CachedSong(Track Track, bool HasLyrics);

/// <summary>Audio, metadata/lyrics and optional artwork per recording.</summary>
public sealed class MusicCache : IDisposable
{
    private const string Format = "DJstudio-cache-v1";
    private const int MaxMetadata = 8 * 1024 * 1024;
    private sealed record Entry(string Format, Track Track, string Provider, string Hash, long Played, string? Lyrics, string? CoverHash = null);
    private sealed class Session
    {
        internal readonly string Root;
        internal readonly int Limit;
        internal readonly Dictionary<string, Entry> Entries = [];
        internal readonly CancellationTokenSource Stop = new();
        internal readonly CancellationToken Token;
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Session(string root, int limit)
        {
            Root = root;
            Limit = limit;
            Token = Stop.Token;
        }

        internal readonly Dictionary<string, Task<string?>> Requests = [];
        internal readonly Dictionary<string, long> MissingLyrics = [];
        internal readonly SemaphoreSlim Covers = new(1, 1);
        internal string Cover(string key) => Path.Combine(Root, key + ".djcover");
        internal long LastUse;
        internal string Audio(string key) => Path.Combine(Root, key + ".dja");
        internal string Info(string key) => Path.Combine(Root, key + ".djmeta");
    }

    private readonly SemaphoreSlim disk = new(1, 1);
    private volatile Session? current;
    private volatile CachedSong[] recent = [];
    private volatile string statusKey = "cache.disabled";
    private int lyricsVersion;
    public IReadOnlyList<CachedSong> Recent => recent;
    public string Status => I18n.T(statusKey);
    public int LyricsVersion => Volatile.Read(ref lyricsVersion);
    public const int MaximumSongs = 100;
    private volatile HashSet<string> manual = new(StringComparer.OrdinalIgnoreCase);

    public void SetManualLyrics(IEnumerable<string> keys)
        => manual = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public Task ConfigureAsync(string folder, int limit)
    {
        var next = string.IsNullOrWhiteSpace(folder) || limit <= 0 ? null :
            new Session(MusicStorage.CacheDirectory(folder), Math.Min(limit, MaximumSongs));
        var old = Interlocked.Exchange(ref current, next);
        // Cancel only (do not Dispose immediately): concurrent InitializeAsync/CoverAsync/FetchAsync tasks
        // may still link or register on old.Token, and an untimed CTS without WaitHandle holds no OS handles.
        old?.Stop.Cancel();
        recent = [];
        statusKey = next == null ? "cache.disabled" : "cache.loading";
        return next == null ? Task.CompletedTask : Task.Run(() => InitializeAsync(next, folder));
    }

    private async Task InitializeAsync(Session session, string folder)
    {
        await disk.WaitAsync().ConfigureAwait(false);
        try
        {
            if (current != session) return;
            MusicStorage.EnsureFolder(MusicStorage.Root(folder));
            if (!Path.Exists(session.Root))
                await TryMigrateAsync(folder, session).ConfigureAwait(false);
            if (current != session) return;
            MusicStorage.CheckDirectory(MusicStorage.Root(folder));
            MusicStorage.EnsureFolder(session.Root);
            foreach (var path in Directory.EnumerateFiles(session.Root, "*.djmeta"))
            {
                if (current != session) return;
                var key = Path.GetFileNameWithoutExtension(path);
                try
                {
                    var entry = await ReadEntryAsync(path, key, session.Token).ConfigureAwait(false);
                    if (entry == null) continue;
                    session.Entries[key] = entry;
                    session.LastUse = Math.Max(session.LastUse, entry.Played);
                }
                catch (Exception ex) when (IsDiskError(ex) || ex is JsonException) { }
            }
            if (current != session) return;
            Trim(session);
            Update(session, "cache.ready");
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { }
        catch (Exception ex) when (IsDiskError(ex)) { Unavailable(session); }
        finally
        {
            disk.Release();
            session.Ready.TrySetResult();
        }
    }

    private static string Key(Track track) => track.LyricKey["online:".Length..];
    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static bool IsRegularFile(FileInfo file, long limit) => file.Exists &&
        (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.Length > 0 && file.Length <= limit;

    private static async Task<Entry?> ReadEntryAsync(string path, string key, CancellationToken token)
    {
        if (!IsDigest(key) || !IsRegularFile(new FileInfo(path), MaxMetadata)) return null;
        var entry = JsonSerializer.Deserialize<Entry>(await File.ReadAllBytesAsync(path, token).ConfigureAwait(false));
        if (entry is not { Format: Format, Track.Online: { DirectUrl: null } } ||
            Key(entry.Track) != key || !IsDigest(entry.Provider) || !IsDigest(entry.Hash) ||
            entry.Played < 0 || entry.Played > DateTime.MaxValue.Ticks) return null;
        return entry;
    }

    // Never merge directories. Once Cache exists it alone owns the index, even after eviction.
    private static async Task TryMigrateAsync(string folder, Session session)
    {
        var legacy = Path.Combine(folder, Format);
        if (!Path.Exists(legacy)) return;
        try
        {
            var token = session.Token;
            var snapshot = LegacyFiles(legacy, token);
            if (snapshot is not { Count: > 0 }) return;
            var remaining = snapshot.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var (name, _, _) in snapshot)
            {
                if (!name.EndsWith(".djmeta", StringComparison.Ordinal)) continue;
                var key = Path.GetFileNameWithoutExtension(name);
                var entry = await ReadEntryAsync(Path.Combine(legacy, name), key, token).ConfigureAwait(false);
                if (entry == null || !await VerifyAsync(key + ".dja", entry.Hash, MusicHttp.AudioLimit).ConfigureAwait(false)) return;
                if (entry.CoverHash != null && !await VerifyAsync(key + ".djcover", entry.CoverHash, MusicHttp.CoverLimit).ConfigureAwait(false)) return;
                remaining.Remove(name);
            }
            if (remaining.Count != 0) return;
            // Hashing large files takes time. Reject changes, including files added during verification.
            MusicStorage.CheckDirectory(MusicStorage.Root(folder));
            if (LegacyFiles(legacy, token)?.SetEquals(snapshot) != true || Path.Exists(session.Root)) return;
            token.ThrowIfCancellationRequested();
            Directory.Move(legacy, session.Root);

            async Task<bool> VerifyAsync(string name, string hash, long limit)
            {
                if (!remaining.Remove(name)) return false;
                var file = new FileInfo(Path.Combine(legacy, name));
                if (!IsRegularFile(file, limit)) return false;
                using var stream = file.OpenRead();
                return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) == hash;
            }
        }
        catch (Exception ex) when (IsDiskError(ex) || ex is JsonException) { /* Leave the old directory intact. */ }
    }

    private static HashSet<(string Name, long Length, DateTime Modified)>? LegacyFiles(string path, CancellationToken token)
    {
        MusicStorage.CheckDirectory(path);
        HashSet<(string, long, DateTime)> files = [];
        foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (item is not FileInfo file || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                file.Extension is not (".djmeta" or ".dja" or ".djcover")) return null;
            files.Add((file.Name, file.Length, file.LastWriteTimeUtc));
        }
        return files;
    }

    private static void CheckRoot(Session session)
    {
        MusicStorage.CheckDirectory(Path.GetDirectoryName(session.Root)!);
        MusicStorage.CheckDirectory(session.Root);
    }

    /// <summary>Opens verified cached audio without a network request or LRU update. The caller owns the stream.</summary>
    public async Task<Stream?> TryOpenCachedAsync(OnlineProvider source, Track track, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = current;
        if (session == null || track.Online == null || source.Id != track.SourceId) return null;
        await session.Ready.Task.WaitAsync(token).ConfigureAwait(false);
        return await ReadAsync(session, source, track, Key(track), token).ConfigureAwait(false);
    }

    /// <summary>Refreshes the LRU timestamp of an already-cached song without touching the network.</summary>
    public async Task TouchAsync(OnlineProvider source, Track track, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = current;
        if (session == null || track.Online == null || source.Id != track.SourceId) return;
        await session.Ready.Task.WaitAsync(token).ConfigureAwait(false);
        await disk.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var key = Key(track);
            if (current != session || !session.Entries.TryGetValue(key, out var old) ||
                old.Provider != source.CacheIdentity || old.Track.Online?.Bitrate != track.Online.Bitrate)
                return;
            CheckRoot(session);
            session.LastUse = Math.Max(session.LastUse + 1, DateTime.UtcNow.Ticks);
            await SaveAsync(session, key, old with { Played = session.LastUse }, token).ConfigureAwait(false);
            Update(session, "cache.hit");
        }
        catch (Exception ex) when (IsDiskError(ex)) { Unavailable(session); }
        finally { disk.Release(); }
    }

    // Serialize disk changes, but never hold the lock while waiting for a network response or decoding music.
    internal async Task<T> UseAsync<T>(OnlineProvider source, Track track, Func<Stream, Task<T>> decode, CancellationToken token,
        Action<Func<CancellationToken, Task>>? deferCacheUpdate = null)
    {
        var session = current;
        if (session != null) await session.Ready.Task.WaitAsync(token).ConfigureAwait(false);
        var key = Key(track);
        var cached = session == null ? null : await ReadAsync(session, source, track, key, token).ConfigureAwait(false);
        await using var input = cached ?? await source.OpenAudioAsync(track, token).ConfigureAwait(false);
        var result = await decode(input).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (session != null && current == session)
        {
            if (deferCacheUpdate == null)
                await RememberAsync(session, source, track, key, cached == null ? input : null, token).ConfigureAwait(false);
            else
            {
                // A prepared song can be discarded without playing. Never keep its temporary file open.
                ArraySegment<byte> audio = default;
                if (cached == null && !(input is MemoryStream memory && memory.TryGetBuffer(out audio)))
                {
                    input.Position = 0;
                    audio = new byte[checked((int)input.Length)];
                    await input.ReadExactlyAsync(audio.AsMemory(), token).ConfigureAwait(false);
                }
                deferCacheUpdate(DeferredUpdate(session, source, track, key, audio));
            }
        }
        return result;
    }

    private Func<CancellationToken, Task> DeferredUpdate(Session session, OnlineProvider source, Track track,
        string key, ArraySegment<byte> audio)
    {
        var used = 0;
        return async token =>
        {
            if (Interlocked.Exchange(ref used, 1) != 0) return;
            using var input = audio.Array == null ? null : new MemoryStream(audio.Array, audio.Offset, audio.Count, writable: false);
            audio = default;
            if (current == session)
                await RememberAsync(session, source, track, key, input, token).ConfigureAwait(false);
        };
    }

    private async Task<Stream?> ReadAsync(Session session, OnlineProvider source, Track track, string key, CancellationToken token)
    {
        await disk.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (current != session || !session.Entries.TryGetValue(key, out var entry) ||
                source.CacheIdentity != entry.Provider || entry.Track.Online!.Bitrate != track.Online!.Bitrate)
                return null;
            CheckRoot(session);
            var file = new FileInfo(session.Audio(key));
            if (!IsRegularFile(file, MusicHttp.AudioLimit)) return null;
            var bytes = await File.ReadAllBytesAsync(file.FullName, token).ConfigureAwait(false);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != entry.Hash) return null;
            var data = new MemoryStream(bytes, 0, bytes.Length, writable: false, publiclyVisible: true);
            return await MusicHttp.PrepareAudioAsync(data, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsDiskError(ex) || ex is InvalidOperationException) { return null; }
        finally { disk.Release(); }
    }

    private async Task RememberAsync(Session session, OnlineProvider source, Track track, string key, Stream? newAudio, CancellationToken token)
    {
        await disk.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (current != session) return;
            CheckRoot(session);
            session.Entries.TryGetValue(key, out var old);
            // Another playback can replace or evict a cache hit while the prepared song waits.
            if (newAudio == null && (old?.Provider != source.CacheIdentity || old.Track.Online?.Bitrate != track.Online?.Bitrate)) return;
            var hash = old?.Hash;
            if (newAudio != null)
            {
                newAudio.Position = 0;
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await CommitAsync(session.Audio(key), async output =>
                {
                    var buffer = new byte[65536];
                    int read;
                    while ((read = await newAudio.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                    {
                        digest.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    }
                }, token).ConfigureAwait(false);
                hash = Convert.ToHexString(digest.GetHashAndReset());
            }
            if (hash == null || current != session) return;
            var lyrics = old?.Provider == source.CacheIdentity && old.Track.Online!.LyricId == track.Online!.LyricId ? old.Lyrics : null;
            session.LastUse = Math.Max(session.LastUse + 1, DateTime.UtcNow.Ticks);
            var coverHash = old?.Provider == source.CacheIdentity ? old.CoverHash : null;
            var entry = new Entry(Format, track.ForStorage(), source.CacheIdentity, hash, session.LastUse, lyrics, coverHash);
            await SaveAsync(session, key, entry, token).ConfigureAwait(false);
            Trim(session);
            Update(session, newAudio == null ? "cache.hit" : "cache.saved");
            session.MissingLyrics.Remove(key);
            if (lyrics == null && source.ProvidesLyrics && !manual.Contains(track.LyricKey))
                _ = FetchAsync(session, source, track, key);
        }
        catch (Exception ex) when (IsDiskError(ex)) { Unavailable(session); }
        finally { disk.Release(); }
    }

    internal async Task<byte[]?> CoverAsync(OnlineProvider source, Track track, CancellationToken token)
    {
        var session = current;
        if (session == null) return await source.GetCoverAsync(track, token).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, session.Token);
        token = linked.Token;
        var key = Key(track);
        await session.Ready.Task.WaitAsync(token).ConfigureAwait(false);
        // Concurrent requests for the current song recheck the cache after the first download.
        await session.Covers.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var cached = await ReadCoverAsync(session, key, source, token).ConfigureAwait(false);
            if (cached != null) return cached;
            var image = await source.GetCoverAsync(track, token).ConfigureAwait(false);
            if (image == null) return null;
            await disk.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (current != session || !session.Entries.TryGetValue(key, out var entry) || entry.Provider != source.CacheIdentity)
                    return image;
                CheckRoot(session);
                await CommitAsync(session.Cover(key), output => output.WriteAsync(image, token).AsTask(), token).ConfigureAwait(false);
                var hash = Convert.ToHexString(SHA256.HashData(image));
                await SaveAsync(session, key, entry with { CoverHash = hash }, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsDiskError(ex)) { /* The downloaded image is still usable. */ }
            finally { disk.Release(); }
            return image;
        }
        finally { session.Covers.Release(); }
    }

    private async Task<byte[]?> ReadCoverAsync(Session session, string key, OnlineProvider source, CancellationToken token)
    {
        FileStream audio;
        await disk.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (current != session || !session.Entries.TryGetValue(key, out var entry) || entry.Provider != source.CacheIdentity)
                return null;
            CheckRoot(session);
            if (entry.CoverHash != null)
            {
                var cover = new FileInfo(session.Cover(key));
                if (IsRegularFile(cover, MusicHttp.CoverLimit))
                {
                    var data = await File.ReadAllBytesAsync(cover.FullName, token).ConfigureAwait(false);
                    if (Convert.ToHexString(SHA256.HashData(data)) == entry.CoverHash && CoverArt.IsSupported(data)) return data;
                }
            }
            var file = new FileInfo(session.Audio(key));
            if (!IsRegularFile(file, MusicHttp.AudioLimit)) return null;
            audio = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception ex) when (IsDiskError(ex)) { return null; }
        finally { disk.Release(); }
        using (audio) return CoverArt.ReadEmbedded(audio, token);
    }

    internal async Task<string?> LyricsAsync(OnlineProvider source, Track track, CancellationToken token)
    {
        var session = current;
        if (session != null)
        {
            var key = Key(track);
            Task<string?>? pending = null;
            await session.Ready.Task.WaitAsync(token).ConfigureAwait(false);
            await disk.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (session == current && session.Entries.TryGetValue(key, out var entry) &&
                    entry.Provider == source.CacheIdentity && entry.Track.Online!.LyricId == track.Online!.LyricId)
                {
                    if (entry.Lyrics != null) return entry.Lyrics;
                    // A fast negative response may arrive before Honorific sees the first frame.
                    if (session.MissingLyrics.TryGetValue(key, out var retryAt) && Environment.TickCount64 < retryAt)
                        return null;
                    pending = FetchAsync(session, source, track, key);
                }
            }
            finally { disk.Release(); }
            if (pending != null) return await pending.WaitAsync(token).ConfigureAwait(false);
        }
        return await source.GetLyricsAsync(track, token).ConfigureAwait(false);
    }

    // The player and Honorific share the same in-flight request. A caption change cancels only its own wait.
    private Task<string?> FetchAsync(Session session, OnlineProvider source, Track track, string key)
    {
        var requestKey = key + source.CacheIdentity + track.Online!.LyricId;
        if (session.Requests.TryGetValue(requestKey, out var pending)) return pending;
        return session.Requests[requestKey] = Task.Run(async () =>
        {
            string? lyrics = null;
            try
            {
                var text = await source.GetLyricsAsync(track, session.Token).ConfigureAwait(false);
                if (text != null && Encoding.UTF8.GetByteCount(text) <= 1024 * 1024)
                {
                    _ = TimedLyrics.Parse(text);
                    lyrics = text;
                }
            }
            catch (Exception) { /* Optional lyrics never prevent audio playback. */ }
            await disk.WaitAsync().ConfigureAwait(false);
            try
            {
                session.Requests.Remove(requestKey);
                if (current == session && session.Entries.TryGetValue(key, out var active) &&
                    active.Provider == source.CacheIdentity && active.Track.Online!.LyricId == track.Online.LyricId)
                {
                    if (lyrics == null)
                    {
                        session.MissingLyrics[key] = Environment.TickCount64 + 10_000;
                        return null;
                    }
                    CheckRoot(session);
                    await SaveAsync(session, key, active with { Lyrics = lyrics }, session.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref lyricsVersion);
                    Update(session, statusKey);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (IsDiskError(ex)) { Unavailable(session); }
            finally { disk.Release(); }
            return lyrics;
        });
    }

    private static async Task SaveAsync(Session session, string key, Entry entry, CancellationToken token)
    {
        await CommitAsync(session.Info(key), output => JsonSerializer.SerializeAsync(output, entry, cancellationToken: token), token)
            .ConfigureAwait(false);
        session.Entries[key] = entry;
    }

    private static async Task CommitAsync(string path, Func<FileStream, Task> write, CancellationToken token)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                await write(output).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static void Trim(Session session)
    {
        foreach (var key in session.Entries.OrderByDescending(x => x.Value.Played).Skip(session.Limit).Select(x => x.Key).ToArray())
        {
            CheckRoot(session);
            File.Delete(session.Audio(key));
            File.Delete(session.Info(key));
            try { File.Delete(session.Cover(key)); }
            catch (Exception ex) when (IsDiskError(ex)) { }
            session.Entries.Remove(key);
            session.MissingLyrics.Remove(key);
        }
    }

    private void Update(Session session, string key)
    {
        if (current != session) return;
        recent = session.Entries.Values.OrderByDescending(e => e.Played).Select(e => new CachedSong(e.Track, e.Lyrics != null)).ToArray();
        statusKey = key;
    }

    private static bool IsDiskError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
    private void Unavailable(Session session)
    {
        if (current == session) statusKey = "cache.io_error";
    }

    public void Dispose() => _ = ConfigureAsync("", 0);
}

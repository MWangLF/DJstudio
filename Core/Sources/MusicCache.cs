using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DJstudio.Core.Lyrics;

namespace DJstudio.Core.Sources;

public sealed record CachedSong(Track Track, bool HasLyrics);

/// <summary>One managed audio file and one small metadata/lyrics file per recording.</summary>
public sealed class MusicCache : IDisposable
{
    private const string Format = "DJstudio-cache-v1";
    private const int MaxMetadata = 8 * 1024 * 1024;
    private sealed record Entry(string Format, Track Track, string Provider, string Hash, long Played, string? Lyrics);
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
        internal long LastUse;
        internal string Audio(string key) => Path.Combine(Root, key + ".dja");
        internal string Info(string key) => Path.Combine(Root, key + ".djmeta");
    }

    private readonly SemaphoreSlim disk = new(1, 1);
    private volatile Session? current;
    private volatile CachedSong[] recent = [];
    private volatile string status = "未启用缓存";
    public IReadOnlyList<CachedSong> Recent => recent;
    public string Status => status;
    public const int MaximumSongs = 100;
    private volatile HashSet<string> manual = new(StringComparer.OrdinalIgnoreCase);

    public void SetManualLyrics(IEnumerable<string> keys)
        => manual = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public Task ConfigureAsync(string folder, int limit)
    {
        var next = string.IsNullOrWhiteSpace(folder) || limit <= 0 ? null :
            new Session(Path.Combine(folder, Format), Math.Min(limit, MaximumSongs));
        var old = Interlocked.Exchange(ref current, next);
        old?.Stop.Cancel();
        old?.Stop.Dispose();
        recent = [];
        status = next == null ? "未启用缓存" : "正在读取缓存…";
        return next == null ? Task.CompletedTask : Task.Run(() => InitializeAsync(next));
    }

    private async Task InitializeAsync(Session session)
    {
        await disk.WaitAsync().ConfigureAwait(false);
        try
        {
            if (current != session) return;
            if (!Path.IsPathFullyQualified(session.Root)) throw new IOException();
            Directory.CreateDirectory(session.Root);
            CheckRoot(session);
            foreach (var path in Directory.EnumerateFiles(session.Root, "*.djmeta"))
            {
                if (current != session) return;
                var key = Path.GetFileNameWithoutExtension(path);
                if (key.Length != 64 || !key.All(char.IsAsciiHexDigit)) continue;
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length is <= 0 or > MaxMetadata || info.LinkTarget != null) continue;
                    var entry = JsonSerializer.Deserialize<Entry>(await File.ReadAllBytesAsync(path).ConfigureAwait(false));
                    if (entry is not { Format: Format, Track.Online: { DirectUrl: null }, Hash.Length: 64 } ||
                        Key(entry.Track) != key || entry.Played < 0 || entry.Played > DateTime.MaxValue.Ticks) continue;
                    session.Entries[key] = entry;
                    session.LastUse = Math.Max(session.LastUse, entry.Played);
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            }
            Trim(session);
            Update(session, "缓存就绪");
        }
        catch (Exception ex) when (IsDiskError(ex)) { Unavailable(session); }
        finally
        {
            disk.Release();
            session.Ready.TrySetResult();
        }
    }

    private static string Key(Track track) => track.LyricKey["online:".Length..];
    private static void CheckRoot(Session session)
    {
        if ((File.GetAttributes(session.Root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("缓存子目录不能是链接。");
    }

    // Serialize disk changes, but never hold the lock while waiting for a network response or decoding music.
    internal async Task<T> UseAsync<T>(OnlineProvider source, Track track, Func<Stream, Task<T>> decode, CancellationToken token)
    {
        var session = current;
        if (session != null) await session.Ready.Task.WaitAsync(token).ConfigureAwait(false);
        var key = Key(track);
        var cached = session == null ? null : await ReadAsync(session, source, track, key, token).ConfigureAwait(false);
        await using var input = cached ?? await source.OpenAudioAsync(track, token).ConfigureAwait(false);
        var result = await decode(input).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (session != null && current == session)
            await RememberAsync(session, source, track, key, cached == null ? input : null, token).ConfigureAwait(false);
        return result;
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
            if (!file.Exists || file.LinkTarget != null || file.Length is <= 0 or > MusicHttp.AudioLimit) return null;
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
            var entry = new Entry(Format, track.ForStorage(), source.CacheIdentity, hash, session.LastUse, lyrics);
            await SaveAsync(session, key, entry, token).ConfigureAwait(false);
            Trim(session);
            Update(session, newAudio == null ? "已从本地缓存读取" : "已缓存音频");
            session.MissingLyrics.Remove(key);
            if (lyrics == null && source.ProvidesLyrics && !manual.Contains(track.LyricKey))
                _ = FetchAsync(session, source, track, key);
        }
        catch (Exception ex) when (IsDiskError(ex)) { Unavailable(session); }
        finally { disk.Release(); }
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
                    Update(session, status);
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
            session.Entries.Remove(key);
            session.MissingLyrics.Remove(key);
        }
    }

    private void Update(Session session, string message)
    {
        if (current != session) return;
        recent = session.Entries.Values.OrderByDescending(e => e.Played).Select(e => new CachedSong(e.Track, e.Lyrics != null)).ToArray();
        status = message;
    }

    private static bool IsDiskError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
    private void Unavailable(Session session)
    {
        if (current == session) status = "缓存读写失败，请检查目录权限或剩余空间。仍可联网播放。";
    }

    public void Dispose() => _ = ConfigureAsync("", 0);
}

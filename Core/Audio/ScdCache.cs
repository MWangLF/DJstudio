using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DJstudio.Core.Sources;

namespace DJstudio.Core.Audio;

/// <summary>
/// Bounded LRU cache for generated SCD payloads stored beneath <c>DJstudio/ScdCache</c>.
/// Reusing byte-identical SCDs skips repeated transcoding and keeps content hashes stable for sync plugins.
/// </summary>
public sealed class ScdCache : IDisposable
{
    public const int MaximumEntries = 100;
    public const int MaxScdBytes = 128 * 1024 * 1024;
    private const int MaxMetadataBytes = 64 * 1024;
    private const string Format = "DJstudio-scd-cache-v1";
    private const string DataExtension = ".djscd";
    private const string MetaExtension = ".djscdmeta";

    private sealed record Entry(string Format, string Key, string ScdHash, long Size, long LastUsed, string Title);

    private sealed class Session
    {
        internal readonly string Root;
        internal readonly int Limit;
        internal readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
        internal readonly CancellationTokenSource Stop = new();
        internal readonly CancellationToken Token;
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long LastUse;

        internal Session(string root, int limit)
        {
            Root = root;
            Limit = limit;
            Token = Stop.Token;
        }

        internal string Data(string key) => Path.Combine(Root, key + DataExtension);
        internal string Meta(string key) => Path.Combine(Root, key + MetaExtension);
    }

    private readonly SemaphoreSlim disk = new(1, 1);
    private volatile Session? current;
    private volatile int count;
    private long totalBytes;
    private volatile string statusKey = "scd_cache.disabled";

    public bool IsEnabled => current != null;
    public int Count => count;
    public long TotalBytes => Interlocked.Read(ref totalBytes);
    public string Status => I18n.T(statusKey);

    public static string BuildSingleVorbisKey(string sourceIdentity, bool loop, byte bus, float volume, float vorbisQuality)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceIdentity);
        var payload = string.Join('\0',
            "single-vorbis-v1",
            sourceIdentity,
            loop ? "1" : "0",
            bus.ToString(),
            BitConverter.SingleToInt32Bits(volume).ToString(),
            BitConverter.SingleToInt32Bits(vorbisQuality).ToString());
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    public static string BuildTemplateKey(string sourceIdentity, byte[] templateBytes, int audioIndex,
        ScdSoundOptions? options, float vorbisQuality)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceIdentity);
        ArgumentNullException.ThrowIfNull(templateBytes);
        var templateHash = Convert.ToHexStringLower(SHA256.HashData(templateBytes));
        var loop = options?.Loop == true ? "1" : "0";
        var audioType = ((int)(options?.AudioType ?? ScdAudioType.KeepTemplate)).ToString();
        var volumeBits = options?.Volume is { } v
            ? BitConverter.SingleToInt32Bits(Math.Clamp(v, 0.05f, 4.0f)).ToString()
            : "none";
        var payload = string.Join('\0',
            "template-v1",
            sourceIdentity,
            templateHash,
            audioIndex.ToString(),
            loop,
            audioType,
            volumeBits,
            BitConverter.SingleToInt32Bits(vorbisQuality).ToString());
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    public Task ConfigureAsync(string folder, int limit)
    {
        var next = string.IsNullOrWhiteSpace(folder) || limit <= 0
            ? null
            : new Session(MusicStorage.ScdCacheDirectory(folder), Math.Min(limit, MaximumEntries));
        var old = Interlocked.Exchange(ref current, next);
        // Cancel only (do not Dispose immediately): concurrent InitializeAsync tasks may still register
        // on old.Token, and an untimed CTS without WaitHandle holds no unmanaged handles.
        old?.Stop.Cancel();
        count = 0;
        Interlocked.Exchange(ref totalBytes, 0);
        statusKey = next == null ? "scd_cache.disabled" : "scd_cache.loading";
        return next == null ? Task.CompletedTask : Task.Run(() => InitializeAsync(next, folder));
    }

    private async Task InitializeAsync(Session session, string folder)
    {
        await disk.WaitAsync().ConfigureAwait(false);
        try
        {
            if (current != session) return;
            MusicStorage.EnsureFolder(MusicStorage.Root(folder));
            MusicStorage.CheckDirectory(MusicStorage.Root(folder));
            MusicStorage.EnsureFolder(session.Root);
            foreach (var path in Directory.EnumerateFiles(session.Root, "*" + MetaExtension))
            {
                if (current != session) return;
                var key = Path.GetFileNameWithoutExtension(path);
                try
                {
                    var entry = await ReadEntryAsync(path, key, session.Token).ConfigureAwait(false);
                    if (entry == null) continue;
                    var data = new FileInfo(session.Data(key));
                    if (!IsRegularFile(data, MaxScdBytes) || data.Length != entry.Size) continue;
                    session.Entries[key] = entry;
                    session.LastUse = Math.Max(session.LastUse, entry.LastUsed);
                }
                catch (Exception ex) when (IsDiskError(ex) || ex is JsonException) { }
            }
            if (current != session) return;
            Trim(session);
            Update(session, "scd_cache.ready");
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { }
        catch (Exception ex) when (IsDiskError(ex)) { Unavailable(session); }
        finally
        {
            disk.Release();
            session.Ready.TrySetResult();
        }
    }

    /// <summary>Reads and verifies a cached SCD without changing LRU order. Returns null on miss or corruption.</summary>
    public async Task<byte[]?> TryReadAsync(string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = current;
        if (session == null || !IsDigest(key)) return null;
        await session.Ready.Task.WaitAsync(token).ConfigureAwait(false);
        await disk.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (current != session || !session.Entries.TryGetValue(key, out var entry))
                return null;
            CheckRoot(session);
            var file = new FileInfo(session.Data(key));
            if (!IsRegularFile(file, MaxScdBytes) || file.Length != entry.Size)
                return null;
            var bytes = await File.ReadAllBytesAsync(file.FullName, token).ConfigureAwait(false);
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), entry.ScdHash, StringComparison.Ordinal))
                return null;
            return bytes;
        }
        catch (Exception ex) when (IsDiskError(ex)) { return null; }
        finally { disk.Release(); }
    }

    /// <summary>Marks a cached SCD entry as recently used after playback is confirmed.</summary>
    public async Task TouchAsync(string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = current;
        if (session == null || !IsDigest(key)) return;
        await session.Ready.Task.WaitAsync(token).ConfigureAwait(false);
        await disk.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (current != session || !session.Entries.TryGetValue(key, out var entry))
                return;
            CheckRoot(session);
            session.LastUse = Math.Max(session.LastUse + 1, DateTime.UtcNow.Ticks);
            var updated = entry with { LastUsed = session.LastUse };
            await SaveMetaAsync(session, key, updated, token).ConfigureAwait(false);
            Update(session, "scd_cache.hit");
        }
        catch (Exception ex) when (IsDiskError(ex)) { Unavailable(session); }
        finally { disk.Release(); }
    }

    /// <summary>Stores a generated SCD in the cache and evicts oldest entries past the configured limit.</summary>
    public async Task SaveAsync(string key, byte[] scd, string title, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = current;
        if (session == null || !IsDigest(key) || scd is not { Length: > 0 and <= MaxScdBytes })
            return;
        await session.Ready.Task.WaitAsync(token).ConfigureAwait(false);
        var scdHash = Convert.ToHexStringLower(SHA256.HashData(scd));
        await disk.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (current != session) return;
            CheckRoot(session);
            await CommitAsync(session.Data(key), output => output.WriteAsync(scd, token).AsTask(), token).ConfigureAwait(false);
            session.LastUse = Math.Max(session.LastUse + 1, DateTime.UtcNow.Ticks);
            var entry = new Entry(Format, key, scdHash, scd.Length, session.LastUse, title ?? "");
            await SaveMetaAsync(session, key, entry, token).ConfigureAwait(false);
            Trim(session);
            Update(session, "scd_cache.saved");
        }
        catch (Exception ex) when (IsDiskError(ex)) { Unavailable(session); }
        finally { disk.Release(); }
    }

    /// <summary>Deletes all DJstudio-managed SCD cache files in the current cache directory without touching unrelated files.</summary>
    public async Task ClearAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var session = current;
        if (session == null) return;
        await session.Ready.Task.WaitAsync(token).ConfigureAwait(false);
        await disk.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (current != session) return;
            CheckRoot(session);
            foreach (var item in new DirectoryInfo(session.Root).EnumerateFiles())
            {
                token.ThrowIfCancellationRequested();
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (!item.Extension.Equals(DataExtension, StringComparison.OrdinalIgnoreCase) &&
                    !item.Extension.Equals(MetaExtension, StringComparison.OrdinalIgnoreCase))
                    continue;
                DeleteQuietly(item.FullName);
            }
            session.Entries.Clear();
            Update(session, "scd_cache.cleared");
        }
        catch (Exception ex) when (IsDiskError(ex)) { Unavailable(session); }
        finally { disk.Release(); }
    }

    private static bool IsDigest(string? value)
        => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static bool IsRegularFile(FileInfo file, long limit) => file.Exists &&
        (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.Length > 0 && file.Length <= limit;

    private static async Task<Entry?> ReadEntryAsync(string path, string key, CancellationToken token)
    {
        if (!IsDigest(key) || !IsRegularFile(new FileInfo(path), MaxMetadataBytes)) return null;
        var entry = JsonSerializer.Deserialize<Entry>(await File.ReadAllBytesAsync(path, token).ConfigureAwait(false));
        if (entry is not { Format: Format } ||
            !string.Equals(entry.Key, key, StringComparison.Ordinal) ||
            !IsDigest(entry.ScdHash) ||
            entry.Size is <= 0 or > MaxScdBytes ||
            entry.LastUsed < 0 || entry.LastUsed > DateTime.MaxValue.Ticks)
            return null;
        return entry;
    }

    private static void CheckRoot(Session session)
    {
        MusicStorage.CheckDirectory(Path.GetDirectoryName(session.Root)!);
        MusicStorage.CheckDirectory(session.Root);
    }

    private static async Task SaveMetaAsync(Session session, string key, Entry entry, CancellationToken token)
    {
        await CommitAsync(session.Meta(key),
            output => JsonSerializer.SerializeAsync(output, entry, cancellationToken: token), token).ConfigureAwait(false);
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
        finally
        {
            DeleteQuietly(temp);
        }
    }

    private static void Trim(Session session)
    {
        foreach (var key in session.Entries.OrderByDescending(x => x.Value.LastUsed).Skip(session.Limit).Select(x => x.Key).ToArray())
        {
            CheckRoot(session);
            DeleteQuietly(session.Data(key));
            DeleteQuietly(session.Meta(key));
            session.Entries.Remove(key);
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Update(Session session, string status)
    {
        if (current != session) return;
        long bytes = 0;
        foreach (var entry in session.Entries.Values)
            bytes += entry.Size;
        count = session.Entries.Count;
        Interlocked.Exchange(ref totalBytes, bytes);
        statusKey = status;
    }

    private static bool IsDiskError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private void Unavailable(Session session)
    {
        if (current == session) statusKey = "scd_cache.io_error";
    }

    public void Dispose() => _ = ConfigureAsync("", 0);
}

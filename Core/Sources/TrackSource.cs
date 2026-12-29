using System.Security.Cryptography;
using System.Text;

namespace DJstudio.Core.Sources;

public sealed record OnlineSong(string Platform, int Bitrate, string LyricId, string? DirectUrl = null)
{
    public string? PicId { get; init; }
    internal string? CoverUrl { get; init; }
}

public sealed record Track(string SourceId, string Id, string Title, string Detail, OnlineSong? Online = null)
{
    // A manual LRC binding follows the recording across qualities, never across providers.
    public string LyricKey => Online == null ? Id : "online:" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{SourceId}\0{Online.Platform}\0{Id}")));

    public Track ForStorage() => Online is null or { DirectUrl: null, CoverUrl: null } ? this
        : this with { Online = Online with { DirectUrl = null, CoverUrl = null } };
}

public interface ITrackSource
{
    string Id { get; }
    ValueTask<IReadOnlyList<Track>> SearchAsync(string query, CancellationToken cancellationToken);
    ValueTask<Stream> OpenAudioAsync(Track track, CancellationToken cancellationToken);
    Task<string?> GetLyricsAsync(Track track, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}

public sealed class TrackSources(IEnumerable<ITrackSource> providers)
{
    private readonly Dictionary<string, ITrackSource> sources = providers.ToDictionary(source => source.Id, StringComparer.Ordinal);
    private volatile Dictionary<string, OnlineProvider> online = new(StringComparer.Ordinal);

    public void ConfigureOnline(MusicHttp http, IEnumerable<OnlineSource> custom)
    {
        var next = new Dictionary<string, OnlineProvider>(StringComparer.Ordinal);
        foreach (var source in custom.Prepend(OnlineSource.BuiltIn))
        {
            if (source is not { Enabled: true } || string.IsNullOrWhiteSpace(source.Id) || sources.ContainsKey(source.Id))
                continue;
            next.TryAdd(source.Id, new OnlineProvider(source, http));
        }
        // Playback and lyrics may be on worker threads while the settings page edits its drafts.
        online = next;
    }

    public OnlineProvider Online(string sourceId) => online.TryGetValue(sourceId, out var provider)
        ? provider : throw new InvalidOperationException(I18n.T("provider.source_disabled"));

    private ITrackSource Resolve(Track track) => sources.TryGetValue(track.SourceId, out var source)
        ? source : Online(track.SourceId);

    public ValueTask<Stream> OpenAudioAsync(Track track, CancellationToken cancellationToken) =>
        Resolve(track).OpenAudioAsync(track, cancellationToken);

    public MusicCache Cache { get; } = new();

    public Task<T> DecodeAsync<T>(Track track, Func<Stream, Task<T>> decode, CancellationToken token)
        => DecodeAsync(track, decode, token, null);

    public async Task<T> DecodeAsync<T>(Track track, Func<Stream, Task<T>> decode, CancellationToken token,
        Action<Func<CancellationToken, Task>>? deferCacheUpdate)
    {
        token.ThrowIfCancellationRequested();
        var source = Resolve(track);
        if (source is OnlineProvider provider && track.Online != null)
            return await Cache.UseAsync(provider, track, decode, token, deferCacheUpdate).ConfigureAwait(false);
        await using var input = await source.OpenAudioAsync(track, token).ConfigureAwait(false);
        return await decode(input).ConfigureAwait(false);
    }

    public async Task TouchCachedAsync(Track track, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (track.Online == null) return;
        try
        {
            if (Resolve(track) is OnlineProvider provider)
                await Cache.TouchAsync(provider, track, token).ConfigureAwait(false);
        }
        catch (InvalidOperationException) { /* Source may have been disabled before deferred LRU touch ran. */ }
    }

    public async Task<byte[]?> GetOnlineCoverAsync(Track track, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (track.Online == null || Resolve(track) is not OnlineProvider provider) return null;
            // Embedded artwork uses synchronous seeks. Keep it off the caller's UI thread.
            var image = await Task.Run(() => Cache.CoverAsync(provider, track, token), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return image;
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return null; // Optional artwork must never interrupt playback.
        }
    }

    public Task<string?> GetLyricsAsync(Track track, CancellationToken cancellationToken)
    {
        var source = Resolve(track);
        return source is OnlineProvider provider && track.Online != null
            ? Cache.LyricsAsync(provider, track, cancellationToken)
            : source.GetLyricsAsync(track, cancellationToken);
    }
}

namespace DJstudio.Core.Sources;

public sealed record Track(string SourceId, string Id, string Title, string Detail);

public interface ITrackSource
{
    string Id { get; }
    ValueTask<IReadOnlyList<Track>> SearchAsync(string query, CancellationToken cancellationToken);
    ValueTask<Stream> OpenAudioAsync(string trackId, CancellationToken cancellationToken);
}

public sealed class TrackSources(IEnumerable<ITrackSource> providers)
{
    private readonly Dictionary<string, ITrackSource> sources = providers.ToDictionary(source => source.Id, StringComparer.Ordinal);

    public ValueTask<Stream> OpenAudioAsync(Track track, CancellationToken cancellationToken) =>
        sources.TryGetValue(track.SourceId, out var source)
            ? source.OpenAudioAsync(track.Id, cancellationToken)
            : throw new InvalidOperationException($"音源 {track.SourceId} 不可用。");
}

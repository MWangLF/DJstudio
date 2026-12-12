using System.Globalization;
using System.Text.Json;

namespace DJstudio.Core.Sources;

public sealed record SearchPage(IReadOnlyList<Track> Tracks, bool HasNext)
{
    public bool UsedNeteaseFallback { get; init; }
}

public sealed partial class OnlineProvider(OnlineSource settings, MusicHttp http) : ITrackSource
{
    public const int PageSize = 10;
    private readonly OnlineSource source = (settings with { }).Expanded();
    public string Id => source.Id;
    internal bool ProvidesLyrics => source.LyricsUrl.Length > 0;
    internal string CacheIdentity { get; } = Fingerprint(settings);

    private static string Fingerprint(OnlineSource settings)
    {
        // Preserve the exact v1 audio/lyrics key, even when a user adds a cover mapping.
        var identity = JsonSerializer.SerializeToNode(settings with { Name = "", Enabled = true, Endpoint = settings.ApiEndpoint })!.AsObject();
        identity.Remove(nameof(OnlineSource.CoverPath));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)));
    }

    public async ValueTask<IReadOnlyList<Track>> SearchAsync(string query, CancellationToken cancellationToken)
        => (await SearchPageAsync(query, source.Platform, 128, 1, cancellationToken).ConfigureAwait(false)).Tracks;

    public async Task<SearchPage> SearchPageAsync(string query, string platform, int bitrate, int page, CancellationToken token)
    {
        source.Validate();
        query = query.Trim();
        if (query.Length is 0 or > 256)
            throw new ArgumentException("请输入 1 至 256 个字符的关键词。");
        if (page is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(page));
        var uri = Build(source.SearchUrl, platform, bitrate, query, page);
        var text = await RequestApiAsync(uri, platform, token).ConfigureAwait(false);
        if (text == null)
            return await SearchNeteaseAsync(query, bitrate, page, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var json = Parse(text);
        var items = Find(json.RootElement, source.ItemsPath);
        if (items.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("音源没有返回歌曲列表，请检查平台可用性或列表字段路径。");

        var tracks = new List<Track>();
        var seen = new HashSet<(string, string)>();
        var paged = source.SearchUrl.Contains("{page}", StringComparison.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var id = Field(item, source.IdPath);
            var title = Field(item, source.TitlePath);
            var actual = source.GdCompatible ? Field(item, "source") : platform;
            if (actual.Length == 0) actual = platform;
            if (id.Length == 0 || title.Length == 0 || !seen.Add((actual, id)))
                continue;
            var artist = Field(item, source.ArtistPath);
            var album = Field(item, source.AlbumPath);
            var lyricId = Field(item, source.LyricIdPath);
            var direct = source.AudioUrl.Length == 0 ? Field(item, source.DirectUrlPath, 8192) : null;
            var detail = string.Join(" · ", new[] { artist, album }.Where(x => x.Length > 0));
            var cover = CoverField(item);
            var song = new OnlineSong(actual, bitrate, lyricId.Length == 0 ? id : lyricId, direct)
            {
                PicId = source.GdCompatible ? cover : null,
                CoverUrl = source.GdCompatible ? null : cover,
            };
            tracks.Add(new Track(Id, id, title, detail, song));
            if (tracks.Count == 100)
                break;
        }
        if (items.GetArrayLength() > 0 && tracks.Count == 0)
            throw new InvalidDataException("未读到曲目 ID 或歌名，请检查字段路径。");
        return new SearchPage(tracks, paged && items.GetArrayLength() >= PageSize && page < 1000);
    }

    public async ValueTask<Stream> OpenAudioAsync(Track track, CancellationToken cancellationToken)
    {
        var (audio, fallback) = await ResolvePlaybackAsync(track, cancellationToken).ConfigureAwait(false);
        return await http.OpenAudioAsync(audio, cancellationToken, fallback).ConfigureAwait(false);
    }

    public async Task<Uri> ResolveAudioAsync(Track track, CancellationToken cancellationToken) =>
        (await ResolvePlaybackAsync(track, cancellationToken).ConfigureAwait(false)).Audio;

    private async Task<(Uri Audio, bool Fallback)> ResolvePlaybackAsync(Track track, CancellationToken cancellationToken)
    {
        var fallback = false;
        var song = CheckTrack(track);
        var link = song.DirectUrl;
        if (source.AudioUrl.Length > 0)
        {
            var request = Build(source.AudioUrl, song.Platform, song.Bitrate, track: track);
            var response = await RequestApiAsync(request, song.Platform, cancellationToken).ConfigureAwait(false);
            fallback = response == null;
            link = response == null
                ? await NeteaseAudioAsync(track, cancellationToken).ConfigureAwait(false)
                : Result(response, source.AudioPath);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(link) || link.Length > 8192 || !Uri.TryCreate(link, UriKind.Absolute, out var audio))
            throw new InvalidDataException("音源未提供可用播放地址，请尝试其他音质、平台或重新搜索。");
        MusicHttp.Validate(audio);
        return (audio, fallback);
    }

    private string? CoverField(JsonElement item)
    {
        var path = source.GdCompatible ? "pic_id" : source.CoverPath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        string value;
        try { value = Scalar(Find(item, path)).Trim(); }
        catch (InvalidOperationException) { return null; } // Malformed optional string in otherwise valid JSON.
        if (value.Length is 0 or > 8192 || value.Any(char.IsControl)) return null;
        if (!source.GdCompatible) return value;
        // Only opaque GD IDs may be persisted. Never store a URL supplied in place of an ID.
        return value.Length > 512 || value.StartsWith("//", StringComparison.Ordinal) || value.Contains("://") ? null : value;
    }

    internal async Task<byte[]?> GetCoverAsync(Track track, CancellationToken token)
    {
        var song = CheckTrack(track);
        var link = song.CoverUrl;
        var fallback = builtInGd && song.Platform == "netease" && link != null;
        if (link == null && source.PictureUrl is { } template)
        {
            if (string.IsNullOrWhiteSpace(song.PicId)) return null;
            var uri = Build(template, song.Platform, song.Bitrate, track: track);
            var response = await RequestApiAsync(uri, song.Platform, token).ConfigureAwait(false);
            fallback = response == null;
            link = response == null
                ? await NeteaseCoverAsync(track, token).ConfigureAwait(false)
                : Result(response, "url");
        }
        token.ThrowIfCancellationRequested();
        if (link is not { Length: > 0 and <= 8192 } || !Uri.TryCreate(fallback ? SecureMediaUrl(link) : link, UriKind.Absolute, out var cover)) return null;
        return await http.GetCoverAsync(cover, token, fallback).ConfigureAwait(false);
    }

    public async Task<string?> GetLyricsAsync(Track track, CancellationToken cancellationToken)
    {
        var song = CheckTrack(track);
        if (source.LyricsUrl.Length == 0)
            return null;
        var uri = Build(source.LyricsUrl, song.Platform, song.Bitrate, track: track);
        var text = await RequestApiAsync(uri, song.Platform, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var lrc = text == null
            ? await NeteaseLyricsAsync(track, cancellationToken).ConfigureAwait(false)
            : Result(text, source.LyricsPath);
        return string.IsNullOrWhiteSpace(lrc) ? null : lrc;
    }

    private OnlineSong CheckTrack(Track track)
    {
        source.Validate();
        return track.SourceId == Id && track.Online is { } song ? song : throw new InvalidOperationException("曲目与音源不匹配。");
    }

    private static Uri Build(string template, string platform, int bitrate, string query = "", int page = 1, Track? track = null)
    {
        var url = template.Replace("{query}", Uri.EscapeDataString(query))
            .Replace("{source}", Uri.EscapeDataString(platform))
            .Replace("{page}", page.ToString(CultureInfo.InvariantCulture))
            .Replace("{count}", PageSize.ToString(CultureInfo.InvariantCulture))
            .Replace("{br}", bitrate.ToString(CultureInfo.InvariantCulture))
            .Replace("{id}", Uri.EscapeDataString(track?.Id ?? ""))
            .Replace("{lyricId}", Uri.EscapeDataString(track?.Online?.LyricId ?? ""))
            .Replace("{picId}", Uri.EscapeDataString(track?.Online?.PicId ?? ""));
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new InvalidDataException("无法生成请求地址，请检查音源设置。");
        return uri;
    }

    private static JsonDocument Parse(string text)
    {
        try { return JsonDocument.Parse(text.TrimStart('\uFEFF')); }
        catch (JsonException) { throw new InvalidDataException("音源未返回有效 JSON，请检查接口地址或稍后重试。"); }
    }

    private static string? Result(string text, string path)
    {
        if (path.Length == 0)
            return text.Trim();
        using var response = Parse(text);
        var value = Find(response.RootElement, path);
        return value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
    }

    private static JsonElement Find(JsonElement value, string path)
    {
        if (path.Length == 0) return value;
        foreach (var part in path.Split('.'))
        {
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(part, out var field))
                value = field;
            else if (value.ValueKind == JsonValueKind.Array && int.TryParse(part, out var index) && (uint)index < value.GetArrayLength())
                value = value[index];
            else
                return default;
        }
        return value;
    }

    private static string Field(JsonElement row, string path, int limit = 512)
    {
        if (path.Length == 0) return "";
        var field = Find(row, path);
        var text = field.ValueKind == JsonValueKind.Array
            ? string.Join(" / ", field.EnumerateArray().Take(32).Select(Scalar).Where(x => x.Length > 0))
            : Scalar(field);
        return text.Length > limit || text.Any(char.IsControl) ? "" : text.Trim();
    }

    private static string Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number => value.GetRawText(),
        _ => "",
    };
}

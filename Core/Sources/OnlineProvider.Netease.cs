using System.Globalization;
using System.Text.Json;

namespace DJstudio.Core.Sources;

public sealed partial class OnlineProvider
{
    private readonly bool builtInGd = (settings with { Name = "" }) == (OnlineSource.BuiltIn with { Name = "" });
    private long nextGdAttempt;
    public bool NeteaseFallbackActive => Environment.TickCount64 < Interlocked.Read(ref nextGdAttempt);

    // Only the built-in NetEase route can use the platform's public API. Never forward a
    // custom provider's query or switch services on a permission error or rate limit.
    private async Task<string?> RequestApiAsync(Uri uri, string platform, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!builtInGd || platform != "netease")
            return await http.GetTextAsync(uri, token).ConfigureAwait(false);
        if (NeteaseFallbackActive) return null;
        try
        {
            return await http.GetTextAsync(uri, token).ConfigureAwait(false);
        }
        catch (MusicHttp.MusicError ex) when (ex.StatusCode is 521 or 522 or 523 or 524)
        {
            token.ThrowIfCancellationRequested();
            // Share the outage window with queued playback, lyrics and artwork. No background polling.
            var wait = Math.Clamp(ex.RetryAfter?.TotalSeconds ?? 120, 120, 3600);
            Interlocked.Exchange(ref nextGdAttempt, Environment.TickCount64 + (long)(wait * 1000));
            return null;
        }
    }

    private async Task<JsonDocument> NeteaseAsync(string path, CancellationToken token)
    {
        var uri = new Uri("https://music.163.com/api/" + path);
        var text = await http.GetTextAsync(uri, token, neteaseFallback: true).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var response = Parse(text);
        if (Field(response.RootElement, "code") == "200") return response;
        response.Dispose();
        throw new InvalidDataException(I18n.T("netease.err_fallback_unavail"));
    }

    private async Task<SearchPage> SearchNeteaseAsync(string query, int bitrate, int page, CancellationToken token)
    {
        var offset = (page - 1) * PageSize;
        var path = $"cloudsearch/pc?s={Uri.EscapeDataString(query)}&type=1&offset={offset}&limit={PageSize}";
        using var response = await NeteaseAsync(path, token).ConfigureAwait(false);
        var result = Find(response.RootElement, "result");
        var songs = Find(result, "songs");
        var hasCount = int.TryParse(Field(result, "songCount"), out var count);
        var tracks = new List<Track>();
        var ids = new HashSet<string>();
        if (songs.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in songs.EnumerateArray().Take(PageSize))
            {
                token.ThrowIfCancellationRequested();
                var id = Field(item, "id");
                var title = Field(item, "name");
                if (title.Length == 0 || !ValidSongId(id) || !ids.Add(id)) continue;
                var artists = Find(item, "ar");
                var artist = artists.ValueKind == JsonValueKind.Array
                    ? string.Join(" / ", artists.EnumerateArray().Take(32).Select(a => Field(a, "name")).Where(a => a.Length > 0)) : "";
                var album = Field(item, "al.name");
                var detail = string.Join(" · ", new[] { artist, album }.Where(x => x.Length > 0));
                var picture = Field(item, "al.picUrl", 8192);
                var song = new OnlineSong("netease", bitrate, id) { CoverUrl = picture.Length == 0 ? null : picture };
                tracks.Add(new Track(Id, id, title, detail, song));
            }
        }
        if (tracks.Count == 0 && !(hasCount && count <= offset) &&
            (songs.ValueKind != JsonValueKind.Array || songs.GetArrayLength() > 0))
            throw new InvalidDataException(I18n.T("netease.err_fallback_list"));
        var more = tracks.Count > 0 && page < 1000 && (hasCount ? offset + PageSize < count : songs.GetArrayLength() >= PageSize);
        return new SearchPage(tracks, more) { UsedNeteaseFallback = true };
    }

    private static bool ValidSongId(string id) => long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0;

    private async Task<string> NeteaseAudioAsync(Track track, CancellationToken token)
    {
        if (!ValidSongId(track.Id)) throw new InvalidDataException(I18n.T("netease.err_bad_id"));
        var bitrate = Math.Clamp(track.Online!.Bitrate, 128, 999) * 1000;
        using var response = await NeteaseAsync($"song/enhance/player/url?ids=%5B{track.Id}%5D&br={bitrate}", token).ConfigureAwait(false);
        var item = Find(response.RootElement, "data.0");
        if (Field(item, "id") != track.Id || Field(item, "code") != "200" ||
            Find(item, "freeTrialInfo").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
            Field(item, "url", 8192) is not { Length: > 0 } url)
            throw new InvalidDataException(I18n.T(http.DirectNeteaseFallback
                ? "netease.err_no_url_direct"
                : "netease.err_no_url_proxy"));
        return SecureMediaUrl(url);
    }

    private static string SecureMediaUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "http" && uri.IsDefaultPort &&
        uri.IdnHost.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase)
            ? new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri : url;

    private async Task<string?> NeteaseLyricsAsync(Track track, CancellationToken token)
    {
        if (!ValidSongId(track.Id)) return null;
        using var response = await NeteaseAsync($"song/lyric?id={track.Id}&lv=-1&kv=-1&tv=-1", token).ConfigureAwait(false);
        var lyric = Find(response.RootElement, "lrc.lyric");
        return lyric.ValueKind == JsonValueKind.String ? lyric.GetString() : null;
    }

    private async Task<string?> NeteaseCoverAsync(Track track, CancellationToken token)
    {
        if (!ValidSongId(track.Id)) return null;
        using var response = await NeteaseAsync($"song/detail?ids=%5B{track.Id}%5D", token).ConfigureAwait(false);
        var item = Find(response.RootElement, "songs.0");
        return Field(item, "id") == track.Id ? Field(item, "album.picUrl", 8192) : null;
    }
}

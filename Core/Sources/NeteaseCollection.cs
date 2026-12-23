using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DJstudio.Core.Sources;

public enum NeteaseKind { Album, Playlist }

public sealed record NeteaseCollection(NeteaseKind Kind, string Id, string Name, Track[] Tracks, int Missing)
{
    private const int MaxTracks = 5000;
    private const int BatchSize = 100;

    // Parse the share text locally. Neither the pasted URL nor its extra parameters go on the wire.
    private static readonly Regex ShareLink = new(
        """(?:^|[\s<（(【「《》‘“”"'：:，,])(?:https?://)?(?:[ym]\.)?music\.163\.com/""" +
        @"(?:#/)?(?:m/|share/|my/m/music/)?(?<kind>album|playlist)(?:/(?<id>[0-9]+)(?:/[0-9]+)?)?/?" +
        """(?:\?(?<query>[a-z0-9_%&+=./~:-]+))?(?=$|[\s>（）()【】「」《》’”"'，。！,])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static async Task<NeteaseCollection> LoadAsync(MusicHttp http, NeteaseKind kind, string input, int bitrate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (actualKind, id) = Parse(kind, input);
        var album = actualKind == NeteaseKind.Album;
        var path = album ? $"album/{id}" : $"v6/playlist/detail?id={id}&n={BatchSize}&s=0";
        using var response = await RequestAsync(http, path, token).ConfigureAwait(false);
        var root = response.RootElement;
        var info = Field(root, album ? "album" : "playlist");
        if (info.ValueKind != JsonValueKind.Object || (info.TryGetProperty("id", out _) && SongId(info) != id) ||
            (!album && Text(info, "privacy") is not ("" or "0")))
            throw new InvalidDataException(I18n.T("netease.err_collection_empty"));

        var name = Text(info, "name");
        var songs = Field(info, album ? "songs" : "tracks");
        if (album && songs.ValueKind != JsonValueKind.Array) songs = Field(root, "songs");
        var ids = Field(info, "trackIds");
        var order = ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() > 0 ? ids : songs;
        if (order.ValueKind != JsonValueKind.Array || order.GetArrayLength() == 0)
            throw new InvalidDataException(I18n.T("netease.err_collection_no_tracks"));
        int.TryParse(Text(info, album ? "size" : "trackCount"), NumberStyles.None, CultureInfo.InvariantCulture, out var count);
        count = Math.Max(count, order.GetArrayLength());
        if (count > MaxTracks || (songs.ValueKind == JsonValueKind.Array && songs.GetArrayLength() > MaxTracks))
            throw new InvalidDataException(I18n.T("netease.err_collection_max", MaxTracks));

        // trackIds holds the playlist order even when tracks contains only the first page.
        // Preserve repeated positions, but fetch each missing ID just once.
        var positions = order.EnumerateArray().Select(SongId).ToArray();
        var missing = positions.OfType<string>().ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string, Track>(StringComparer.Ordinal);
        void ReadSongs(JsonElement rows)
        {
            if (rows.ValueKind != JsonValueKind.Array) return;
            foreach (var row in rows.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (SongId(row) is not { } key || !missing.Contains(key)) continue;
                var title = Text(row, "name");
                if (title.Length == 0) continue;
                found.Add(key, MakeTrack(row, key, title, bitrate, album ? info : default));
                missing.Remove(key);
            }
        }

        ReadSongs(songs);
        foreach (var batch in missing.ToArray().Chunk(BatchSize))
        {
            token.ThrowIfCancellationRequested();
            using var details = await RequestAsync(http, $"song/detail?ids=%5B{string.Join(',', batch)}%5D", token).ConfigureAwait(false);
            ReadSongs(Field(details.RootElement, "songs"));
        }
        token.ThrowIfCancellationRequested();
        var tracks = positions.OfType<string>().Where(found.ContainsKey).Select(key => found[key]).ToArray();
        if (tracks.Length == 0) throw new InvalidDataException(I18n.T("netease.err_collection_unreadable"));
        return new NeteaseCollection(actualKind, id, name.Length > 0 ? name : id, tracks, count - tracks.Length);
    }

    private static (NeteaseKind Kind, string Id) Parse(NeteaseKind kind, string input)
    {
        if (input is not { Length: > 0 and <= 4096 } || !Enum.IsDefined(kind)) throw InvalidInput();
        input = input.Trim();
        if (NumericId(input) is { } number) return (kind, number);
        var match = ShareLink.Match(input);
        if (!match.Success || match.NextMatch().Success) throw InvalidInput();
        var value = match.Groups["id"].Value;
        foreach (var pair in match.Groups["query"].Value.Split('&'))
        {
            if (!pair.StartsWith("id=", StringComparison.OrdinalIgnoreCase)) continue;
            if (value.Length > 0 || pair.Length == 3) throw InvalidInput();
            value = pair[3..];
        }
        var album = match.Groups["kind"].Value.Equals("album", StringComparison.OrdinalIgnoreCase);
        return (album ? NeteaseKind.Album : NeteaseKind.Playlist, NumericId(value) ?? throw InvalidInput());

        static ArgumentException InvalidInput() => new(I18n.T("netease.err_collection_input"));
    }

    private static string? NumericId(string value) => value.Length is > 0 and <= 19 && value.All(char.IsAsciiDigit) &&
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id.ToString(CultureInfo.InvariantCulture) : null;

    private static async Task<JsonDocument> RequestAsync(MusicHttp http, string path, CancellationToken token)
    {
        var uri = new Uri("https://music.163.com/api/" + path);
        var json = await http.GetTextAsync(uri, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        JsonDocument response;
        try { response = JsonDocument.Parse(json); }
        catch (JsonException) { throw new InvalidDataException(I18n.T("netease.err_collection_json")); }
        var code = Text(response.RootElement, "code");
        if (code == "200") return response;
        response.Dispose();
        var reason = int.TryParse(code, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var status)
            ? I18n.T("netease.err_code", status) : "";
        throw new InvalidDataException(I18n.T("netease.err_collection_read", reason));
    }

    private static Track MakeTrack(JsonElement row, string id, string title, int bitrate, JsonElement collection)
    {
        var artists = Field(row, "ar");
        if (artists.ValueKind != JsonValueKind.Array) artists = Field(row, "artists");
        var artist = artists.ValueKind == JsonValueKind.Array
            ? string.Join(" / ", artists.EnumerateArray().Take(32).Select(a => Text(a, "name")).Where(a => a.Length > 0)) : "";
        var album = Field(row, "al");
        if (album.ValueKind != JsonValueKind.Object) album = Field(row, "album");
        var name = Text(album, "name");
        if (name.Length == 0) name = Text(collection, "name");
        var detail = string.Join(" · ", new[] { artist, name }.Where(x => x.Length > 0));
        var song = new OnlineSong("netease", bitrate, id)
        {
            PicId = PictureId(album) ?? PictureId(collection),
            CoverUrl = Cover(album) ?? Cover(collection),
        };
        return new Track(OnlineSource.BuiltInId, id, title, detail, song);
    }

    private static string? PictureId(JsonElement album) => NumericId(Text(album, "pic_str")) ?? NumericId(Text(album, "picId_str"))
        ?? NumericId(Text(album, "pic")) ?? NumericId(Text(album, "picId"));

    private static string? Cover(JsonElement album) =>
        Uri.TryCreate(Text(album, "picUrl", 8192), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.IdnHost.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri : null;

    private static string? SongId(JsonElement row) => NumericId(row.ValueKind == JsonValueKind.Object ? Text(row, "id") : Scalar(row));

    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;

    private static string Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number => value.GetRawText(),
        _ => "",
    };

    private static string Text(JsonElement row, string key, int limit = 512)
    {
        var text = Scalar(Field(row, key));
        return text.Length > limit || text.Any(char.IsControl) ? "" : text.Trim();
    }
}

using System.Text.RegularExpressions;

namespace DJstudio.Core.Sources;

/// <summary>Declarative GET endpoints and dot-separated JSON paths. No executable source scripts.</summary>
public sealed record OnlineSource
{
    public const string BuiltInId = "gd";
    public const string GdInternationalSite = "https://music.gdstudio.xyz/";
    public const string GdDeveloperApi = "https://music-api.gdstudio.xyz/api.php";
    public static OnlineSource BuiltIn => new() { Id = BuiltInId, Name = "GD音乐台（国际版）", Endpoint = GdInternationalSite };
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool GdCompatible { get; set; } = true;
    public string Endpoint { get; set; } = GdDeveloperApi;
    public string Platform { get; set; } = "netease";
    public string SearchUrl { get; set; } = "";
    public string AudioUrl { get; set; } = "";
    public string LyricsUrl { get; set; } = "";
    public string ItemsPath { get; set; } = "";
    public string IdPath { get; set; } = "id";
    public string TitlePath { get; set; } = "name";
    public string ArtistPath { get; set; } = "artist";
    public string AlbumPath { get; set; } = "album";
    public string DirectUrlPath { get; set; } = "url";
    public string AudioPath { get; set; } = "url";
    public string LyricIdPath { get; set; } = "lyric_id";
    public string LyricsPath { get; set; } = "lyric";
    public string CoverPath { get; set; } = "";
    internal string? PictureUrl { get; private init; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Contains("##") || Name.Any(char.IsControl))
            throw new ArgumentException("请填写音源名称，不能包含连续的 # 或控制字符。");
        if (GdCompatible)
        {
            if (string.IsNullOrWhiteSpace(Platform))
                throw new ArgumentException("请填写平台代码，如 netease。");
            CheckTemplate(Endpoint, []);
            return;
        }
        CheckTemplate(SearchUrl, ["query", "source", "count", "page", "br"]);
        if (!SearchUrl.Contains("{query}", StringComparison.Ordinal))
            throw new ArgumentException("搜索地址需要包含 {query}。");
        if (string.IsNullOrWhiteSpace(IdPath) || string.IsNullOrWhiteSpace(TitlePath))
            throw new ArgumentException("请填写曲目 ID 和歌名字段路径。");
        if (AudioUrl.Length > 0)
        {
            CheckTemplate(AudioUrl, ["source", "id", "br"]);
            if (!AudioUrl.Contains("{id}", StringComparison.Ordinal))
                throw new ArgumentException("播放解析地址需要包含 {id}。");
        }
        else if (string.IsNullOrWhiteSpace(DirectUrlPath))
            throw new ArgumentException("请填写播放解析地址或搜索结果中的音频直链字段。");
        if (LyricsUrl.Length > 0)
        {
            CheckTemplate(LyricsUrl, ["source", "id", "lyricId"]);
            if (!LyricsUrl.Contains("{id}", StringComparison.Ordinal) && !LyricsUrl.Contains("{lyricId}", StringComparison.Ordinal))
                throw new ArgumentException("歌词地址需要包含 {lyricId} 或 {id}。");
        }
    }

    private static void CheckTemplate(string template, string[] allowed)
    {
        if (template.Length is 0 or > 4096 || template.Contains('#') || template.Contains('\\') || template.Any(char.IsWhiteSpace))
            throw new ArgumentException("接口地址不能为空或包含空格、反斜杠、#。");
        var start = template.IndexOf("://", StringComparison.Ordinal);
        var path = start < 0 ? -1 : template.IndexOfAny(['/', '?'], start + 3);
        var example = Regex.Replace(template, @"\{([a-zA-Z]+)\}", m =>
        {
            if (path < 0 || m.Index < path || !allowed.Contains(m.Groups[1].Value))
                throw new ArgumentException("占位符只能用于对应接口的路径或查询参数。");
            return "sample";
        });
        if (example.Contains('{') || example.Contains('}') || !Uri.TryCreate(example, UriKind.Absolute, out var uri))
            throw new ArgumentException("请检查接口地址和占位符。");
        MusicHttp.Validate(uri);
    }

    // The international site's own /api.php is for its web player. Plugins use the
    // developer API linked by the site. Don't rewrite third-party hosts, paths or queries.
    internal string ApiEndpoint => GdCompatible && Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.IsDefaultPort && uri.IdnHost == "music.gdstudio.xyz" &&
        uri.UserInfo.Length == 0 && uri.PathAndQuery is "/" or "/api.php" && uri.Fragment.Length == 0
        ? GdDeveloperApi : Endpoint;

    internal OnlineSource Expanded()
    {
        if (!GdCompatible)
            return this;
        var endpoint = ApiEndpoint;
        var prefix = endpoint + (endpoint.Contains('?') ? "&" : "?") + "types=";
        return new OnlineSource
        {
            Id = Id, Name = Name, Platform = Platform, Endpoint = endpoint,
            SearchUrl = prefix + "search&source={source}&name={query}&count={count}&pages={page}",
            AudioUrl = prefix + "url&source={source}&id={id}&br={br}",
            LyricsUrl = prefix + "lyric&source={source}&id={lyricId}",
            PictureUrl = prefix + "pic&source={source}&id={picId}&size=500",
        };
    }
}

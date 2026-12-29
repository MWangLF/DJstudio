using Dalamud.Configuration;
using DJstudio.Core.Sources;

namespace DJstudio;

public sealed record SavedNeteaseList(NeteaseKind Kind, string Id, string Name);

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; }
    public string Language { get; set; } = Core.I18n.Auto;
    public List<string> MusicFolders { get; set; } = [];
    public List<string> MusicFiles { get; set; } = [];
    public string MusicFolderView { get; set; } = LibraryFolders.All;
    public Dictionary<string, string[]> FolderOrders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string[] RecentOrder { get; set; } = [];
    public List<SavedNeteaseList> NeteaseLists { get; set; } = [];
    public string ScdPath { get; set; } = "";
    public string CustomTimelinePath { get; set; } = "";
    public int AudioIndex { get; set; }
    public int ActionId { get; set; }
    public bool Emote { get; set; }
    public Guid CollectionId { get; set; }
    public bool ScdLoop { get; set; } = true;
    public List<Core.Mods.ActionPreset> ActionPresets { get; set; } = [];
    public Guid ActiveActionPresetId { get; set; }
    public int QueueQuickTab { get; set; }
    public Core.Playback.PlayOrder? PlaybackOrder { get; set; }
    public bool PulsarBeefweb { get; set; }
    public bool PulsarBindAction { get; set; }
    public int BeefwebPort { get; set; } = 8880;
    public string BeefwebUser { get; set; } = "";
    public bool BeefwebSse { get; set; } = true;
    public int ScdAudioType { get; set; }
    public bool ScdOverrideVolume { get; set; }
    public float ScdVolume { get; set; } = 1.0f;
    public bool HonorificEnabled { get; set; }
    public bool IncludeLocalPreview { get; set; }
    public Core.Lyrics.CaptionMode TitleMode { get; set; } = Core.Lyrics.CaptionMode.Lyrics;
    public int LyricAdvanceMs { get; set; }
    public Dictionary<string, string> LyricFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> DownloadLyricKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string CommonLyricFile { get; set; } = "";
    public Core.Lyrics.LyricPreviewLayout LyricPreviewLayout { get; set; } = Core.Lyrics.LyricPreviewLayout.Standard;
    public Core.Lyrics.LyricPreviewStyle LyricPreviewStyle { get; set; } = Core.Lyrics.LyricPreviewStyle.AmbientVinyl;
    public bool FloatingLyricsEnabled { get; set; }
    public bool FloatingLyricsLocked { get; set; }
    public bool FloatingLyricsAlwaysOnTop { get; set; } = true;
    public string FloatingLyricsFont { get; set; } = "msyh";
    public int FloatingLyricsFontSize { get; set; } = 24;
    public Core.Lyrics.FloatingLyricWeight FloatingLyricsWeight { get; set; } = Core.Lyrics.FloatingLyricWeight.Regular;
    public Core.Lyrics.FloatingLyricOutline FloatingLyricsOutline { get; set; } = Core.Lyrics.FloatingLyricOutline.Outlined;
    public Core.Lyrics.FloatingLyricLineMode FloatingLyricsLineMode { get; set; } = Core.Lyrics.FloatingLyricLineMode.DualLine;
    public Core.Lyrics.FloatingLyricOrientation FloatingLyricsOrientation { get; set; } = Core.Lyrics.FloatingLyricOrientation.Horizontal;
    public Core.Lyrics.FloatingLyricAlignment FloatingLyricsAlignment { get; set; } = Core.Lyrics.FloatingLyricAlignment.Center;
    public Core.Lyrics.FloatingLyricColorPreset FloatingLyricsColorPreset { get; set; } = Core.Lyrics.FloatingLyricColorPreset.StudioPurple;
    public uint FloatingLyricsPlayedRgba { get; set; } = Core.Lyrics.FloatingLyricPalette.DefaultPlayedRgba;
    public uint FloatingLyricsUnplayedRgba { get; set; } = Core.Lyrics.FloatingLyricPalette.DefaultUnplayedRgba;
    public float? FloatingLyricsPosX { get; set; }
    public float? FloatingLyricsPosY { get; set; }
    public float? FloatingLyricsWidth { get; set; }
    public float? FloatingLyricsHeight { get; set; }

    internal string BindingKey(Track track) => track.Online == null && DownloadLyricKeys.TryGetValue(track.Id, out var key)
        ? key : track.LyricKey;
    public string? PublishedScd { get; set; }
    public int PublishedAudioIndex { get; set; }
    public string? PublishedSource { get; set; } // Legacy local path.
    public Track? PublishedTrack { get; set; }
    public List<OnlineSource> MusicSources { get; set; } = [];
    public string DefaultMusicSource { get; set; } = OnlineSource.BuiltInId;
    public string GdPlatform { get; set; } = "netease";
    public bool DirectNeteaseFallback { get; set; }
    public int OnlineBitrate { get; set; } = 128;
    public string MusicCacheFolder { get; set; } = "";
    public int MusicCacheLimit { get; set; } = 5;
    public int ScdCacheLimit { get; set; } = 10;
}

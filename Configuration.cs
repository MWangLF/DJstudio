using Dalamud.Configuration;
using DJstudio.Core.Sources;

namespace DJstudio;

public sealed record SavedNeteaseList(NeteaseKind Kind, string Id, string Name);

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; }
    public List<string> MusicFolders { get; set; } = [];
    public List<string> MusicFiles { get; set; } = [];
    public string MusicFolderView { get; set; } = LibraryFolders.All;
    public List<SavedNeteaseList> NeteaseLists { get; set; } = [];
    public string ScdPath { get; set; } = "";
    public string CustomTimelinePath { get; set; } = "";
    public int AudioIndex { get; set; }
    public int ActionId { get; set; }
    public bool Emote { get; set; }
    public Guid CollectionId { get; set; }
    public bool ScdLoop { get; set; }
    public int ScdAudioType { get; set; }
    public bool ScdOverrideVolume { get; set; }
    public float ScdVolume { get; set; } = 1.0f;
    public bool HonorificEnabled { get; set; }
    public bool IncludeLocalPreview { get; set; }
    public Core.Lyrics.CaptionMode TitleMode { get; set; } = Core.Lyrics.CaptionMode.Lyrics;
    public int LyricAdvanceMs { get; set; }
    public Dictionary<string, string> LyricFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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
}

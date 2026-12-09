using Dalamud.Configuration;

namespace DJstudio;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; }
    public List<string> MusicFolders { get; set; } = [];
    public List<string> MusicFiles { get; set; } = [];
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
}

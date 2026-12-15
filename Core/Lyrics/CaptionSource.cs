using DJstudio.Core.Playback;
using DJstudio.Core.Sources;

namespace DJstudio.Core.Lyrics;

public readonly record struct CaptionSource(Track Track, double? Seconds)
{
    public static CaptionSource? Select(PlaybackMode mode, bool includeLocalPreview, MusicTimeline? game,
        PlaybackClock? player, BeefwebSnapshot? beefweb)
    {
        if (mode == PlaybackMode.Pulsar)
        {
            // Beefweb supplies a validated local path only for a playing or paused local file.
            if (beefweb != null)
                return beefweb.Path is { Length: > 0 } path && !string.IsNullOrWhiteSpace(beefweb.Title)
                    ? new(new Track("local", path, beefweb.Title, ""), beefweb.Position) : null;
            return player == null ? null : new(player.Track, player.Seconds);
        }

        // CharacterMusic attaches Track only to the live voice matching the published file and Audio slot.
        if (game is { Track: { } track } voice) return new(track, voice.Position);
        return mode == PlaybackMode.Local && includeLocalPreview && player != null
            ? new(player.Track, player.Seconds) : null;
    }
}

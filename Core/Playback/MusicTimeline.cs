using DJstudio.Core.Audio;
using DJstudio.Core.Sources;

namespace DJstudio.Core.Playback;

/// <summary>Rebuilt from active local voices each frame, so stopped sounds and late results cannot linger.</summary>
public struct MusicFrame
{
    private MusicTimeline? selected;
    private int priority;
    public bool Ambiguous { get; private set; }
    public readonly MusicTimeline? Current => Ambiguous ? null : selected;

    public void Observe(string title, double elapsed, ScdTiming? timing, string? cuePath, short? cueFrame,
        int soundIndex, bool published, string? sourceFile = null, Track? track = null)
    {
        // A long track may outlive the animation that started it. Keep it above incidental effect cues.
        var longTrack = (timing?.Duration ?? elapsed) >= 5;
        if (!published && cuePath == null && !longTrack)
            return;
        var rank = published ? 4 : longTrack ? (cuePath != null ? 3 : 2) : 1;
        if (rank < priority)
            return;
        Ambiguous = rank == priority;
        priority = rank;
        var position = elapsed == 0 ? null : MusicTimeline.PositionAt(elapsed, timing);
        // Only the published SCD and Audio slot carry a DJstudio track. Other mods are timeline-only.
        selected = new MusicTimeline(title, position, timing, cuePath, cueFrame, soundIndex, sourceFile, published ? track : null);
    }
}

/// <summary>A single game voice observation. No UI clock or queue state drives the playhead.</summary>
public readonly record struct MusicTimeline(string Title, double? Position, ScdTiming? Timing,
    string? CuePath, short? CueFrame, int SoundIndex, string? SourceFile = null, Track? Track = null)
{
    public static double? PositionAt(double elapsed, ScdTiming? timing)
    {
        if (!double.IsFinite(elapsed) || elapsed < 0)
            return null;
        if (timing == null)
            return elapsed;
        if (timing is { LoopStart: double start, LoopEnd: double end } && end > start && elapsed >= end)
            return start + (elapsed - start) % (end - start);
        return Math.Min(elapsed, timing.Duration);
    }
}

using DJstudio.Core.Audio;

namespace DJstudio.Core.Playback;

// Instance is a monotonically assigned lifetime, not the reusable native pool slot.
public readonly record struct AnchoredVoice(long Instance, string File, double Elapsed, ScdTiming? Timing, bool Pending = false);

/// <summary>Consumes complete Framework frames. Only the native voice clock can establish the end of a song.</summary>
public sealed class AnchoredMonitor(string file, int audioIndex, long baseline, bool loop, bool manual,
    int expectedEmote, long startedAt)
{
    private const int StartTimeout = 15_000;
    private const int StableMs = 350;
    private const int ClockTimeout = 5_000;
    private readonly long start = startedAt;
    private long lastFrame = startedAt;
    private long? instance;
    private double elapsed;
    private double duration;
    private long lastProgress;
    private long? absentSince;
    private int absentFrames;
    private bool sawEmote;
    private long? otherEmoteSince;
    private long? endReached;
    private AnchoredOutcome? outcome;
    public bool Heard { get; private set; }
    public string? InterruptionReason { get; private set; }

    private AnchoredOutcome? Interrupt(string reason)
    {
        InterruptionReason = reason;
        return outcome = AnchoredOutcome.Interrupted;
    }

    public AnchoredOutcome? Observe(long now, ReadOnlySpan<AnchoredVoice> voices, int emote = 0, bool valid = true)
    {
        if (outcome != null) return outcome;
        if (!valid || now < lastFrame) return Interrupt("角色、区域或替换资源发生变化");
        var missedFrames = now - lastFrame > 2_000;
        lastFrame = now;

        // EmoteId can clear while a looping animation and its SCD continue. A different,
        // nonzero emote is positive evidence of replacement. Silence is checked separately.
        if (expectedEmote > 0 && emote == expectedEmote) sawEmote = true;
        if (sawEmote && emote != 0 && emote != expectedEmote)
        {
            otherEmoteSince ??= now;
            if (now - otherEmoteSince >= StableMs) return Interrupt("已切换到其他表情");
        }
        else otherEmoteSince = null;

        AnchoredVoice? match = null;
        var pending = false;
        foreach (var voice in voices)
        {
            if (voice.Instance <= baseline || !string.Equals(voice.File, file, StringComparison.OrdinalIgnoreCase))
                continue;
            if (voice.Pending)
            {
                pending = true;
                continue;
            }
            if (voice.Timing == null) return Interrupt("无法解析音轨时间");
            if (voice.Timing.AudioIndex != audioIndex) continue;
            if (match != null || instance != null && instance != voice.Instance)
                return Interrupt("音轨实例重复或已更换");
            match = voice;
        }

        if (match is not { } active)
        {
            if (instance == null)
                return !manual && now - start >= StartTimeout ? Interrupt("未检测到新音轨起播") : null;
            if (missedFrames) return Interrupt("采样中断后音轨已消失");
            absentSince ??= now;
            if (++absentFrames < 3 || now - absentSince < StableMs) return null;
            if (pending || otherEmoteSince != null) return Interrupt("音轨或表情正在更换");
            return Heard && !loop && elapsed >= duration - Math.Min(.5, duration * .1)
                ? outcome = AnchoredOutcome.Completed : Interrupt("音轨提前停止");
        }

        absentSince = null;
        absentFrames = 0;
        var timing = active.Timing!;
        if (!double.IsFinite(active.Elapsed) || active.Elapsed < 0 || !double.IsFinite(timing.Duration) ||
            timing.Duration <= 0 || (timing.LoopEnd != null) != loop)
            return Interrupt("音轨时钟或循环标记异常");
        if (instance == null)
        {
            instance = active.Instance;
            duration = timing.Duration;
            lastProgress = now;
        }
        else if (duration != timing.Duration || !loop && active.Elapsed < elapsed - .05)
            return Interrupt("音轨时长改变或时钟回退");
        else if (active.Elapsed > elapsed || loop && active.Elapsed < elapsed)
        {
            lastProgress = now;
            Heard = true;
        }
        elapsed = active.Elapsed;
        // Non-looping SCDs keep the sequencer alive after the last sample (KeyOff has
        // a 500 ms margin). The clock may clamp at duration or continue into that tail.
        if (Heard && !loop && elapsed >= duration && !pending && otherEmoteSince == null)
        {
            endReached ??= now;
            if (now - endReached >= StableMs) return outcome = AnchoredOutcome.Completed;
        }
        else endReached = null;
        if (now - lastProgress >= ClockTimeout) return Interrupt("音轨时钟停止推进");
        return null;
    }
}

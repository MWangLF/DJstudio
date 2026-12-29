using System.Numerics;
using DJstudio.Core.Sources;

namespace DJstudio.Core.Lyrics;

public enum FloatingLyricLineMode
{
    SingleLine = 0,
    DualLine = 1,
}

public enum FloatingLyricOrientation
{
    Horizontal = 0,
    Vertical = 1,
}

public enum FloatingLyricAlignment
{
    Center = 0,
    Near = 1,
    Far = 2,
}

public enum FloatingLyricWeight
{
    Regular = 0,
    Bold = 1,
}

public enum FloatingLyricOutline
{
    None = 0,
    Outlined = 1,
}

public enum FloatingLyricColorPreset
{
    Custom = 0,
    StudioPurple = 1,
    NeteaseRed = 2,
    SunsetGlow = 3,
    SweetPink = 4,
    SkyBlue = 5,
}

public readonly record struct FloatingLyricLines(
    string Primary,
    string Secondary,
    float PrimaryProgress,
    int ActiveIndex,
    bool HasSyncedLyrics);

public static class FloatingLyricPalette
{
    // Default DJstudio Brio Dark purple highlight + crisp ink white.
    public const uint DefaultPlayedRgba = 0xA897FFFFu;
    public const uint DefaultUnplayedRgba = 0xF4F4F8FFu;
    public const uint OutlineRgba = 0x12101BEBu;

    public static readonly int[] AllowedFontSizes = [16, 18, 20, 22, 24, 26, 28, 32, 36, 40, 48];

    public static string[] PresetNames() =>
    [
        I18n.T("floating.preset_custom"),
        I18n.T("floating.preset_djpurple"),
        I18n.T("floating.preset_crimson"),
        I18n.T("floating.preset_sunset"),
        I18n.T("floating.preset_pink"),
        I18n.T("floating.preset_blue"),
    ];

    public static (uint PlayedRgba, uint UnplayedRgba) GetPresetColors(FloatingLyricColorPreset preset) => preset switch
    {
        FloatingLyricColorPreset.NeteaseRed => (0xFF8282FFu, 0xF5F5F7FFu),
        FloatingLyricColorPreset.SunsetGlow => (0xFFB366FFu, 0xFFF5EBFFu),
        FloatingLyricColorPreset.SweetPink => (0xFF8EC7FFu, 0xFFF0F7FFu),
        FloatingLyricColorPreset.SkyBlue => (0x6BC8FFFFu, 0xEEF9FFFFu),
        _ => (DefaultPlayedRgba, DefaultUnplayedRgba),
    };

    public static Vector4 ToVector4(uint rgba) => new(
        ((rgba >> 24) & 0xFF) / 255f,
        ((rgba >> 16) & 0xFF) / 255f,
        ((rgba >> 8) & 0xFF) / 255f,
        (rgba & 0xFF) / 255f);

    public static uint FromVector4(Vector4 color)
    {
        var r = (uint)Math.Clamp((int)MathF.Round(color.X * 255f), 0, 255);
        var g = (uint)Math.Clamp((int)MathF.Round(color.Y * 255f), 0, 255);
        var b = (uint)Math.Clamp((int)MathF.Round(color.Z * 255f), 0, 255);
        var a = (uint)Math.Clamp((int)MathF.Round(color.W * 255f), 0, 255);
        return (r << 24) | (g << 16) | (b << 8) | a;
    }

    public static int ClampFontSize(int size)
    {
        var clamped = Math.Clamp(size, AllowedFontSizes[0], AllowedFontSizes[^1]);
        var best = AllowedFontSizes[0];
        var bestDiff = Math.Abs(clamped - best);
        for (var i = 1; i < AllowedFontSizes.Length; i++)
        {
            var diff = Math.Abs(clamped - AllowedFontSizes[i]);
            if (diff < bestDiff)
            {
                best = AllowedFontSizes[i];
                bestDiff = diff;
            }
        }
        return best;
    }

    public static int FontSizeIndex(int size)
    {
        var snapped = ClampFontSize(size);
        var idx = Array.IndexOf(AllowedFontSizes, snapped);
        return idx >= 0 ? idx : 4;
    }

    public static int StepFontSize(int currentSize, int stepDelta)
    {
        var idx = Math.Clamp(FontSizeIndex(currentSize) + stepDelta, 0, AllowedFontSizes.Length - 1);
        return AllowedFontSizes[idx];
    }
}

public static class FloatingLyricSync
{
    public static FloatingLyricLines ComputeDisplayLines(
        TimedLyrics? lyrics,
        double? positionSeconds,
        int advanceMs,
        string? fallbackTitle,
        bool dualLine)
    {
        if (lyrics is { Lines.Count: > 0 } && positionSeconds is double pos && double.IsFinite(pos))
        {
            var adjustedMs = pos * 1000.0 + advanceMs + lyrics.OffsetMs;
            var activeIdx = lyrics.IndexAt(pos, advanceMs);
            if (activeIdx >= 0)
            {
                var cur = lyrics.Lines[activeIdx];
                var nextText = dualLine && activeIdx + 1 < lyrics.Lines.Count ? lyrics.Lines[activeIdx + 1].Text : "";
                var spanMs = activeIdx + 1 < lyrics.Lines.Count
                    ? Math.Max(450.0, lyrics.Lines[activeIdx + 1].StartMs - cur.StartMs)
                    : 6000.0;
                var progress = (float)Math.Clamp((adjustedMs - cur.StartMs) / spanMs, 0.0, 1.0);
                return new(cur.Text, nextText, progress, activeIdx, HasSyncedLyrics: true);
            }

            // IndexAt returned -1: distinguish intro / leading blank / interlude (upcoming non-empty lines exist)
            // from outro (past the last lyric's window or trailing empty marker).
            var lines = lyrics.Lines;
            var low = 0;
            if (pos >= 0)
            {
                var time = Math.Round(pos * 1000.0) + lyrics.OffsetMs + advanceMs;
                var high = lines.Count;
                while (low < high)
                {
                    var mid = low + (high - low) / 2;
                    if (lines[mid].StartMs <= time) low = mid + 1;
                    else high = mid;
                }
            }

            var nextIdx = -1;
            for (var i = low; i < lines.Count; i++)
            {
                if (lines[i].Text.Length > 0)
                {
                    nextIdx = i;
                    break;
                }
            }
            if (nextIdx >= 0)
            {
                var first = lines[nextIdx].Text;
                var second = "";
                if (dualLine)
                {
                    for (var j = nextIdx + 1; j < lines.Count; j++)
                    {
                        if (lines[j].Text.Length > 0)
                        {
                            second = lines[j].Text;
                            break;
                        }
                    }
                }
                return new(first, second, 0f, -1, HasSyncedLyrics: true);
            }

            // Outro: fall back to the song title if available, otherwise keep the last non-empty line at full progress.
            if (!string.IsNullOrWhiteSpace(fallbackTitle))
                return new(fallbackTitle.Trim(), "", 1f, -1, HasSyncedLyrics: false);

            for (var i = lines.Count - 1; i >= 0; i--)
            {
                if (lines[i].Text.Length > 0)
                    return new(lines[i].Text, "", 1f, i, HasSyncedLyrics: true);
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackTitle))
            return new(fallbackTitle.Trim(), "", 1f, -1, HasSyncedLyrics: false);

        return new("", "", 0f, -1, HasSyncedLyrics: false);
    }

    public static FloatingLyricLines ComputeIdlePreviewLines(bool dualLine, bool locked) =>
        new(
            I18n.T("floating.idle_title"),
            dualLine ? I18n.T(locked ? "floating.idle_sub_locked" : "floating.idle_sub_unlocked") : "",
            0.55f,
            -1,
            HasSyncedLyrics: false);
}

public static class FloatingLyricGeometry
{
    /// <summary>
    /// Keeps user-placed coordinates intact even when part of the floating box extends off-screen,
    /// clamping only when the entire box would otherwise be lost outside the viewport.
    /// </summary>
    public static Vector2 ClampSavedPosition(Vector2 pos, Vector2 size, Vector2 vpPos, Vector2 vpSize, float scale = 1f)
    {
        if (vpSize.X <= 0f || vpSize.Y <= 0f) return pos;
        var minVisibleX = MathF.Min(32f * MathF.Max(0.5f, scale), size.X * 0.5f);
        var minVisibleY = MathF.Min(32f * MathF.Max(0.5f, scale), size.Y * 0.5f);
        var minX = vpPos.X - size.X + minVisibleX;
        var maxX = vpPos.X + vpSize.X - minVisibleX;
        var minY = vpPos.Y - size.Y + minVisibleY;
        var maxY = vpPos.Y + vpSize.Y - minVisibleY;
        return new(
            Math.Clamp(pos.X, minX, MathF.Max(minX, maxX)),
            Math.Clamp(pos.Y, minY, MathF.Max(minY, maxY)));
    }

    public static Vector2 ClampDefaultPosition(Vector2 pos, Vector2 size, Vector2 vpPos, Vector2 vpSize)
    {
        if (vpSize.X <= 0f || vpSize.Y <= 0f) return pos;
        return new(
            Math.Clamp(pos.X, vpPos.X + 4f, MathF.Max(vpPos.X + 4f, vpPos.X + vpSize.X - size.X - 4f)),
            Math.Clamp(pos.Y, vpPos.Y + 4f, MathF.Max(vpPos.Y + 4f, vpPos.Y + vpSize.Y - size.Y - 4f)));
    }

    public static RectF ComputeUnlockButtonRect(RectF winRect, Vector2 vpPos, Vector2 vpSize, float scale = 1f)
    {
        var btnW = MathF.Round(28 * scale);
        var btnH = MathF.Round(22 * scale);
        var x = MathF.Round(winRect.Min.X + (winRect.Size.X - btnW) * 0.5f);
        var y = MathF.Round(winRect.Min.Y + 6 * scale);
        if (vpSize.X > 0f && vpSize.Y > 0f)
        {
            x = Math.Clamp(x, vpPos.X + 4f, MathF.Max(vpPos.X + 4f, vpPos.X + vpSize.X - btnW - 4f));
            y = Math.Clamp(y, vpPos.Y + 4f, MathF.Max(vpPos.Y + 4f, vpPos.Y + vpSize.Y - btnH - 4f));
        }
        return new(new(x, y), new(x + btnW, y + btnH));
    }
}

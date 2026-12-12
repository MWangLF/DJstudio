using System.Globalization;

namespace DJstudio.Core.Lyrics;

public enum CaptionMode { Song, Lyrics, Both }

/// <summary>Honorific validates the entire title against a 32 UTF-16 code unit limit.</summary>
public sealed class SongCaption
{
    private const int Limit = 32;
    private readonly string name;
    private readonly string song;
    private readonly CaptionMode mode;
    private TimedLyrics.Line? current;
    private string[] pages = [];

    public SongCaption(string title, CaptionMode mode, bool stripArtist = true)
    {
        this.mode = mode;
        name = Clean(title);
        var separator = stripArtist ? name.LastIndexOf(" - ", StringComparison.Ordinal) : -1;
        if (separator >= 0 && separator + 3 < name.Length)
            name = name[(separator + 3)..].Trim();
        song = "♪ " + Shorten(name, Limit - 2);
    }

    public string Render(TimedLyrics? lyrics, double? seconds, int adjustmentMs)
    {
        if (mode == CaptionMode.Song || lyrics == null || seconds == null)
            return song;
        var (line, fraction) = lyrics.At(seconds.Value, adjustmentMs);
        if (line == null)
            return song;
        if (line != current)
        {
            current = line;
            var text = Clean(line.Text);
            var prefix = mode == CaptionMode.Both ? Shorten(name, Math.Clamp(Limit - text.Length - 3, 6, 14)) + " · " : "";
            var width = Limit - prefix.Length;
            var parts = new List<string>();
            while (text.Length > 0)
            {
                var length = Boundary(text, width);
                if (length > 0)
                    parts.Add(prefix + text[..length].TrimEnd());
                // Skip an indivisible text element that alone exceeds the available space.
                text = text[(length > 0 ? length : StringInfo.GetNextTextElementLength(text))..].TrimStart();
            }
            pages = parts.ToArray();
        }
        return pages.Length == 0 ? song : pages[Math.Min((int)(fraction * pages.Length), pages.Length - 1)];
    }

    private static string Clean(string value)
    {
        var text = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return new string(text.Where(c => !char.IsControl(c) && c != '\uFEFF').ToArray()).Trim();
    }

    private static string Shorten(string text, int limit)
        => text.Length <= limit ? text : text[..Boundary(text, limit - 1)].TrimEnd() + "…";

    private static int Boundary(string text, int limit)
    {
        if (text.Length <= limit)
            return text.Length;
        var index = 0;
        while (index < text.Length)
        {
            var next = index + StringInfo.GetNextTextElementLength(text.AsSpan(index));
            if (next > limit)
                break;
            index = next;
        }
        return index;
    }
}

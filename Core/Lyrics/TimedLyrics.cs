using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DJstudio.Core.Lyrics;

public sealed partial class TimedLyrics
{
    public sealed record Line(int StartMs, string Text);
    private readonly Line[] lines;
    private readonly int advanceMs;
    public IReadOnlyList<Line> Lines => lines;
    public int OffsetMs => advanceMs;

    private TimedLyrics(Line[] lines, int advanceMs)
    {
        this.lines = lines;
        this.advanceMs = advanceMs;
    }

    [GeneratedRegex(@"\[(?<m>[0-9]{1,4}):(?<s>[0-5][0-9])(?:[.:](?<f>[0-9]{1,3}))?\]")]
    private static partial Regex Stamp();

    [GeneratedRegex(@"<[0-9]{1,4}:[0-5][0-9](?:[.:][0-9]{1,3})?>")]
    private static partial Regex WordStamp();

    public static TimedLyrics Parse(string text)
    {
        var entries = new Dictionary<int, string>();
        var offset = 0;
        using var reader = new StringReader(text.TrimStart('\uFEFF'));
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (line.StartsWith("[offset:", StringComparison.OrdinalIgnoreCase) && line.EndsWith(']') &&
                int.TryParse(line.AsSpan(8, line.Length - 9), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
            {
                offset = ms;
                continue;
            }
            if (line.Length > 4096 || !line.StartsWith('['))
                continue;
            var stamps = Stamp().Matches(line);
            if (stamps.Count == 0 || stamps[0].Index != 0)
                continue;
            var words = WordStamp().Replace(line[(stamps[^1].Index + stamps[^1].Length)..], "").Trim();
            foreach (Match stamp in stamps)
            {
                var minutes = int.Parse(stamp.Groups["m"].Value, CultureInfo.InvariantCulture);
                var seconds = int.Parse(stamp.Groups["s"].Value, CultureInfo.InvariantCulture);
                var millis = int.Parse(stamp.Groups["f"].Value.PadRight(3, '0'), CultureInfo.InvariantCulture);
                var time = (minutes * 60 + seconds) * 1000 + millis;
                // Bilingual files often repeat the same timestamp. Prefer the first non-empty line.
                if (!entries.TryGetValue(time, out var previous) || previous.Length == 0)
                    entries[time] = words;
                if (entries.Count > 20_000)
                    throw new InvalidDataException(I18n.T("lyric.err_too_many_tags"));
            }
        }
        if (!entries.Values.Any(s => s.Length > 0))
            throw new InvalidDataException(I18n.T("lyric.err_no_timed_lines"));
        return new(entries.OrderBy(x => x.Key).Select(x => new Line(x.Key, x.Value)).ToArray(), offset);
    }

    public static bool TryParse(string text, out TimedLyrics? lyrics, out string? error)
    {
        try
        {
            lyrics = Parse(text ?? "");
            error = null;
            return true;
        }
        catch (InvalidDataException ex)
        {
            lyrics = null;
            error = ex.Message;
            return false;
        }
    }

    public int IndexAt(double seconds, int adjustmentMs)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
            return -1;
        var time = Math.Round(seconds * 1000) + advanceMs + adjustmentMs;
        var low = 0;
        var high = lines.Length;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (lines[mid].StartMs <= time) low = mid + 1;
            else high = mid;
        }
        if (low == 0 || lines[low - 1].Text.Length == 0)
            return -1;
        var index = low - 1;
        var current = lines[index];
        var end = low < lines.Length ? lines[low].StartMs : current.StartMs + 8000;
        return time < end ? index : -1;
    }

    public (Line? Line, double Fraction) At(double seconds, int adjustmentMs)
    {
        var index = IndexAt(seconds, adjustmentMs);
        if (index < 0)
            return default;
        var time = Math.Round(seconds * 1000) + advanceMs + adjustmentMs;
        var current = lines[index];
        var end = index + 1 < lines.Length ? lines[index + 1].StartMs : current.StartMs + 8000;
        return (current, (time - current.StartMs) / (end - current.StartMs));
    }

    public static async Task<TimedLyrics> LoadAsync(string path, CancellationToken token)
    {
        if (!path.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(I18n.T("lyric.err_need_lrc"));
        await using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024)
            throw new InvalidDataException(I18n.T("lyric.err_file_too_large"));
        var bytes = new byte[file.Length];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true), true);
        return Parse(reader.ReadToEnd());
    }
}

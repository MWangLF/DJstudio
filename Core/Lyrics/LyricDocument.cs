using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DJstudio.Core.Lyrics;

public sealed class LyricRow(int? timeMs, string text)
{
    public int? TimeMs { get; set; } = timeMs;
    public string Text { get; set; } = text ?? "";
}

/// <summary>Structured LRC document separating timestamps from lyric text for row-based editing.</summary>
public sealed partial class LyricDocument
{
    public List<string> HeaderTags { get; } = [];
    public List<LyricRow> Rows { get; } = [];

    [GeneratedRegex(@"\[(?<m>[0-9]{1,4}):(?<s>[0-5][0-9])(?:[.:](?<f>[0-9]{1,3}))?\]")]
    private static partial Regex StampRegex();

    [GeneratedRegex(@"^\[?(?<m>[0-9]{1,4}):(?<s>[0-5][0-9])(?:[.:](?<f>[0-9]{1,3}))?\]?$")]
    private static partial Regex InputStampRegex();

    [GeneratedRegex(@"^\[[A-Za-z][A-Za-z0-9_-]*:[^\]]*\]$")]
    private static partial Regex MetadataTagRegex();

    public int OffsetMs
    {
        get
        {
            var offset = 0;
            foreach (var tag in HeaderTags)
            {
                if (tag.StartsWith("[offset:", StringComparison.OrdinalIgnoreCase) && tag.EndsWith(']') &&
                    int.TryParse(tag.AsSpan(8, tag.Length - 9), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
                    offset = ms;
            }
            return offset;
        }
    }

    public static LyricDocument Parse(string text)
    {
        var doc = new LyricDocument();
        var normalized = LyricStorage.NormalizeLineEndings((text ?? "").TrimStart('\uFEFF'));
        var expandedMultiTag = false;
        using var reader = new StringReader(normalized);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith('['))
            {
                var stamps = StampRegex().Matches(line);
                if (stamps.Count > 0 && stamps[0].Index == 0)
                {
                    var leading = new List<Match>(stamps.Count);
                    var pos = 0;
                    foreach (Match m in stamps)
                    {
                        if (m.Index != pos) break;
                        leading.Add(m);
                        pos = m.Index + m.Length;
                    }
                    if (leading.Count > 1) expandedMultiTag = true;
                    var words = line[pos..].Trim();
                    foreach (var m in leading)
                        doc.Rows.Add(new LyricRow(ParseStampMs(m), words));
                    continue;
                }
                if (MetadataTagRegex().IsMatch(line))
                {
                    doc.HeaderTags.Add(line);
                    continue;
                }
            }

            doc.Rows.Add(new LyricRow(null, line));
        }
        if (expandedMultiTag)
            doc.SortByTimestamp();
        return doc;
    }

    public static LyricDocument FromPlainText(string text)
    {
        var doc = new LyricDocument();
        AppendPlainText(doc, text);
        return doc;
    }

    public static int AppendPlainText(LyricDocument doc, string text)
    {
        var normalized = LyricStorage.NormalizeLineEndings((text ?? "").TrimStart('\uFEFF'));
        var added = 0;
        using var reader = new StringReader(normalized);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            doc.Rows.Add(new LyricRow(null, line));
            added++;
        }
        return added;
    }

    public string ToLrc()
    {
        var sb = new StringBuilder();
        foreach (var tag in HeaderTags)
        {
            var trimmed = tag.Trim();
            if (trimmed.Length == 0) continue;
            sb.Append(trimmed).Append('\n');
        }
        foreach (var row in Rows)
        {
            var cleanText = (row.Text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (row.TimeMs is int ms)
            {
                sb.Append(LyricStorage.FormatTimestampMs(Math.Max(0, ms)));
                if (cleanText.Length > 0) sb.Append(cleanText);
                sb.Append('\n');
            }
            else if (cleanText.Length > 0)
            {
                sb.Append(cleanText).Append('\n');
            }
        }
        return sb.ToString();
    }

    public int TimedRowCount()
    {
        var count = 0;
        foreach (var row in Rows)
            if (row.TimeMs.HasValue) count++;
        return count;
    }

    public int MaxTimestampMs()
    {
        var max = 0;
        foreach (var row in Rows)
            if (row.TimeMs is int ms && ms > max) max = ms;
        return max;
    }

    public void ShiftAll(int deltaMs)
    {
        if (deltaMs == 0) return;
        foreach (var row in Rows)
            if (row.TimeMs is int ms)
                row.TimeMs = (int)Math.Clamp((long)ms + deltaMs, 0, int.MaxValue);
    }

    public void SortByTimestamp()
    {
        var indexed = new List<(int Index, LyricRow Row)>(Rows.Count);
        for (var i = 0; i < Rows.Count; i++) indexed.Add((i, Rows[i]));
        indexed.Sort((a, b) =>
        {
            var aHas = a.Row.TimeMs.HasValue;
            var bHas = b.Row.TimeMs.HasValue;
            if (aHas != bHas) return aHas ? -1 : 1;
            if (aHas && bHas)
            {
                var cmp = a.Row.TimeMs!.Value.CompareTo(b.Row.TimeMs!.Value);
                if (cmp != 0) return cmp;
            }
            return a.Index.CompareTo(b.Index);
        });
        Rows.Clear();
        foreach (var entry in indexed) Rows.Add(entry.Row);
    }

    /// <summary>Finds the active singing row index matching TimedLyrics semantics even when rows are unsorted.</summary>
    public int FindActiveRowIndex(double? seconds, int advanceMs)
    {
        if (seconds is not double s || !double.IsFinite(s) || s < 0) return -1;
        var time = Math.Round(s * 1000.0) + OffsetMs + advanceMs;
        var bestIndex = -1;
        var bestMs = int.MinValue;
        var nextHigherMs = int.MaxValue;

        for (var i = 0; i < Rows.Count; i++)
        {
            if (Rows[i].TimeMs is not int ms) continue;
            if (ms <= time)
            {
                var hasText = !string.IsNullOrWhiteSpace(Rows[i].Text);
                if (ms > bestMs || (ms == bestMs && bestIndex >= 0 && string.IsNullOrWhiteSpace(Rows[bestIndex].Text) && hasText))
                {
                    bestMs = ms;
                    bestIndex = i;
                }
            }
            else if (ms < nextHigherMs)
            {
                nextHigherMs = ms;
            }
        }

        if (bestIndex < 0 || string.IsNullOrWhiteSpace(Rows[bestIndex].Text))
            return -1;
        var endMs = nextHigherMs < int.MaxValue ? nextHigherMs : bestMs + 8000;
        return time < endMs ? bestIndex : -1;
    }

    public static string FormatSidebarTime(int? timeMs)
    {
        if (timeMs is not int ms) return "";
        if (ms < 0) ms = 0;
        var minutes = ms / 60_000;
        var seconds = (ms % 60_000) / 1000;
        var centiseconds = (ms % 1000) / 10;
        return string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{seconds:00}.{centiseconds:00}");
    }

    public static bool TryParseTimestampInput(string? input, out int? timeMs)
    {
        var trimmed = (input ?? "").Trim();
        if (trimmed.Length == 0 || trimmed is "--:--.--" or "--:--")
        {
            timeMs = null;
            return true;
        }
        var match = InputStampRegex().Match(trimmed);
        if (match.Success)
        {
            timeMs = ParseStampMs(match);
            return true;
        }
        if (double.TryParse(trimmed, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) &&
            double.IsFinite(seconds) && seconds >= 0 && seconds <= 600_000)
        {
            timeMs = (int)Math.Round(seconds * 1000.0);
            return true;
        }
        timeMs = null;
        return false;
    }

    private static int ParseStampMs(Match m)
    {
        var minutes = long.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
        var seconds = long.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);
        var frac = m.Groups["f"].Value;
        var millis = frac.Length == 0 ? 0L : long.Parse(frac.PadRight(3, '0'), CultureInfo.InvariantCulture);
        var total = (minutes * 60 + seconds) * 1000 + millis;
        return (int)Math.Clamp(total, 0, int.MaxValue);
    }
}

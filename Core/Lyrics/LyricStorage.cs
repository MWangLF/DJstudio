using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DJstudio.Core.Sources;

namespace DJstudio.Core.Lyrics;

public sealed record LyricFileEntry(string Path, string DisplayName, string Group, DateTime LastWriteUtc);

public static partial class LyricStorage
{
    public const int MaxBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8Strict = new(false, true);

    [GeneratedRegex(@"\[(?<m>[0-9]{1,4}):(?<s>[0-5][0-9])(?:[.:](?<f>[0-9]{1,3}))?\]")]
    private static partial Regex StampRegex();

    public static string SanitizeFileName(string name)
    {
        var raw = (name ?? "").Trim();
        if (raw.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase))
            raw = raw[..^4];
        var result = new StringBuilder();
        var budget = 120;
        foreach (var rune in raw.EnumerateRunes())
        {
            if ((budget -= rune.Utf8SequenceLength) < 0) break;
            if (Rune.IsControl(rune) || (rune.IsAscii && "<>:\"/\\|?*".Contains((char)rune.Value)))
                result.Append('_');
            else if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.Format)
                result.Append(rune.ToString());
        }
        var clean = result.ToString().Trim(' ', '.');
        if (clean.Length == 0) return I18n.T("lyric.untitled");
        var device = clean.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (device.Length == 4 && device[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(device[3])))
            return "_" + clean;
        return clean;
    }

    public static string ResolveSavePath(string storageFolder, string fileName)
    {
        if (string.IsNullOrWhiteSpace(storageFolder))
            throw new InvalidOperationException(I18n.T("lyric.err_need_folder"));
        var dir = Path.GetFullPath(MusicStorage.LyricsDirectory(storageFolder));
        var destination = Path.GetFullPath(Path.Combine(dir, SanitizeFileName(fileName) + ".lrc"));
        if (!IsPathUnderDirectory(dir, destination))
            throw new IOException(I18n.T("lyric.err_outside_dir"));
        return destination;
    }

    public static bool IsInsideLyricsDirectory(string storageFolder, string? path)
    {
        if (string.IsNullOrWhiteSpace(storageFolder) || string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var dir = Path.GetFullPath(MusicStorage.LyricsDirectory(storageFolder));
            var full = Path.GetFullPath(path);
            return IsPathUnderDirectory(dir, full);
        }
        catch (Exception) { return false; }
    }

    public static string LoadText(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(I18n.T("lyric.err_need_lrc"));
        var full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        if (!info.Exists) throw new FileNotFoundException(I18n.T("lyric.err_file_missing"), full);
        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException(I18n.T("lyric.err_symlink_or_dir"));
        if (info.Length > MaxBytes)
            throw new InvalidDataException(I18n.T("lyric.err_file_too_large"));
        var bytes = File.ReadAllBytes(full);
        using var reader = new StreamReader(new MemoryStream(bytes), Utf8Strict, detectEncodingFromByteOrderMarks: true);
        return NormalizeLineEndings(reader.ReadToEnd());
    }

    public static string Save(string storageFolder, string fileName, string content)
    {
        if (string.IsNullOrWhiteSpace(storageFolder))
            throw new InvalidOperationException(I18n.T("lyric.err_need_folder"));
        var normalized = NormalizeLineEndings(content ?? "");
        _ = TimedLyrics.Parse(normalized);
        var bytes = Utf8Strict.GetBytes(normalized);
        if (bytes.Length > MaxBytes)
            throw new InvalidDataException(I18n.T("lyric.err_content_too_large"));

        MusicStorage.EnsureLyricsDirectory(storageFolder);
        var dir = Path.GetFullPath(MusicStorage.LyricsDirectory(storageFolder));
        var destination = ResolveSavePath(storageFolder, fileName);
        if (File.Exists(destination) && (File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
            throw new IOException(I18n.T("lyric.err_target_symlink"));

        var temp = Path.Combine(dir, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            MusicStorage.CheckDirectory(dir);
            File.Move(temp, destination, overwrite: true);
            return destination;
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    public static IReadOnlyList<LyricFileEntry> ListDownloadedLyrics(string storageFolder)
    {
        if (string.IsNullOrWhiteSpace(storageFolder)) return [];
        var list = new List<LyricFileEntry>();
        ScanDirectory(MusicStorage.DownloadDirectory(storageFolder, true), I18n.T("lyric.group_gd"), stripDownloadSuffix: true, list);
        ScanDirectory(MusicStorage.DownloadDirectory(storageFolder, false), I18n.T("lyric.group_other"), stripDownloadSuffix: true, list);
        list.Sort((a, b) =>
        {
            var cmp = b.LastWriteUtc.CompareTo(a.LastWriteUtc);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        });
        return list;
    }

    public static IReadOnlyList<LyricFileEntry> ListSavedLyrics(string storageFolder)
    {
        if (string.IsNullOrWhiteSpace(storageFolder)) return [];
        var list = new List<LyricFileEntry>();
        ScanDirectory(MusicStorage.LyricsDirectory(storageFolder), I18n.T("lyric.group_saved"), stripDownloadSuffix: false, list);
        list.Sort((a, b) =>
        {
            var cmp = b.LastWriteUtc.CompareTo(a.LastWriteUtc);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        });
        return list;
    }

    public static string FormatTimestamp(double seconds)
    {
        var ms = !double.IsFinite(seconds) || seconds < 0 ? 0 : (long)Math.Round(seconds * 1000.0);
        return FormatTimestampMs(ms);
    }

    public static string FormatTimestampMs(long totalMs)
    {
        if (totalMs < 0) totalMs = 0;
        var minutes = totalMs / 60_000;
        var seconds = (totalMs % 60_000) / 1000;
        var centiseconds = (totalMs % 1000) / 10;
        return string.Create(CultureInfo.InvariantCulture, $"[{minutes:00}:{seconds:00}.{centiseconds:00}]");
    }

    public static string InsertTimestamp(string content, double seconds)
    {
        var normalized = NormalizeLineEndings(content ?? "");
        var stamp = FormatTimestamp(seconds);
        if (normalized.Length == 0 || normalized.EndsWith('\n'))
            return normalized + stamp;
        return normalized + "\n" + stamp;
    }

    public static string ShiftTimestamps(string content, int deltaMs)
    {
        var normalized = NormalizeLineEndings(content ?? "");
        if (deltaMs == 0 || normalized.Length == 0) return normalized;
        var lines = normalized.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var trimmed = raw.TrimStart();
            if (!trimmed.StartsWith('[')) continue;
            var matches = StampRegex().Matches(trimmed);
            if (matches.Count == 0 || matches[0].Index != 0) continue;

            var sb = new StringBuilder(raw.Length + 8);
            var pos = 0;
            foreach (Match m in matches)
            {
                if (m.Index != pos) break;
                var ms = ParseStampMs(m) + deltaMs;
                sb.Append(FormatTimestampMs(ms));
                pos = m.Index + m.Length;
            }
            sb.Append(trimmed.AsSpan(pos));
            lines[i] = sb.ToString();
        }
        return string.Join('\n', lines);
    }

    public static string SortByTimestamp(string content)
    {
        var normalized = NormalizeLineEndings(content ?? "");
        if (normalized.Length == 0) return normalized;
        var headers = new List<string>();
        var timed = new List<(long Ms, int Order, string Line)>();
        var lines = normalized.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;
            var matches = StampRegex().Matches(trimmed);
            if (matches.Count > 0 && matches[0].Index == 0)
                timed.Add((ParseStampMs(matches[0]), i, trimmed));
            else
                headers.Add(trimmed);
        }
        timed.Sort((a, b) =>
        {
            var cmp = a.Ms.CompareTo(b.Ms);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });
        var result = new List<string>(headers.Count + timed.Count);
        result.AddRange(headers);
        foreach (var entry in timed) result.Add(entry.Line);
        return string.Join('\n', result) + (result.Count > 0 ? "\n" : "");
    }

    public static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static long ParseStampMs(Match m)
    {
        var minutes = long.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
        var seconds = long.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);
        var frac = m.Groups["f"].Value;
        var millis = frac.Length == 0 ? 0L : long.Parse(frac.PadRight(3, '0'), CultureInfo.InvariantCulture);
        return (minutes * 60 + seconds) * 1000 + millis;
    }

    private static void ScanDirectory(string directory, string group, bool stripDownloadSuffix, List<LyricFileEntry> output)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
        try
        {
            var fullDir = Path.GetFullPath(directory);
            if ((File.GetAttributes(fullDir) & FileAttributes.ReparsePoint) != 0) return;
            foreach (var file in Directory.EnumerateFiles(fullDir, "*.lrc", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                    if (info.Length <= 0 || info.Length > MaxBytes) continue;
                    var stem = Path.GetFileNameWithoutExtension(file);
                    var display = stripDownloadSuffix ? MusicDownload.DisplayTitle(stem) : stem;
                    output.Add(new(info.FullName, display, group, info.LastWriteTimeUtc));
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
    }

    private static bool IsPathUnderDirectory(string directory, string candidate)
    {
        var prefix = directory.EndsWith(Path.DirectorySeparatorChar)
            ? directory
            : directory + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

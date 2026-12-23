using System.Buffers;
using System.Text.Json;
using DJstudio.Core.Audio;

namespace DJstudio.Core.Sources;

// Keep playlist identity even when two consecutive items point at the same file.
internal sealed record BeefwebTrack(string Source, string? Playlist, int Index)
{
    public static (BeefwebTrack?, BeefwebSnapshot) Parse(byte[] body)
    {
        using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        var player = json.RootElement.GetProperty("player");
        var state = player.GetProperty("playbackState").GetString();
        if (state == "stopped") return (null, new(null, "", "", false, 0, 0, 0, I18n.T("common.stopped")));
        if (state is not ("playing" or "paused")) throw new JsonException();
        var item = player.GetProperty("activeItem");
        var position = item.GetProperty("position").GetDouble();
        var duration = item.GetProperty("duration").GetDouble();
        if (!double.IsFinite(position) || !double.IsFinite(duration) || position < 0) throw new JsonException();
        duration = Math.Max(0, duration); // Streams may report an unknown length.
        if (duration > 0) position = Math.Min(position, duration);
        var columns = item.GetProperty("columns");
        var source = columns[0].GetString() ?? "";
        var path = LocalAudio(source);
        var artist = Label(columns[1].GetString());
        var title = Label(columns[2].GetString());
        if (title.Length == 0 && path != null) title = MusicDownload.DisplayTitle(Path.GetFileNameWithoutExtension(path));
        var playlist = item.TryGetProperty("playlistId", out var id) ? id.GetString() : null;
        var index = item.TryGetProperty("index", out var row) ? row.GetInt32() : -1;
        var playing = state == "playing";
        var status = path == null ? I18n.T("beefweb.unreadable") : I18n.T(playing ? "common.playing" : "common.paused");
        return (new(source, playlist, index), new(path, title, artist, playing, position, duration, 0, status));
    }

    private static string Label(string? text)
    {
        text = text?.Trim();
        if (text is null or "?" || text.Length > 512 || text.Any(char.IsControl) ||
            text.Contains("://") || Path.IsPathRooted(text)) return "";
        return text;
    }

    private static string? LocalAudio(string source)
    {
        try
        {
            if (source.Length is 0 or > 4096 || !Path.IsPathFullyQualified(source) || source.Any(char.IsControl) ||
                source.Contains('|') || source.StartsWith("//") || source.StartsWith('\\')) return null;
            var root = Path.GetPathRoot(source)!;
            if (OperatingSystem.IsWindows() && (root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':')) return null;
            if (!OperatingSystem.IsWindows() && source.Contains('\\')) return null;
            var parts = source[root.Length..].Split(['/', '\\']);
            if (parts.Length > 128 || parts.Any(UnsafePart)) return null;
            var extension = Path.GetExtension(source).ToLowerInvariant();
            if (extension == ".aif") extension = ".aiff";
            if (extension is not (".wav" or ".aiff" or ".mp3" or ".ogg" or ".flac" or ".m4a" or ".aac" or ".wma")) return null;
            if (OperatingSystem.IsWindows() && new DriveInfo(root).DriveType is not
                (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram)) return null;

            // Inspect ancestors from the drive down before opening anything through a link.
            // Win32 VIRTUAL, RECALL_ON_OPEN and RECALL_ON_DATA_ACCESS are absent from FileAttributes.
            const FileAttributes virtualFiles = (FileAttributes)(0x10000 | 0x40000 | 0x400000);
            const FileAttributes excluded = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline | virtualFiles;
            var path = Path.GetFullPath(source);
            var current = Path.GetPathRoot(path)!;
            foreach (var part in parts)
            {
                current = Path.Join(current, part);
                if ((File.GetAttributes(current) & excluded) != 0) return null;
            }
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 0 or > AudioDecoder.MaximumInputBytes) return null;
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return MatchesAudio(file, extension) ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    private static bool UnsafePart(string part)
    {
        if (part.Length == 0 || part[^1] is ' ' or '.' || part.Contains(':') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return true;
        if (!OperatingSystem.IsWindows()) return false;
        var name = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (name.Length == 4 && name[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(name[3]));
    }

    private static bool MatchesAudio(FileStream file, string extension)
    {
        const int limit = 64 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(limit);
        try
        {
            // Skip large cover art in ID3v2 without reading the entire file on every poll.
            Span<byte> tag = stackalloc byte[10];
            file.ReadExactly(tag);
            long start = 0;
            if (extension is ".mp3" or ".aac" && tag.StartsWith("ID3"u8))
            {
                foreach (var b in tag[6..])
                {
                    if (b >= 128) return false;
                    start = (start << 7) | b;
                }
                start += 10;
            }
            if (start >= file.Length) return false;
            file.Position = start;
            var count = (int)Math.Min(file.Length - start, limit);
            file.ReadExactly(buffer.AsSpan(0, count));
            var bytes = buffer.AsSpan(0, count);
            if (extension == ".aac")
            {
                if (count < 7 || bytes[0] != 0xff || (bytes[1] & 0xf6) != 0xf0 || (bytes[2] & 0x3c) >= 0x34) return false;
                var frameSize = ((bytes[3] & 3) << 11) | (bytes[4] << 3) | (bytes[5] >> 5);
                return frameSize > 7 && frameSize <= count;
            }
            if (extension == ".m4a" && file.Length > count && bytes[4..].StartsWith("ftyp"u8) && bytes.IndexOf("mdat"u8) >= 0)
            {
                // Some encoders put the audio handler in a trailing moov box.
                if (bytes.IndexOf("soun"u8) >= 0) return true;
                file.Position = file.Length - count;
                file.ReadExactly(bytes);
                return bytes.IndexOf("soun"u8) >= 0;
            }
            using var header = new MemoryStream(buffer, 0, count, false, true);
            return MusicHttp.AudioExtension(header) == extension;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}

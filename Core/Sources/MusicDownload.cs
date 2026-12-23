using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using DJstudio.Core.Lyrics;
using Microsoft.Win32.SafeHandles;

namespace DJstudio.Core.Sources;

public static class MusicDownload
{
    private static readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] Extensions = [".wav", ".aiff", ".ogg", ".flac", ".m4a", ".wma", ".mp3"];

    // A provider may change the displayed title or artist. Only the generated suffix is stable.
    private static string Suffix(Track track) =>
        FormattableString.Invariant($" [{track.Online!.Bitrate}-{track.LyricKey[^20..]}]");

    /// <summary>Read-only lookup for double-click playback. Never creates folders or contacts the source.</summary>
    public static string? FindExisting(Track track, string folder, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (track.Online == null || string.IsNullOrWhiteSpace(track.Id) || string.IsNullOrWhiteSpace(folder)) return null;
        var directory = MusicStorage.DownloadDirectory(folder, track.SourceId == OnlineSource.BuiltInId);
        if (!Path.IsPathFullyQualified(directory) || directory.StartsWith('\\') || directory.StartsWith("//", StringComparison.Ordinal))
            throw new IOException(I18n.T("download.err_need_dir"));
        directory = Path.GetFullPath(directory);
        var root = Path.GetPathRoot(directory)!;
        if (OperatingSystem.IsWindows() && (root.Length != 3 || !char.IsAsciiLetter(root[0]) ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)))
            throw new IOException(I18n.T("download.err_need_dir"));

        // Check from the volume down, including ancestors of the user-selected folder.
        const FileAttributes excluded = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline |
            (FileAttributes)(0x10000 | 0x40000 | 0x400000); // Virtual and recall-on-access placeholders.
        var current = root;
        try
        {
            foreach (var part in directory[root.Length..].Split(Path.DirectorySeparatorChar))
            {
                current = Path.Join(current, part);
                if ((File.GetAttributes(current) & (FileAttributes.Directory | excluded)) != FileAttributes.Directory)
                    throw new IOException(I18n.T("download.err_dir_link"));
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException) { return null; }

        var suffix = Suffix(track);
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            token.ThrowIfCancellationRequested();
            var stem = Path.GetFileNameWithoutExtension(path.AsSpan());
            if (stem.Length <= suffix.Length || !stem.EndsWith(suffix, StringComparison.Ordinal)) continue;
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (!Extensions.Contains(extension)) continue;
            try
            {
                var file = new FileInfo(path);
                if ((file.Attributes & excluded) != 0 || file.Length is <= 0 or > MusicHttp.AudioLimit) continue;
                using var input = file.OpenRead();
                if (OperatingSystem.IsWindows() && (!GetFileInformationByHandleEx(input.SafeFileHandle, 1,
                    out var info, Marshal.SizeOf<FileStandardInfo>()) || info.NumberOfLinks != 1)) continue;
                if (MatchesAudio(input, extension)) return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MusicHttp.MusicError)
            { /* A broken or unreadable candidate must not hide another valid download. */ }
        }
        return null;
    }

    // FileStandardInfo (1) also identifies hard links, which have no ReparsePoint attribute.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, out FileStandardInfo info, int size);

    private static bool MatchesAudio(FileStream input, string extension)
    {
        // Skip a potentially large ID3 cover, and include trailing M4A metadata without loading the song.
        if (extension == ".mp3")
        {
            Span<byte> tag = stackalloc byte[10];
            input.ReadExactly(tag);
            input.Position = 0;
            if (tag.StartsWith("ID3"u8))
            {
                var size = 0;
                foreach (var b in tag[6..])
                {
                    if (b >= 128) return false;
                    size = (size << 7) | b;
                }
                if (size + 10 >= input.Length) return false;
                input.Position = size + 10;
            }
        }
        const int limit = 64 * 1024;
        var head = (int)Math.Min(input.Length - input.Position, limit);
        var tail = extension == ".m4a" ? (int)Math.Min(input.Length - head, limit) : 0;
        var bytes = new byte[head + tail];
        input.ReadExactly(bytes.AsSpan(0, head));
        if (tail > 0)
        {
            input.Position = input.Length - tail;
            input.ReadExactly(bytes.AsSpan(head));
        }
        using var sample = new MemoryStream(bytes, 0, bytes.Length, false, true);
        return MusicHttp.AudioExtension(sample) == extension;
    }

    /// <summary>Save one explicitly requested, authorized recording. Existing files are never replaced.</summary>
    public static async Task<string> SaveAsync(TrackSources sources, Track track, string folder, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (track.Online == null || string.IsNullOrWhiteSpace(track.Id))
            throw new InvalidOperationException(I18n.T("download.err_online_only"));
        var source = sources.Online(track.SourceId);
        var gd = track.SourceId == OnlineSource.BuiltInId;
        MusicStorage.EnsureDirectory(folder, gd);
        var directory = Path.GetFullPath(MusicStorage.DownloadDirectory(folder, gd));
        var stem = Path.Combine(directory, FileName(track));
        if (!Active.TryAdd(stem, 0)) throw new InvalidOperationException(I18n.T("download.err_busy"));
        string? saved = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (Extensions.Any(ext => File.Exists(stem + ext)))
                throw new IOException(I18n.T("download.err_exists"));

            bool embedded;
            await using (var audio = await sources.Cache.TryOpenCachedAsync(source, track, token).ConfigureAwait(false)
                ?? await source.OpenAudioAsync(track, token).ConfigureAwait(false))
            {
                var path = stem + MusicHttp.AudioExtension(audio);
                await CommitAsync(path, output => audio.CopyToAsync(output, token)).ConfigureAwait(false);
                saved = path;
                embedded = CoverArt.ReadEmbedded(audio, token) != null;
            }

            try
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(stem + ".lrc") && await sources.GetLyricsAsync(track, token).ConfigureAwait(false) is { } text &&
                    Encoding.UTF8.GetByteCount(text) <= 1024 * 1024 && !HasLink(text))
                {
                    _ = TimedLyrics.Parse(text);
                    await CommitAsync(stem + ".lrc", output => output.WriteAsync(Encoding.UTF8.GetBytes(text), token).AsTask()).ConfigureAwait(false);
                }
            }
            catch (Exception) when (!token.IsCancellationRequested) { /* Still try the cover. */ }

            if (!embedded && !File.Exists(stem + ".jpg") && !File.Exists(stem + ".jpeg") && !File.Exists(stem + ".png") &&
                await sources.GetOnlineCoverAsync(track, token).ConfigureAwait(false) is { } image && CoverArt.IsSupported(image))
            {
                var extension = image[0] == 0xff ? ".jpg" : ".png";
                await CommitAsync(stem + extension, output => output.WriteAsync(image, token).AsTask()).ConfigureAwait(false);
            }
            return saved;
        }
        // After the atomic move, report the song even if cleanup, optional metadata or cancellation interrupts us.
        catch (Exception) when (saved != null) { return saved; }
        finally { Active.TryRemove(stem, out _); }

        async Task CommitAsync(string destination, Func<FileStream, Task> write)
        {
            token.ThrowIfCancellationRequested();
            MusicStorage.EnsureDirectory(folder, gd);
            var temp = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
            var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            try
            {
                await using (output) await write(output).ConfigureAwait(false);
                MusicStorage.EnsureDirectory(folder, gd);
                token.ThrowIfCancellationRequested();
                File.Move(temp, destination);
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
    }

    private const string DownloadSuffix = @"(?<=.) \[(?:0|-?[1-9][0-9]{0,9})-([0-9A-F]{20})\]\z";

    internal static string DisplayTitle(string stem) => Regex.Replace(stem, DownloadSuffix, "");

    // The download suffix identifies the recording even after a rescan or a quality change.
    internal static string RecordingKey(Track track)
    {
        if (track.Online != null) return "online:" + track.LyricKey[^20..];
        var suffix = Regex.Match(Path.GetFileNameWithoutExtension(track.Id), DownloadSuffix, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return suffix.Success ? "online:" + suffix.Groups[1].Value : track.SourceId + "\0" + track.Id;
    }

    private static string FileName(Track track)
    {
        var artist = Clean(track.Detail.Split(" · ", 2)[0], 72);
        var title = Clean(track.Title, 114);
        if (title.Length == 0) title = I18n.T("download.untitled");
        var name = artist.Length == 0 ? title : $"{artist} - {title}";
        // LyricKey already hashes the provider, platform and recording ID without expiring URLs.
        return name + Suffix(track);
    }

    private static bool HasLink(string text) => text.Contains("://", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal);

    private static string Clean(string text, int byteLimit)
    {
        if (HasLink(text)) return "";
        var result = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if ((byteLimit -= rune.Utf8SequenceLength) < 0) break;
            if (Rune.IsControl(rune) || rune.IsAscii && "<>:\"/\\|?*".Contains((char)rune.Value)) result.Append('_');
            else if (Rune.GetUnicodeCategory(rune) != System.Globalization.UnicodeCategory.Format) result.Append(rune.ToString());
        }
        var name = result.ToString().Trim(' ', '.');
        var device = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            device.Length == 4 && device[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(device[3]))
            return "_" + name;
        return name;
    }
}

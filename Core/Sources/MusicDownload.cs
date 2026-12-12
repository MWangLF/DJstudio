using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using DJstudio.Core.Lyrics;

namespace DJstudio.Core.Sources;

public static class MusicDownload
{
    private static readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] Extensions = [".wav", ".aiff", ".ogg", ".flac", ".m4a", ".wma", ".mp3"];

    /// <summary>Save one explicitly requested, authorized recording. Existing files are never replaced.</summary>
    public static async Task<string> SaveAsync(TrackSources sources, Track track, string folder, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (track.Online == null || string.IsNullOrWhiteSpace(track.Id))
            throw new InvalidOperationException("请选择联网歌曲。");
        var source = sources.Online(track.SourceId);
        var gd = track.SourceId == OnlineSource.BuiltInId;
        MusicStorage.EnsureDirectory(folder, gd);
        var directory = Path.GetFullPath(MusicStorage.DownloadDirectory(folder, gd));
        var stem = Path.Combine(directory, FileName(track));
        if (!Active.TryAdd(stem, 0)) throw new InvalidOperationException("这首歌曲正在保存中。");
        string? saved = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (Extensions.Any(ext => File.Exists(stem + ext)))
                throw new IOException("下载目录中已有同名歌曲，请先检查已有文件。");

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

    internal static string DisplayTitle(string stem) =>
        Regex.Replace(stem, @"(?<=.) \[(?:0|-?[1-9][0-9]{0,9})-[0-9A-F]{20}\]\z", "");

    private static string FileName(Track track)
    {
        var artist = Clean(track.Detail.Split(" · ", 2)[0], 72);
        var title = Clean(track.Title, 114);
        if (title.Length == 0) title = "未命名";
        var name = artist.Length == 0 ? title : $"{artist} - {title}";
        // LyricKey already hashes the provider, platform and recording ID without expiring URLs.
        return FormattableString.Invariant($"{name} [{track.Online!.Bitrate}-{track.LyricKey[^20..]}]");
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

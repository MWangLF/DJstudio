using System.Text;
using DJstudio.Core.Sources;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class CoverArtTests
{
    // Real 2 x 3 images, independent of platform image codecs.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAADCAIAAAA2iEnWAAAAFElEQVR42mNkaGhgYGBgYmBgQFAAEtQBBul0G8oAAAAASUVORK5CYII=");
    private static readonly byte[] Jpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/" +
        "2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAADAAIDASIAAhEBAxEB/" +
        "8QAFQABAQAAAAAAAAAAAAAAAAAAAAb/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/8QAFQEBAQAAAAAAAAAAAAAAAAAABQb/xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oADAMBAAIRAxEAPwCZAKIZ/9k=");

    public static void Run()
    {
        Require(CoverArt.IsSupported(Png) && CoverArt.IsSupported(Jpeg), "real PNG and JPEG");
        var bigPng = Png.ToArray();
        WriteInt32BigEndian(bigPng.AsSpan(16), 65536);
        var bigJpeg = Jpeg.ToArray();
        bigJpeg[Array.IndexOf(bigJpeg, (byte)0xc0) + 4] = 0x7f;
        var oversized = new byte[4 * 1024 * 1024 + 1];
        Png.CopyTo(oversized, 0);
        foreach (var invalid in new[] { bigPng, bigJpeg, oversized, Png[..^8], Jpeg[..^2], "GIF89a"u8.ToArray() })
            Require(!CoverArt.IsSupported(invalid), "invalid, oversized or truncated image");

        byte[] frames = [.. Apic(Png, 4, 3), .. Apic(Jpeg, 3, 3)];
        var mp3 = Id3(frames, 3);
        Check(mp3, Jpeg, "ID3v2.3 front preferred over back");
        Check(Id3(Apic(Jpeg, 3, 4), 4), Jpeg, "ID3v2.4 syncsafe size and UTF-16 description");
        Check(Id3(Apic(Png, 0, 3), 3), Png, "unspecified picture fallback");
        byte[] pic = [0, .. "PNG"u8, 3, 0, .. Png];
        Check(Id3([.. "PIC"u8, .. Big(pic.Length)[1..], .. pic], 2), Png, "ID3v2.2 PIC");
        var escaped = Id3(frames.SelectMany(b => b == 0xff ? new byte[] { b, 0 } : [b]).ToArray(), 3);
        escaped[5] = 0x80;
        Check(escaped, Jpeg, "tag-level unsynchronisation");
        Check(Id3(Apic(oversized, 3, 3), 3), null, "embedded size limit");
        Check([.. "ID3"u8, 3, 0, 0, 127, 127, 127, 127], null, "untrusted tag size");
        Check([.. "ID3"u8, 4, 0, 0, 128, 0, 0, 1, 0], null, "invalid syncsafe byte");

        var picture = Picture(Png);
        byte[] flac = [.. "fLaC"u8, 0, 0, 0, 34, .. new byte[34], 0x86, .. Big(picture.Length)[1..], .. picture];
        Check(flac, Png, "FLAC PICTURE after STREAMINFO");
        byte[] broken = [.. "fLaC"u8, 6, 0, 0, 32, .. Big(3), .. Big(int.MaxValue), .. new byte[24]];
        Check(broken, null, "bad FLAC MIME length");
        Check([.. flac[..42], .. broken[4..], .. flac[42..]], Png, "skip broken PICTURE before a good one");

        var covr = Box("covr", Box("data", [.. Big(13), .. Big(0), .. Jpeg]));
        var meta = Box("meta", [.. Big(0), .. Box("ilst", covr)]);
        byte[] m4a = [.. Box("ftyp", "M4A "u8.ToArray()), .. Box("mdat", new byte[80]), .. Box("moov", Box("udta", meta))];
        Check(m4a, Jpeg, "M4A cover after media");
        Check([.. Big(1), .. "moov"u8, .. Big(int.MaxValue), .. Big(-1)], null, "invalid large box");
        Check(Box("moov", [.. Big(4), .. "udta"u8]), null, "box smaller than header");

        var ogg = Ogg("metadata_block_picture", Picture(Jpeg), false);
        Check(ogg, Jpeg, "Vorbis base64 picture across pages");
        Check(Ogg("COVERART", Png, true), Png, "Opus legacy cover");
        Check(Ogg("COVERART", bigPng, false), null, "image dimensions override tag metadata");
        foreach (var encoded in new[] { mp3, flac, m4a, ogg })
            for (var length = 0; length < encoded.Length; length++)
                Check(encoded[..length], null, "truncated metadata");

        Local(mp3, oversized);
        using var source = new CancellationTokenSource();
        using var interrupted = new Interrupted(mp3, source) { Position = 6 };
        Cancelled(() => CoverArt.ReadEmbedded(interrupted, source.Token));
        Require(interrupted.CanRead && interrupted.Position == 6, "cancelled read restores caller position");
        Cancelled(() => CoverArt.ReadLocal("missing.mp3", source.Token));
        using var pipe = new Pipe(mp3);
        Require(CoverArt.ReadEmbedded(pipe, default) == null && pipe.ReadByte() == 'I', "non-seekable stream untouched");
        Console.WriteLine("PASS: local and embedded cover art, formats, bounds, cancellation and stream ownership");
    }

    private static void Local(byte[] mp3, byte[] oversized)
    {
        var folder = Directory.CreateTempSubdirectory("DJstudio-art-");
        try
        {
            var path = Path.Combine(folder.FullName, "test.track.mp3");
            var custom = Path.ChangeExtension(path, ".png");
            File.WriteAllBytes(path, mp3);
            File.WriteAllBytes(custom, Png);
            File.WriteAllBytes(Path.Combine(folder.FullName, "cover.jpeg"), Png);
            File.WriteAllBytes(Path.Combine(folder.FullName, "folder.jpg"), Jpeg);
            Require(CoverArt.ReadLocal(path, default).AsSpan().SequenceEqual(Png), "custom before embedded");
            File.WriteAllBytes(custom, oversized);
            Require(CoverArt.ReadLocal(path, default).AsSpan().SequenceEqual(Jpeg), "embedded before generic");
            File.WriteAllBytes(path, [0]);
            Require(CoverArt.ReadLocal(path, default).AsSpan().SequenceEqual(Png), "cover fallback");
            File.WriteAllBytes(Path.Combine(folder.FullName, "cover.jpeg"), [0]);
            Require(CoverArt.ReadLocal(path, default).AsSpan().SequenceEqual(Jpeg), "folder fallback");
        }
        finally { folder.Delete(true); }
    }

    private static void Check(byte[] bytes, byte[]? expected, string message)
    {
        using var input = new MemoryStream(bytes, writable: false) { Position = 3 };
        var result = CoverArt.ReadEmbedded(input, default);
        Require(expected == null ? result == null : result.AsSpan().SequenceEqual(expected), message);
        Require(input.CanRead && input.Position == 3, "stream ownership and position");
    }

    private static byte[] Big(int size) => [(byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size];
    private static byte[] Sync(int size) => [(byte)(size >> 21), (byte)(size >> 14 & 127), (byte)(size >> 7 & 127), (byte)(size & 127)];
    private static byte[] Id3(byte[] frames, byte version) => [.. "ID3"u8, version, 0, 0, .. Sync(frames.Length), .. frames];

    private static byte[] Apic(byte[] image, byte type, int version)
    {
        var mime = image[0] == 0xff ? "image/jpeg" : "image/png";
        byte[] data = [1, .. Encoding.ASCII.GetBytes(mime), 0, type, 0xff, 0xfe, 65, 0, 0, 0, .. image];
        return [.. "APIC"u8, .. (version == 4 ? Sync(data.Length) : Big(data.Length)), 0, 0, .. data];
    }

    private static byte[] Picture(byte[] image)
    {
        var mime = Encoding.ASCII.GetBytes(image[0] == 0xff ? "image/jpeg" : "image/png");
        return [.. Big(3), .. Big(mime.Length), .. mime, .. Big(0), .. Big(2), .. Big(3), .. Big(24), .. Big(0), .. Big(image.Length), .. image];
    }

    private static byte[] Box(string type, byte[] data) => [.. Big(data.Length + 8), .. Encoding.ASCII.GetBytes(type), .. data];

    private static byte[] Ogg(string key, byte[] value, bool opus)
    {
        static byte[] Page(byte number, byte flags, byte[] data) =>
            [.. "OggS"u8, 0, flags, .. new byte[12], number, .. new byte[7], 1, (byte)data.Length, .. data];
        var field = Encoding.ASCII.GetBytes(key + "=" + Convert.ToBase64String(value));
        var signature = Encoding.ASCII.GetBytes(opus ? "OpusTags" : "\x03vorbis");
        byte[] comments = [.. signature, .. Big(0), 1, 0, 0, 0, .. BitConverter.GetBytes(field.Length), .. field, 1];
        var pages = new List<byte>(Page(0, 2, Encoding.ASCII.GetBytes(opus ? "OpusHead" : "\x01vorbis")));
        for (var i = 0; i <= comments.Length; i += 255)
            pages.AddRange(Page((byte)(1 + i / 255), (byte)(i == 0 ? 0 : 1), comments[i..Math.Min(i + 255, comments.Length)]));
        return pages.ToArray();
    }

    private sealed class Pipe(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class Interrupted(byte[] bytes, CancellationTokenSource source) : MemoryStream(bytes)
    {
        public override int Read(Span<byte> buffer)
        {
            var count = base.Read(buffer[..1]);
            source.Cancel();
            return count;
        }
    }

    private static void Cancelled(Action read)
    {
        try { read(); }
        catch (OperationCanceledException) { return; }
        throw new Exception("cover cancellation was ignored");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception("Cover art: " + message);
    }
}

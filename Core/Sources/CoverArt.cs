using System.Buffers;
using System.Buffers.Text;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace DJstudio.Core.Sources;

public static class CoverArt
{
    private const int MaxImage = 4 * 1024 * 1024;
    private const int MaxSide = 4096;
    private static readonly string[] Extensions = [".jpg", ".jpeg", ".png"];
    private static readonly string[] CommonNames = ["cover", "folder", "front", "album", "albumart"];

    public static byte[]? ReadLocal(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(full);
            if (directory == null) return null;
            if (Sidecar(directory, Path.GetFileNameWithoutExtension(full), token) is { } custom) return custom;
            try
            {
                using var audio = File.OpenRead(full);
                if (ReadEmbedded(audio, token) is { } embedded) return embedded;
            }
            catch (Exception e) when (Unavailable(e)) { }

            foreach (var name in CommonNames)
                if (Sidecar(directory, name, token) is { } image) return image;
        }
        catch (Exception e) when (Unavailable(e)) { }
        token.ThrowIfCancellationRequested();
        return null;
    }

    private static byte[]? Sidecar(string directory, string name, CancellationToken token)
    {
        foreach (var extension in Extensions)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(directory, name + extension);
            if (!File.Exists(path)) continue;
            try
            {
                using var file = File.OpenRead(path);
                var size = file.Length;
                if (size is <= 0 or > MaxImage) continue;
                var data = new Reader(file, token).Bytes((int)size);
                if (!IsSupported(data)) continue;
                token.ThrowIfCancellationRequested();
                return data;
            }
            catch (Exception e) when (Unavailable(e)) { }
        }
        return null;
    }

    private static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or ObjectDisposedException or InvalidDataException;

    // Always inspect from the beginning. A non-seekable stream cannot be restored, so leave it untouched.
    public static byte[]? ReadEmbedded(Stream stream, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (!stream.CanSeek || !stream.CanRead) return null;
            var position = stream.Position;
            try
            {
                stream.Position = 0;
                return new Reader(stream, token).ReadCover();
            }
            finally { stream.Position = position; }
        }
        catch (Exception e) when (Unavailable(e)) { return null; }
        finally { token.ThrowIfCancellationRequested(); }
    }

    // Check the encoded container and dimensions without allocating a decoded pixel buffer.
    public static bool IsSupported(byte[] data) => IsImage(data);

    private static bool IsImage(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 29 or > MaxImage) return false;
        ReadOnlySpan<byte> png = [0x89, .. "PNG\r\n\x1a\n"u8, 0, 0, 0, 13, .. "IHDR"u8];
        if (data.StartsWith(png))
        {
            if (!Dimensions(ReadInt32BigEndian(data[16..]), ReadInt32BigEndian(data[20..]))) return false;
            var validDepth = data[25] switch
            {
                0 => data[24] is 1 or 2 or 4 or 8 or 16,
                2 or 4 or 6 => data[24] is 8 or 16,
                3 => data[24] is 1 or 2 or 4 or 8,
                _ => false
            };
            if (!validDepth || data[26] != 0 || data[27] != 0 || data[28] > 1) return false;
            var hasData = false;
            for (var pos = 33; pos <= data.Length - 12;)
            {
                var length = ReadInt32BigEndian(data[pos..]);
                if (length < 0 || length > data.Length - pos - 12) return false;
                var type = data.Slice(pos + 4, 4);
                if (type.SequenceEqual("IHDR"u8)) return false;
                if (type.SequenceEqual("IEND"u8)) return hasData && length == 0;
                if (type.SequenceEqual("IDAT"u8) && length > 0) hasData = true;
                pos += length + 12;
            }
            return false;
        }

        if (data[0] != 0xff || data[1] != 0xd8) return false;
        var hasFrame = false;
        for (var pos = 2; pos < data.Length && data[pos] == 0xff;)
        {
            while (pos < data.Length && data[pos] == 0xff) pos++;
            if (pos > data.Length - 3) return false;
            var marker = data[pos++];
            var length = ReadUInt16BigEndian(data[pos..]);
            if (length < 2 || length > data.Length - pos) return false;
            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (hasFrame || length < 11 || data[pos + 2] != 8 || data[pos + 7] > 4 ||
                    length != 8 + 3 * data[pos + 7] || !Dimensions(ReadUInt16BigEndian(data[(pos + 5)..]),
                    ReadUInt16BigEndian(data[(pos + 3)..]))) return false;
                hasFrame = true;
            }
            else if (marker == 0xda)
            {
                ReadOnlySpan<byte> end = [0xff, 0xd9];
                return hasFrame && length >= 8 && length == 6 + 2 * data[pos + 2] &&
                    data[(pos + length)..].IndexOf(end) > 0;
            }
            pos += length;
        }
        return false;
    }

    private static bool Dimensions(int width, int height) => width is > 0 and <= MaxSide && height is > 0 and <= MaxSide;

    private sealed class Reader(Stream stream, CancellationToken token)
    {
        // Allow room for base64, other tags and unsynchronisation. Bound aggregate reads and element counts too.
        private const int MaxTag = 8 * 1024 * 1024;
        private int remaining = 2 * MaxTag;
        private int elements = 8192;
        private byte[]? result;

        private void Step()
        {
            token.ThrowIfCancellationRequested();
            if (--elements < 0) throw new InvalidDataException();
        }

        private void Read(Span<byte> buffer)
        {
            if (buffer.Length > remaining) throw new InvalidDataException();
            remaining -= buffer.Length;
            while (!buffer.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                var count = stream.Read(buffer[..Math.Min(buffer.Length, 64 * 1024)]);
                if (count == 0) throw new EndOfStreamException();
                buffer = buffer[count..];
            }
            token.ThrowIfCancellationRequested();
        }

        public byte[] Bytes(int count)
        {
            if (count < 0 || count > MaxTag || count > remaining || count > stream.Length - stream.Position)
                throw new InvalidDataException();
            var data = new byte[count];
            Read(data);
            return data;
        }

        public byte[]? ReadCover()
        {
            Span<byte> header = stackalloc byte[8];
            Read(header);
            stream.Position = 0;
            if (header.StartsWith("ID3"u8)) Id3();
            else if (header.StartsWith("fLaC"u8)) Flac();
            else if (header.StartsWith("OggS"u8)) Ogg();
            else if (header[4..].SequenceEqual("ftyp"u8) || header[4..].SequenceEqual("moov"u8))
                Boxes(stream.Length, 0);
            return result;
        }

        private bool Consider(ReadOnlySpan<byte> data, bool front)
        {
            if ((!front && result != null) || !IsImage(data)) return false;
            result = data.ToArray();
            return front;
        }

        private static Span<byte> Take(ref Span<byte> data, int count)
        {
            if ((uint)count > data.Length) throw new InvalidDataException();
            var field = data[..count];
            data = data[count..];
            return field;
        }

        private static int SyncSafe(ReadOnlySpan<byte> data)
        {
            var size = 0;
            foreach (var b in data)
            {
                if (b >= 128) throw new InvalidDataException();
                size = (size << 7) | b;
            }
            return size;
        }

        private static Span<byte> Unsync(Span<byte> data)
        {
            var written = 0;
            for (var i = 0; i < data.Length; i++)
            {
                data[written++] = data[i];
                if (data[i] == 0xff && i + 1 < data.Length && data[i + 1] == 0) i++;
            }
            return data[..written];
        }

        private void Id3()
        {
            Span<byte> header = stackalloc byte[10];
            Read(header);
            var version = header[3];
            if (version is < 2 or > 4) return;
            var tag = Bytes(SyncSafe(header[6..])).AsSpan();
            var unsync = (header[5] & 0x80) != 0;
            if (version < 4 && unsync) tag = Unsync(tag);
            if ((header[5] & 0x40) != 0)
            {
                if (version == 2) return; // Compressed tag.
                var size = Take(ref tag, 4);
                Take(ref tag, version == 4 ? SyncSafe(size) - 4 : ReadInt32BigEndian(size));
            }
            var shortFrame = version == 2;
            var headerSize = shortFrame ? 6 : 10;
            while (tag.Length >= headerSize && tag[0] != 0)
            {
                Step();
                var frame = Take(ref tag, headerSize);
                var size = version switch
                {
                    2 => ReadInt32BigEndian(frame[2..]) & 0xffffff,
                    3 => ReadInt32BigEndian(frame[4..]),
                    _ => SyncSafe(frame[4..8])
                };
                var body = Take(ref tag, size);
                if (!(shortFrame ? frame.StartsWith("PIC"u8) : frame.StartsWith("APIC"u8))) continue;
                var flags = shortFrame ? 0 : frame[9];
                if ((flags & (version == 4 ? 0x0c : 0xc0)) != 0) continue; // Compressed or encrypted.
                if (version == 4 && (unsync || (flags & 2) != 0)) body = Unsync(body);
                if ((flags & (version == 4 ? 0x40 : 0x20)) != 0) Take(ref body, 1);
                if (version == 4 && (flags & 1) != 0) Take(ref body, 4);
                if (body.Length < 6 || body[0] > 3) continue;
                var type = shortFrame ? 4 : body[1..].IndexOf((byte)0) + 2;
                if (type < 2 || type >= body.Length) continue;
                var stride = body[0] is 1 or 2 ? 2 : 1;
                for (var i = type + 1; i <= body.Length - stride; i += stride)
                {
                    if (body[i] != 0 || (stride == 2 && body[i + 1] != 0)) continue;
                    if (Consider(body[(i + stride)..], body[type] == 3)) return;
                    break;
                }
            }
        }

        private void Flac()
        {
            stream.Position = 4;
            Span<byte> header = stackalloc byte[4];
            do
            {
                Step();
                Read(header);
                var length = ReadInt32BigEndian(header) & 0xffffff;
                if ((header[0] & 127) == 6 && length <= MaxTag)
                {
                    if (Picture(Bytes(length))) return;
                }
                else stream.Seek(length, SeekOrigin.Current);
            } while ((header[0] & 128) == 0);
        }

        // FLAC PICTURE and the decoded Vorbis METADATA_BLOCK_PICTURE share the same layout.
        private bool Picture(ReadOnlySpan<byte> data)
        {
            if (data.Length < 32) return false;
            var type = ReadInt32BigEndian(data);
            data = data[4..];
            for (var i = 0; i < 2; i++) // MIME type, description
            {
                var length = ReadInt32BigEndian(data);
                if (length < 0 || length > data.Length - 24) return false;
                data = data[(4 + length)..];
            }
            // Ignore the declared dimensions and check the image itself.
            return ReadInt32BigEndian(data[16..]) == data.Length - 20 && Consider(data[20..], type == 3);
        }

        private void Ogg()
        {
            Span<byte> header = stackalloc byte[27];
            Span<byte> table = stackalloc byte[255];
            using var packet = new MemoryStream();
            var serial = 0;
            var opus = false;
            var identified = false;
            for (var page = 0; page < 512; page++)
            {
                Step();
                Read(header);
                if (!header.StartsWith("OggS\0"u8) || ((header[5] & 1) != 0) != (packet.Length > 0)) return;
                if (page == 0) serial = ReadInt32LittleEndian(header[14..]);
                if (serial != ReadInt32LittleEndian(header[14..]) || ReadInt32LittleEndian(header[18..]) != page) return;
                var segments = table[..header[26]];
                Read(segments);
                var size = 0;
                for (var i = 0; i < segments.Length; i++)
                {
                    size += segments[i];
                    if (segments[i] == 255 && i + 1 < segments.Length) continue;
                    var start = (int)packet.Length;
                    if (start + size > MaxTag) return;
                    packet.SetLength(start + size);
                    Read(packet.GetBuffer().AsSpan(start, size));
                    size = 0;
                    if (segments[i] == 255) continue;
                    var data = packet.GetBuffer().AsSpan(0, (int)packet.Length);
                    if (identified)
                    {
                        ReadOnlySpan<byte> signature = opus ? "OpusTags"u8 : "\x03vorbis"u8;
                        if (data.StartsWith(signature)) Comments(data[signature.Length..]);
                        return;
                    }
                    opus = data.StartsWith("OpusHead"u8);
                    if (!opus && !data.StartsWith("\x01vorbis"u8)) return;
                    identified = true;
                    packet.SetLength(0);
                }
            }
        }

        private void Comments(Span<byte> data)
        {
            var vendor = ReadInt32LittleEndian(Take(ref data, 4));
            Take(ref data, vendor);
            var count = ReadInt32LittleEndian(Take(ref data, 4));
            for (var i = 0; i < count; i++)
            {
                Step();
                var length = ReadInt32LittleEndian(Take(ref data, 4));
                var field = Take(ref data, length);
                var split = field.IndexOf((byte)'=');
                if (split < 0) continue;
                var block = Ascii.EqualsIgnoreCase(field[..split], "METADATA_BLOCK_PICTURE"u8);
                if (!block && !Ascii.EqualsIgnoreCase(field[..split], "COVERART"u8)) continue;
                var encoded = field[(split + 1)..];
                if (Base64.DecodeFromUtf8InPlace(encoded, out var written) != OperationStatus.Done) continue;
                if (block ? Picture(encoded[..written]) : Consider(encoded[..written], false)) return;
            }
        }

        // Only descend through the iTunes cover path. Skip media payloads, including mdat before moov.
        private bool Boxes(long end, int depth)
        {
            Span<byte> header = stackalloc byte[16];
            ReadOnlySpan<byte> wanted = depth switch
            {
                0 => "moov"u8,
                1 => "udta"u8,
                2 => "meta"u8,
                3 => "ilst"u8,
                4 => "covr"u8,
                _ => "data"u8
            };
            while (end - stream.Position >= 8)
            {
                Step();
                var start = stream.Position;
                Read(header[..8]);
                long size = ReadUInt32BigEndian(header);
                if (size == 0) size = end - start;
                else if (size == 1)
                {
                    if (end - start < 16) return false;
                    Read(header[8..]);
                    size = ReadInt64BigEndian(header[8..]);
                }
                if (size < stream.Position - start || size > end - start) return false;
                var next = start + size;
                var type = header[4..8];
                if (type.SequenceEqual(wanted) || (depth == 1 && type.SequenceEqual("meta"u8)))
                {
                    if (depth == 5)
                    {
                        var length = next - stream.Position - 8; // Data type and locale.
                        if (length is > 0 and <= MaxImage)
                        {
                            stream.Position += 8;
                            var image = Bytes((int)length);
                            if (IsSupported(image)) { result = image; return true; }
                        }
                    }
                    else
                    {
                        var meta = type.SequenceEqual("meta"u8);
                        if (meta) stream.Position += 4; // FullBox flags.
                        if (Boxes(next, meta ? 3 : depth + 1)) return true;
                    }
                }
                stream.Position = next;
            }
            return false;
        }
    }
}

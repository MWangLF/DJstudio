using System.Buffers.Binary;

namespace DJstudio.Core.Audio;

/// <summary>Duration and optional loop boundaries of a Sound's audio stream, in seconds.</summary>
public sealed record ScdTiming(double Duration, double? LoopStart, double? LoopEnd, int AudioIndex)
{
    /// <summary>Resolves a zero-based Sound slot. Ambiguous or unsupported streams have no timing.</summary>
    public static ScdTiming? Read(byte[] file, int soundIndex)
    {
        try
        {
            return ReadBank(file, soundIndex);
        }
        catch (InvalidDataException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    private static ScdTiming? ReadBank(ReadOnlySpan<byte> file, int soundIndex)
    {
        const int sounds = 0x50;
        if (file.Length < sounds || !file[..8].SequenceEqual("SEDBSSCF"u8) || Int(file, 8) != 3 ||
            UShort(file, 0x0C) != 0x0400 || UShort(file, 0x0E) != 0x30 ||
            Int(file, 0x10) < sounds || Int(file, 0x10) > file.Length)
            return null;

        var soundCount = UShort(file, 0x30);
        var trackCount = UShort(file, 0x32);
        var audioCount = UShort(file, 0x34);
        var tracks = Int(file, 0x38);
        var audios = Int(file, 0x3C);
        if ((uint)soundIndex >= soundCount || trackCount == 0 || audioCount == 0 ||
            tracks < sounds + soundCount * 4 || (long)tracks + trackCount * 4 > audios ||
            audios > file.Length - audioCount * 4)
            return null;

        var sound = Int(file, sounds + soundIndex * 4);
        if (sound < audios + audioCount * 4 || sound > file.Length - 16)
            return null;
        var soundEnd = file.Length;
        for (var i = 0; i < soundCount; i++)
        {
            var other = Int(file, sounds + i * 4);
            if (other > sound)
                soundEnd = Math.Min(soundEnd, other);
        }
        for (var i = 0; i < trackCount; i++)
        {
            var track = Int(file, tracks + i * 4);
            if (track != 0)
                soundEnd = Math.Min(soundEnd, track);
        }
        if (soundEnd <= sound || soundEnd == file.Length)
            return null;
        var index = AudioSlot(file[sound..soundEnd]);
        if ((uint)index >= audioCount)
            return null;

        // Audio slots can be empty or stored out of order. Never read into the next stream.
        var audio = Int(file, audios + index * 4);
        if (audio < soundEnd || audio > file.Length - 32)
            return null;
        var limit = file.Length;
        for (var i = 0; i < audioCount; i++)
        {
            var other = Int(file, audios + i * 4);
            if (other > audio)
                limit = Math.Min(limit, other);
        }
        return ReadAudio(file[audio..limit], index);
    }

    private static int AudioSlot(ReadOnlySpan<byte> sound)
    {
        // SoundBasicDesc, optional descriptors, then TrackInfo { ushort TrackDataIndex, AudioDataIndex }.
        // Only a single normal track identifies one stream without interpreting the sequencer.
        if (sound.Length < 16 || sound[0] != 1 || sound[3] != 1)
            return -1;
        var attributes = Int(sound, 4);
        if ((attributes & ~0x267F) != 0)
            return -1;
        var offset = 16;
        if ((attributes & 0x0400) != 0) // BusDuckingInfo
        {
            if (sound.Length < offset + 16 || sound[offset] != 16)
                return -1;
            offset += 16;
        }
        if ((attributes & 0x2000) != 0) // SoundExtraDesc
        {
            if (sound.Length < offset + 16 || UShort(sound, offset + 2) != 16)
                return -1;
            offset += 16;
        }
        return sound.Length >= offset + 4 ? UShort(sound, offset + 2) : -1;
    }

    private static ScdTiming? ReadAudio(ReadOnlySpan<byte> entry, int index)
    {
        if (entry.Length < 32)
            return null;
        var length = Int(entry, 0);
        var channels = Int(entry, 4);
        var rate = Int(entry, 8);
        var codec = (ScdCodec)Int(entry, 12);
        var start = Int(entry, 16);
        var end = Int(entry, 20);
        var subSize = Int(entry, 24);
        var flags = Int(entry, 28);
        if (length <= 0 || subSize < 0 || 32L + subSize + length > entry.Length ||
            !OggVorbis.IsSupportedFormat(channels, rate) || (flags & ~0x01040001) != 0 ||
            start < 0 || end < 0 || (end != 0 && start >= end) || (end == 0 && start != 0))
            return null;

        var sub = entry.Slice(32, subSize);
        if ((flags & 1) != 0)
        {
            if (sub.Length < 8 || !sub[..4].SequenceEqual("MARK"u8))
                return null;
            var size = Int(sub, 4);
            if (size < 8 || size > sub.Length)
                return null;
            sub = sub[size..];
        }

        long samples, first, last;
        if (codec == ScdCodec.MsAdpcm)
        {
            // Some third-party WAVEFORMATEX headers are zero-padded to 92 bytes.
            if (sub.Length == 92 && sub[50..].IndexOfAnyExcept((byte)0) < 0)
                sub = sub[..50];
            var format = AdpcmWave.ReadFormat(sub);
            var block = format.BlockAlign;
            if (format.Channels != channels || format.SampleRate != rate || end > length ||
                length % block != 0 || start % block != 0 || end % block != 0)
                return null;
            long samplesPerBlock = UShort(sub, 18);
            samples = length / block * samplesPerBlock;
            first = start / block * samplesPerBlock;
            last = end / block * samplesPerBlock;
        }
        else if (codec == ScdCodec.Vorbis && sub.Length >= 32)
        {
            var mode = UShort(sub, 0);
            var seekSize = Int(sub, 16);
            var split = Int(sub, 20);
            // Legacy mod templates embed a stale identification packet and underreport the
            // payload by 16 bytes. Accept only this layout and require a complete CRC-checked Ogg.
            if (mode == 0 && sub.Length == 0x370 && sub[16..23].SequenceEqual("\x01vorbis"u8))
            {
                if (entry.Length - 32 - subSize - length < 16)
                    return null;
                length += 16;
                split = 0;
            }
            else if (seekSize < 0 || seekSize % 4 != 0 || split < 0 || 32L + seekSize + split != sub.Length ||
                     mode is not (0 or 0x2002 or 0x2003) || (mode == 0) != (split == 0))
                return null;
            if (end > length || (long)split + length > OggVorbis.MaximumBytes)
                return null;
            var encoded = entry.Slice(32 + subSize - split, split + length);
            var tags = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var ogg = ScdFile.ReadStoredOgg(encoded, mode, sub[2], split, tags);
            if (ogg.Audio.Channels != channels || ogg.Audio.SampleRate != rate || (split != 0 && split != ogg.HeaderLength))
                return null;
            samples = ogg.Pages[^1].Granule;
            first = Boundary(ogg, split + start);
            last = end == length ? samples : Boundary(ogg, split + end);
            if (tags.Values.Any(value => value != 0))
            {
                // Embedded loop comments use samples, even when SCD itself has no byte loop.
                var tagStart = tags.GetValueOrDefault("LOOPSTART");
                var tagEnd = tags.GetValueOrDefault("LOOPEND");
                if (tags.TryGetValue("LOOPLENGTH", out var tagLength))
                {
                    if (tagLength > samples - tagStart || (tagEnd != 0 && tagEnd != tagStart + tagLength))
                        return null;
                    tagEnd = tagStart + tagLength;
                }
                if (tagEnd <= tagStart || (end != 0 && (first != tagStart || last != tagEnd)))
                    return null;
                (first, last) = (tagStart, tagEnd);
            }
        }
        else
            return null;

        if (samples <= 0 || first < 0 || last > samples || ((end != 0 || last != 0) && last <= first))
            return null;
        var duration = (double)samples / rate;
        return last == 0 ? new(duration, null, null, index) : new(duration, (double)first / rate, (double)last / rate, index);
    }

    private static long Boundary(OggVorbis ogg, int offset)
    {
        if (offset == 0 || offset == ogg.HeaderLength)
            return 0;
        // A page's granule describes its end. A byte boundary points to the following page.
        for (var i = 1; i < ogg.Pages.Count; i++)
            if (ogg.Pages[i].Offset == offset && !ogg.Pages[i].Continued && offset > ogg.HeaderLength)
                return ogg.Pages[i - 1].Granule;
        return -1;
    }

    private static int Int(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
    private static ushort UShort(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
}

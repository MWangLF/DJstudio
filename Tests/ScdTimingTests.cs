using System.Buffers.Binary;
using DJstudio.Core.Audio;

internal static class ScdTimingTests
{
    public static void Check(byte[] createdScd, byte[] loopedScd, int frames)
    {
        var duration = frames / 48_000d;
        var plain = new ScdTiming(duration, null, null, 0);
        var full = new ScdTiming(duration, 0, duration, 0);
        Require(ScdTiming.Read(createdScd, 0) == plain, "Vorbis duration");
        Require(ScdTiming.Read(loopedScd, 0) == full, "full loop");
        Require(ScdTiming.Read(createdScd, -1) is null && ScdTiming.Read(createdScd, 1) is null, "Sound bounds");

        var audio = Int(loopedScd, 0x70);
        var payload = audio + 32 + Int(loopedScd, audio + 24);
        var length = Int(loopedScd, audio);
        var end = payload + length;
        var firstPage = NextPage(loopedScd, NextPage(loopedScd, payload));
        var secondPage = NextPage(loopedScd, firstPage);
        if (secondPage < end)
        {
            // Like a mod with an outro, the loop excludes the page beginning at LoopEnd.
            var boundary = BinaryPrimitives.ReadInt64LittleEndian(loopedScd.AsSpan(firstPage + 6)) / 48_000d;
            var partial = loopedScd.ToArray();
            Write(partial, audio + 20, secondPage - payload);
            Require(ScdTiming.Read(partial, 0) == (full with { LoopEnd = boundary }), "loop excludes outro");
            Write(partial, audio + 16, secondPage - payload);
            Write(partial, audio + 20, length);
            Require(ScdTiming.Read(partial, 0) == (full with { LoopStart = boundary }), "loop excludes intro");
        }

        var split = firstPage - payload;
        var encrypted = loopedScd.ToArray();
        Write(encrypted, audio, length - split);
        Write(encrypted, audio + 20, length - split);
        Write(encrypted, audio + 24, Int(encrypted, audio + 24) + split);
        Write(encrypted, audio + 32, 0x5A2002);
        Write(encrypted, audio + 32 + 20, split);
        for (var i = payload; i < firstPage; i++)
            encrypted[i] ^= 0x5A;
        var copy = encrypted.ToArray();
        Require(ScdTiming.Read(encrypted, 0) == full && encrypted.SequenceEqual(copy), "read-only split Vorbis");

        var legacy = new byte[audio + 32 + 0x370 + length];
        loopedScd.AsSpan(0, audio + 32).CopyTo(legacy);
        Write(legacy, 0x10, legacy.Length);
        Write(legacy, audio, length - 16);
        Write(legacy, audio + 24, 0x370);
        "\x01vorbis"u8.CopyTo(legacy.AsSpan(audio + 48));
        loopedScd.AsSpan(payload, length).CopyTo(legacy.AsSpan(audio + 32 + 0x370));
        Require(ScdTiming.Read(legacy, 0) == full, "legacy mod Ogg size");

        // Two normal Sounds in the original 48-byte Sound area, pointing to opposite Audio slots.
        var bank = new byte[createdScd.Length + loopedScd.Length - audio];
        createdScd.CopyTo(bank, 0);
        loopedScd.AsSpan(audio).CopyTo(bank.AsSpan(createdScd.Length));
        Write(bank, 0x10, bank.Length);
        bank[0x30] = bank[0x34] = 2;
        Write(bank, 0x74, createdScd.Length);
        var sound = Int(bank, 0x50);
        Write(bank, 0x54, sound + 24);
        bank.AsSpan(sound, 48).Clear();
        bank[sound] = bank[sound + 3] = bank[sound + 4] = bank[sound + 18] = 1;
        bank[sound + 24] = bank[sound + 27] = 1;
        Require(ScdTiming.Read(bank, 0) == (full with { AudioIndex = 1 }) && ScdTiming.Read(bank, 1) == plain,
            "Sound to Audio mapping, including non-final Audio");
        bank[sound] = 2;
        Require(ScdTiming.Read(bank, 0) is null, "ambiguous tracks");
        bank[sound] = 1;
        bank[sound + 18] = 2;
        Require(ScdTiming.Read(bank, 0) is null, "missing Audio slot");

        foreach (var offset in new[] { 0x38, 0x3C, 0x50, 0x70, audio, audio + 20, audio + 24, audio + 48, audio + 52 })
        {
            var damaged = loopedScd.ToArray();
            Write(damaged, offset, int.MaxValue);
            Require(ScdTiming.Read(damaged, 0) is null, $"invalid offset or size at {offset:X}");
        }
        var corrupt = loopedScd.ToArray();
        Write(corrupt, audio + 20, length - 1);
        Require(ScdTiming.Read(corrupt, 0) is null, "loop inside a page");
        corrupt = loopedScd.ToArray();
        corrupt[end - 1] ^= 1;
        Require(ScdTiming.Read(corrupt, 0) is null && ScdTiming.Read(loopedScd[..(end - 1)], 0) is null, "CRC and truncation");
    }

    public static void CheckAdpcm(byte[] scd, int samples)
    {
        var audio = Int(scd, Int(scd, 0x3C));
        var rate = Int(scd, audio + 8);
        var duration = (double)samples / rate;
        Require(ScdTiming.Read(scd, 0) == new ScdTiming(duration, null, null, 0), "MS ADPCM duration");
        var block = BinaryPrimitives.ReadUInt16LittleEndian(scd.AsSpan(audio + 32 + 12));
        var perBlock = BinaryPrimitives.ReadUInt16LittleEndian(scd.AsSpan(audio + 32 + 18));
        var loop = scd.ToArray();
        loop[Int(scd, 0x50) + 4] |= 1;
        Write(loop, audio + 16, block);
        Write(loop, audio + 20, Int(scd, audio));
        Require(ScdTiming.Read(loop, 0) == new ScdTiming(duration, (double)perBlock / rate, duration, 0), "ADPCM block loop");
        Write(loop, audio + 16, block - 1);
        Require(ScdTiming.Read(loop, 0) is null, "loop inside an ADPCM block");
    }

    private static int NextPage(byte[] file, int offset)
    {
        var segments = file[offset + 26];
        var size = 27 + segments;
        for (var i = 0; i < segments; i++)
            size += file[offset + 27 + i];
        return offset + size;
    }

    private static int Int(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
    private static void Write(byte[] data, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), value);

    private static void Require(bool value, string check)
    {
        if (!value)
            throw new InvalidOperationException($"SCD timing failed: {check}");
    }
}

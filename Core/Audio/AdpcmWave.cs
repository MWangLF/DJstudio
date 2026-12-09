using System.Buffers.Binary;

namespace DJstudio.Core.Audio;

internal static class AdpcmWave
{
    public const int MaximumBytes = 128 * 1024 * 1024;

    public static (ReadOnlyMemory<byte> Format, ReadOnlyMemory<byte> Data) Read(byte[] wave)
    {
        if (wave.Length < 12 || !wave.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !wave.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("编码器未输出 RIFF WAVE 格式的 MS ADPCM。");
        ReadOnlyMemory<byte> format = default;
        for (var offset = 12; offset <= wave.Length - 8;)
        {
            var tag = wave.AsSpan(offset, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(wave.AsSpan(offset + 4));
            var start = offset + 8;
            var isData = tag.SequenceEqual("data"u8);
            // Some encoders write an unknown data size when the RIFF destination is a pipe.
            if (isData && size == uint.MaxValue)
                size = (uint)(wave.Length - start);
            if (size > wave.Length - start)
                throw new InvalidDataException("MS ADPCM WAV 的数据块越界。");
            var chunk = wave.AsMemory(start, (int)size);
            if (tag.SequenceEqual("fmt "u8))
                format = chunk;
            if (isData && !format.IsEmpty)
                return (format, chunk);
            offset = start + (int)size + ((int)size & 1);
        }
        throw new InvalidDataException("MS ADPCM WAV 缺少 fmt 或 data 数据块。");
    }

    public static ScdAudioInfo ReadFormat(ReadOnlySpan<byte> format)
    {
        if (format.Length < 22 || Read16(format, 0) != 2 || Read16(format, 14) != 4)
            throw new InvalidDataException("SCD 的 MS ADPCM 格式头无效。");
        var channels = Read16(format, 2);
        var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(format[4..]);
        var block = Read16(format, 12);
        var samples = Read16(format, 18);
        var coefficients = Read16(format, 20);
        if (channels is not (1 or 2) || sampleRate is < 8_000 or > 192_000 || block is < 32 or > 8192 ||
            samples != (block - 7 * channels) * 2 / channels + 2 || coefficients != 7 ||
            Read16(format, 16) != format.Length - 18 || format.Length != 22 + coefficients * 4)
            throw new NotSupportedException("MS ADPCM 需要单声道或双声道及标准的块头和系数表布局。");
        return new(channels, sampleRate, ScdCodec.MsAdpcm, block);
    }

    private static ushort Read16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
}

using System.Buffers.Binary;
using NAudio.Wave;

namespace DJstudio.Core.Audio;

/// <summary>
/// Managed Microsoft ADPCM (4-bit, mono/stereo, 7-coefficient) WAVE encoder.
/// Replaces the previous external FFmpeg <c>adpcm_ms</c> step.
/// </summary>
internal static class MsAdpcmEncoder
{
    public const int MaximumBytes = 128 * 1024 * 1024;

    private static readonly short[] Coefficient1 = [256, 512, 0, 192, 240, 460, 392];
    private static readonly short[] Coefficient2 = [0, -256, 0, 64, 0, -208, -232];
    private static readonly int[] AdaptationTable =
        [230, 230, 230, 230, 307, 409, 512, 614, 768, 614, 512, 409, 307, 230, 230, 230];

    public static byte[] EncodeWave(ISampleProvider source, int blockAlign, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var format = source.WaveFormat;
        var channels = format.Channels;
        var sampleRate = format.SampleRate;
        if (channels is not (1 or 2))
            throw new NotSupportedException($"MS ADPCM 编码仅支持单声道或立体声，收到 {channels} 声道。");
        if (sampleRate is < 8_000 or > 192_000)
            throw new NotSupportedException($"MS ADPCM 不支持 {sampleRate} Hz 采样率。");
        if (blockAlign - 7 * channels < 2)
            throw new ArgumentOutOfRangeException(nameof(blockAlign), blockAlign, "MS ADPCM 块大小与声道数不匹配。");

        var samplesPerBlock = (blockAlign - 7 * channels) * 2 / channels + 2;
        var bytesPerSecond = sampleRate * blockAlign / samplesPerBlock;
        const int waveHeaderSize = 12 + 8 + 50 + 8;

        using var data = new MemoryStream();
        var block = new short[samplesPerBlock * channels];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frames = ReadFrames(source, block, samplesPerBlock, channels, cancellationToken);
            if (frames == 0)
                break;

            if (waveHeaderSize + data.Length + blockAlign > MaximumBytes)
                throw new NotSupportedException("编码后的 MS ADPCM 超出 128 MiB 上限。");

            if (frames < samplesPerBlock)
                Array.Clear(block, frames * channels, (samplesPerBlock - frames) * channels);

            WriteBlock(block, samplesPerBlock, channels, blockAlign, data);
            if (frames < samplesPerBlock)
                break;
        }

        if (data.Length == 0)
            throw new InvalidDataException("未解码出任何 PCM 音频数据。");

        data.Position = 0;
        return BuildWave(data, channels, sampleRate, blockAlign, samplesPerBlock, bytesPerSecond);
    }

    private static int ReadFrames(ISampleProvider source, short[] block, int frames, int channels, CancellationToken token)
    {
        var needed = frames * channels;
        var floats = new float[needed];
        var filled = 0;
        while (filled < needed)
        {
            token.ThrowIfCancellationRequested();
            var read = source.Read(floats, filled, needed - filled);
            if (read <= 0)
                break;
            filled += read;
        }

        if (filled % channels != 0)
            filled -= filled % channels;

        for (var i = 0; i < filled; i++)
            block[i] = (short)Math.Clamp((int)MathF.Round(Math.Clamp(floats[i], -1f, 1f) * 32767f), short.MinValue, short.MaxValue);
        return filled / channels;
    }

    private static void WriteBlock(short[] samples, int frames, int channels, int blockAlign, Stream output)
    {
        var block = new byte[blockAlign];
        var offset = 0;
        var predictor = new int[channels];
        var delta = new int[channels];
        var sample1 = new int[channels];
        var sample2 = new int[channels];

        for (var channel = 0; channel < channels; channel++)
        {
            var first = samples[channel];
            var second = samples[channels + channel];
            // MS ADPCM block header stores iSamp1 (most recent = 2nd sample) then iSamp2 (1st sample).
            sample1[channel] = second;
            sample2[channel] = first;
            delta[channel] = Math.Clamp(Math.Abs(second - first), 16, short.MaxValue);
            predictor[channel] = SelectPredictor(samples, frames, channels, channel, delta[channel]);
        }

        if (channels == 1)
        {
            block[offset++] = (byte)predictor[0];
            offset = WriteHeaderField(block, offset, delta[0]);
            offset = WriteHeaderField(block, offset, sample1[0]);
            offset = WriteHeaderField(block, offset, sample2[0]);
        }
        else
        {
            // Stereo blocks interleave each header field across channels.
            block[offset++] = (byte)predictor[0];
            block[offset++] = (byte)predictor[1];
            offset = WriteHeaderField(block, offset, delta[0]);
            offset = WriteHeaderField(block, offset, delta[1]);
            offset = WriteHeaderField(block, offset, sample1[0]);
            offset = WriteHeaderField(block, offset, sample1[1]);
            offset = WriteHeaderField(block, offset, sample2[0]);
            offset = WriteHeaderField(block, offset, sample2[1]);
        }

        if (channels == 1)
        {
            var nibbles = new int[frames - 2];
            for (var frame = 2; frame < frames; frame++)
                nibbles[frame - 2] = EncodeSample(samples[frame], ref sample1[0], ref sample2[0], ref delta[0], predictor[0]);

            var index = 0;
            while (index + 1 < nibbles.Length)
            {
                block[offset++] = (byte)((nibbles[index] << 4) | (nibbles[index + 1] & 0x0F));
                index += 2;
            }

            if (index < nibbles.Length)
                block[offset++] = (byte)(nibbles[index] << 4);
        }
        else
        {
            for (var frame = 2; frame < frames; frame++)
            {
                var high = EncodeSample(samples[frame * channels], ref sample1[0], ref sample2[0], ref delta[0], predictor[0]);
                var low = EncodeSample(samples[frame * channels + 1], ref sample1[1], ref sample2[1], ref delta[1], predictor[1]);
                block[offset++] = (byte)((high << 4) | (low & 0x0F));
            }
        }

        if (offset > blockAlign)
            throw new InvalidOperationException("MS ADPCM 块编码超出块大小。");
        output.Write(block, 0, offset);
    }

    private static int WriteHeaderField(byte[] block, int offset, int value)
    {
        BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(offset), (short)Math.Clamp(value, short.MinValue, short.MaxValue));
        return offset + sizeof(short);
    }

    private static int SelectPredictor(short[] samples, int frames, int channels, int channel, int initialDelta)
    {
        var best = 0;
        long bestError = long.MaxValue;
        for (var candidate = 0; candidate < Coefficient1.Length; candidate++)
        {
            int s1 = samples[channels + channel];
            int s2 = samples[channel];
            var delta = initialDelta;
            long error = 0;
            for (var frame = 2; frame < frames; frame++)
            {
                var actual = samples[frame * channels + channel];
                var nibble = Quantize(actual, s1, s2, delta, candidate);
                var decoded = Math.Clamp(Predict(s1, s2, candidate) + nibble * delta, short.MinValue, short.MaxValue);
                var diff = actual - decoded;
                error += diff * diff;
                if (error >= bestError)
                    break;
                s2 = s1;
                s1 = decoded;
                delta = Adapt(delta, nibble);
            }

            if (error < bestError)
            {
                bestError = error;
                best = candidate;
            }
        }

        return best;
    }

    private static int EncodeSample(int actual, ref int sample1, ref int sample2, ref int delta, int predictor)
    {
        var nibble = Quantize(actual, sample1, sample2, delta, predictor);
        var decoded = Math.Clamp(Predict(sample1, sample2, predictor) + nibble * delta, short.MinValue, short.MaxValue);
        sample2 = sample1;
        sample1 = decoded;
        delta = Adapt(delta, nibble);
        return nibble;
    }

    private static int Quantize(int actual, int sample1, int sample2, int delta, int predictor)
    {
        var predicted = Predict(sample1, sample2, predictor);
        var nibble = (actual - predicted) / delta;
        return Math.Clamp(nibble, -8, 7);
    }

    private static int Predict(int sample1, int sample2, int predictor)
        => (sample1 * Coefficient1[predictor] + sample2 * Coefficient2[predictor]) / 256;

    private static int Adapt(int delta, int nibble)
    {
        var next = (AdaptationTable[nibble & 0x0F] * delta) >> 8;
        return Math.Max(16, next);
    }

    private static byte[] BuildWave(MemoryStream data, int channels, int sampleRate, int blockAlign, int samplesPerBlock, int bytesPerSecond)
    {
        const int formatSize = 50;
        var riffSize = 4 + 8 + formatSize + 8 + (int)data.Length;
        var wave = new byte[8 + riffSize];
        "RIFF"u8.CopyTo(wave);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(4), (uint)riffSize);
        "WAVE"u8.CopyTo(wave.AsSpan(8));

        var fmt = wave.AsSpan(12);
        "fmt "u8.CopyTo(fmt);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt[4..], formatSize);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[8..], 2); // WAVE_FORMAT_ADPCM
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[10..], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt[12..], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt[16..], (uint)bytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[20..], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[22..], 4); // bits per sample
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[24..], 32); // cbSize
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[26..], (ushort)samplesPerBlock);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[28..], 7); // number of coefficients
        for (var i = 0; i < 7; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(fmt[(30 + i * 4)..], Coefficient1[i]);
            BinaryPrimitives.WriteInt16LittleEndian(fmt[(32 + i * 4)..], Coefficient2[i]);
        }

        var dataHeader = wave.AsSpan(12 + 8 + formatSize);
        "data"u8.CopyTo(dataHeader);
        BinaryPrimitives.WriteUInt32LittleEndian(dataHeader[4..], (uint)data.Length);
        data.ToArray().CopyTo(wave, 12 + 8 + formatSize + 8);
        return wave;
    }
}

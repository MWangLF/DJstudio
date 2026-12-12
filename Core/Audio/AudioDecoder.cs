using System.Buffers.Binary;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NVorbis;

namespace DJstudio.Core.Audio;

/// <summary>
/// Decodes MP3, OGG Vorbis and PCM WAV entirely in managed code and normalizes the result to a
/// requested channel count / sample rate. No external executable is invoked.
/// </summary>
public static class AudioDecoder
{
    public const long MaximumInputBytes = 512L * 1024 * 1024;
    public const int MaximumWaveDataBytes = 1_073_741_824; // 1 GiB (~93 min @ 48 kHz stereo PCM16)

    /// <summary>Opens a decoded, resampled sample provider. The caller owns the returned instance.</summary>
    /// <param name="filePath">
    /// Optional on-disk path. Used as a fallback for formats decoded through Windows Media Foundation
    /// (AAC/M4A/WMA/FLAC) when the stream has no recognizable magic number.
    /// </param>
    public static DecodedAudio Open(Stream input, int targetChannels, int targetSampleRate, CancellationToken cancellationToken,
        string? filePath = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead)
            throw new ArgumentException("输入音频流不可读。", nameof(input));
        if (targetChannels is not (1 or 2))
            throw new NotSupportedException($"内置解码器仅支持单声道或立体声输出，请求了 {targetChannels} 声道。");
        if (targetSampleRate is < 8_000 or > 192_000)
            throw new ArgumentOutOfRangeException(nameof(targetSampleRate), targetSampleRate, "目标采样率超出 8 kHz–192 kHz 范围。");

        cancellationToken.ThrowIfCancellationRequested();
        var buffer = CopyToSeekable(input, cancellationToken);
        try
        {
            var container = Detect(buffer);
            WaveStream? wave = null;
            IDisposable? owned = null;
            ISampleProvider provider;

            switch (container)
            {
                case AudioContainer.Wave:
                    wave = new WaveFileReader(buffer);
                    provider = wave.ToSampleProvider();
                    break;
                case AudioContainer.Mp3:
                    wave = new Mp3FileReader(buffer);
                    provider = wave.ToSampleProvider();
                    break;
                case AudioContainer.Aiff:
                    wave = new AiffFileReader(buffer);
                    provider = wave.ToSampleProvider();
                    break;
                case AudioContainer.Ogg:
                    var vorbis = new VorbisReader(buffer, false);
                    owned = vorbis;
                    provider = new VorbisSampleProvider(vorbis);
                    break;
                case AudioContainer.Unknown when filePath is not null && File.Exists(filePath):
                    // Let Windows Media Foundation handle AAC/M4A/WMA/FLAC and other OS codecs.
                    wave = new MediaFoundationReader(filePath);
                    provider = wave.ToSampleProvider();
                    break;
                default:
                    throw new NotSupportedException("仅支持 MP3、OGG Vorbis、PCM WAV、AIFF 以及系统编解码器可解码的音频（AAC/M4A/WMA/FLAC）。插件已内置解码器，不再依赖外部 FFmpeg。");
            }

            var sourceChannels = provider.WaveFormat.Channels;
            if (sourceChannels is not (1 or 2))
            {
                owned?.Dispose();
                wave?.Dispose();
                throw new NotSupportedException($"暂不支持 {sourceChannels} 声道音频，请先转换为单声道或立体声。");
            }

            if (sourceChannels == 1 && targetChannels == 2)
                provider = new MonoToStereoSampleProvider(provider);
            else if (sourceChannels == 2 && targetChannels == 1)
                provider = new StereoToMonoSampleProvider(provider);

            if (provider.WaveFormat.SampleRate != targetSampleRate)
                provider = new WdlResamplingSampleProvider(provider, targetSampleRate);

            return new DecodedAudio(buffer, wave, owned, provider);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static MemoryStream CopyToSeekable(Stream input, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream(StreamBufferSize);
        try
        {
            var copy = new byte[StreamBufferSize];
            long total = 0;
            while (true)
            {
                var read = input.Read(copy, 0, copy.Length);
                cancellationToken.ThrowIfCancellationRequested();
                if (read == 0)
                    break;
                total += read;
                if (total > MaximumInputBytes)
                    throw new InvalidDataException($"输入音频超过允许上限（{MaximumInputBytes / (1024 * 1024)} MiB）。");
                buffer.Write(copy, 0, read);
            }

            if (buffer.Length == 0)
                throw new InvalidDataException("输入音频为空。");
            buffer.Position = 0;
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    internal static AudioContainer Detect(Stream stream)
    {
        var position = stream.Position;
        try
        {
            Span<byte> header = stackalloc byte[12];
            var read = stream.Read(header);
            if (read >= 4 && header[..4].SequenceEqual("OggS"u8))
                return AudioContainer.Ogg;
            if (read >= 12 && header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WAVE"u8))
                return AudioContainer.Wave;
            if (read >= 12 && header[..4].SequenceEqual("FORM"u8) &&
                (header[8..12].SequenceEqual("AIFF"u8) || header[8..12].SequenceEqual("AIFC"u8)))
                return AudioContainer.Aiff;
            if (read >= 3 && header[0] == (byte)'I' && header[1] == (byte)'D' && header[2] == (byte)'3')
                return AudioContainer.Mp3;
            if (read >= 2 && header[0] == 0xFF && (header[1] & 0xE0) == 0xE0)
                return AudioContainer.Mp3;
            return AudioContainer.Unknown;
        }
        finally
        {
            stream.Position = position;
        }
    }

    internal const int StreamBufferSize = 64 * 1024;

    private sealed class VorbisSampleProvider(VorbisReader reader) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(reader.SampleRate, reader.Channels);

        public int Read(float[] buffer, int offset, int count) => reader.ReadSamples(buffer, offset, count);
    }
}

internal enum AudioContainer { Unknown, Wave, Mp3, Ogg, Aiff }

/// <summary>Owns the buffered input stream and the underlying decoders.</summary>
public sealed class DecodedAudio : ISampleProvider, IDisposable
{
    private readonly Stream buffer;
    private readonly WaveStream? wave;
    private readonly IDisposable? owned;
    private readonly ISampleProvider provider;

    internal DecodedAudio(Stream buffer, WaveStream? wave, IDisposable? owned, ISampleProvider provider)
    {
        this.buffer = buffer;
        this.wave = wave;
        this.owned = owned;
        this.provider = provider;
    }

    public WaveFormat WaveFormat => provider.WaveFormat;

    public int Read(float[] buffer, int offset, int count) => provider.Read(buffer, offset, count);

    public void Dispose()
    {
        wave?.Dispose();
        owned?.Dispose();
        buffer.Dispose();
    }

    /// <summary>Streams the decoded audio as a standard 16-bit PCM RIFF WAVE file.</summary>
    public void WritePcm16Wave(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var format = WaveFormat;
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var blockAlign = format.Channels * sizeof(short);
        var bytesPerSecond = format.SampleRate * blockAlign;

        using var file = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, AudioDecoder.StreamBufferSize);
        var header = new byte[44];
        WriteWaveHeader(header, bytesPerSecond, blockAlign, format.Channels, format.SampleRate);
        file.Write(header);

        var floatBuffer = new float[AudioDecoder.StreamBufferSize / sizeof(float)];
        var byteBuffer = new byte[floatBuffer.Length * sizeof(short)];
        long dataBytes = 0;
        int read;
        while ((read = provider.Read(floatBuffer, 0, floatBuffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (read % format.Channels != 0)
                read -= read % format.Channels;
            for (var i = 0; i < read; i++)
            {
                var value = (int)MathF.Round(Math.Clamp(floatBuffer[i], -1f, 1f) * 32767f);
                BinaryPrimitives.WriteInt16LittleEndian(byteBuffer.AsSpan(i * sizeof(short)), (short)value);
            }

            dataBytes += read * sizeof(short);
            if (dataBytes > AudioDecoder.MaximumWaveDataBytes)
                throw new InvalidDataException($"解码后的 PCM16 WAV 超过标准 WAV 上限（{AudioDecoder.MaximumWaveDataBytes / (1024 * 1024)} MiB）。");
            file.Write(byteBuffer, 0, read * sizeof(short));
        }

        if (dataBytes == 0)
            throw new InvalidDataException("未解码出任何 PCM 音频数据。");

        file.Position = 0;
        WriteWaveHeader(header, bytesPerSecond, blockAlign, format.Channels, format.SampleRate, (int)dataBytes);
        file.Write(header);
    }

    private static void WriteWaveHeader(Span<byte> header, int bytesPerSecond, int blockAlign, int channels, int sampleRate, int dataBytes = 0)
    {
        "RIFF"u8.CopyTo(header[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], (uint)(36 + dataBytes));
        "WAVE"u8.CopyTo(header[8..12]);
        "fmt "u8.CopyTo(header[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 1); // WAVE_FORMAT_PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], (uint)bytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], 16);
        "data"u8.CopyTo(header[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], (uint)dataBytes);
    }
}

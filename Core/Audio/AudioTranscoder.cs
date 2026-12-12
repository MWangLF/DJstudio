namespace DJstudio.Core.Audio;

/// <summary>
/// Managed audio transcoding used to build SCD audio. Decoding (MP3/OGG/WAV) and both encoders
/// (Vorbis / MS ADPCM) run in-process; no external FFmpeg executable is required.
/// </summary>
public sealed class AudioTranscoder
{
    public const float VorbisQuality = 0.5f;

    /// <param name="source">Complete source audio stream (MP3, OGG Vorbis or PCM WAV).</param>
    /// <param name="channels">Target channel count (1 or 2).</param>
    /// <param name="sampleRate">Target sample rate.</param>
    public Task<byte[]> EncodeVorbisAsync(Stream source, int channels, int sampleRate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (channels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "目标 Vorbis 声道数必须为 1 或 2。");
        if (!OggVorbis.IsSupportedFormat(channels, sampleRate))
            throw new ArgumentOutOfRangeException(nameof(sampleRate), $"不支持的目标 Vorbis 参数：{channels} 声道、{sampleRate} Hz。");
        if (!source.CanRead)
            throw new ArgumentException("输入音频流不可读。", nameof(source));

        return Task.Run(() =>
        {
            using var decoded = AudioDecoder.Open(source, channels, sampleRate, cancellationToken, PathHint(source));
            return VorbisCodec.Encode(decoded, VorbisQuality, cancellationToken);
        }, cancellationToken);
    }

    public Task<byte[]> EncodeAdpcmAsync(Stream source, ScdAudioInfo format, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (format.Codec != ScdCodec.MsAdpcm || format.Channels is not (1 or 2) ||
            format.SampleRate is < 8_000 or > 192_000 || format.BlockAlign is < 32 or > 8192)
            throw new ArgumentException("目标 MS ADPCM 参数无效。", nameof(format));
        if (!source.CanRead)
            throw new ArgumentException("输入音频流不可读。", nameof(source));

        return Task.Run(() =>
        {
            using var decoded = AudioDecoder.Open(source, format.Channels, format.SampleRate, cancellationToken, PathHint(source));
            return MsAdpcmEncoder.EncodeWave(decoded, format.BlockAlign, cancellationToken);
        }, cancellationToken);
    }

    public Task DecodePcmAsync(Stream source, string outputWavePath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputWavePath);
        if (!source.CanRead)
            throw new ArgumentException("输入音频流不可读。", nameof(source));

        return Task.Run(() =>
        {
            using var decoded = AudioDecoder.Open(source, 2, 48_000, cancellationToken, PathHint(source));
            decoded.WritePcm16Wave(outputWavePath, cancellationToken);
        }, cancellationToken);
    }

    private static string? PathHint(Stream source) => (source as FileStream)?.Name;
}

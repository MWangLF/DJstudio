using NAudio.Wave;
using OggVorbisEncoder;

namespace DJstudio.Core.Audio;

/// <summary>Encodes interleaved float PCM to Ogg Vorbis entirely in managed code.</summary>
public static class VorbisCodec
{
    public const int MaximumBytes = 128 * 1024 * 1024;
    private const int BlockFrames = 1024;

    /// <param name="source">48 kHz (or any supported rate) sample provider with 1 or 2 channels.</param>
    /// <param name="quality">Vorbis quality in the range 0–1 (0.5 is roughly 128 kbps stereo).</param>
    public static byte[] Encode(ISampleProvider source, float quality, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var format = source.WaveFormat;
        var channels = format.Channels;
        if (channels is not (1 or 2))
            throw new NotSupportedException($"Vorbis 编码仅支持单声道或立体声，收到 {channels} 声道。");
        if (format.SampleRate is < 8_000 or > 192_000)
            throw new NotSupportedException($"Vorbis 编码不支持 {format.SampleRate} Hz 采样率。");

        cancellationToken.ThrowIfCancellationRequested();
        using var output = new MemoryStream(BlockFrames * channels * 8);
        var info = VorbisInfo.InitVariableBitRate(channels, format.SampleRate, Math.Clamp(quality, 0.05f, 0.95f));
        var oggStream = new OggStream(unchecked((int)0x44535444));
        var comments = new Comments();
        comments.AddTag("ENCODER", "DJstudio");

        oggStream.PacketIn(HeaderPacketBuilder.BuildInfoPacket(info));
        oggStream.PacketIn(HeaderPacketBuilder.BuildCommentsPacket(comments));
        oggStream.PacketIn(HeaderPacketBuilder.BuildBooksPacket(info));
        Flush(oggStream, output, force: true);

        var state = ProcessingState.Create(info);
        var planar = new float[channels][];
        for (var channel = 0; channel < channels; channel++)
            planar[channel] = new float[BlockFrames];

        var interleaved = new float[BlockFrames * channels];
        int read;
        while ((read = source.Read(interleaved, 0, interleaved.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frames = read / channels;
            if (frames == 0)
                break;

            for (var channel = 0; channel < channels; channel++)
            {
                var target = planar[channel];
                for (var frame = 0; frame < frames; frame++)
                    target[frame] = interleaved[frame * channels + channel];
            }

            state.WriteData(planar, frames, 0);
            Drain(oggStream, state, output);
        }

        state.WriteEndOfStream();
        Drain(oggStream, state, output);
        Flush(oggStream, output, force: true);
        cancellationToken.ThrowIfCancellationRequested();
        return output.ToArray();
    }

    private static void Drain(OggStream oggStream, ProcessingState state, MemoryStream output)
    {
        while (!oggStream.Finished && state.PacketOut(out var packet))
        {
            oggStream.PacketIn(packet);
            Flush(oggStream, output, force: false);
        }
    }

    private static void Flush(OggStream oggStream, MemoryStream output, bool force)
    {
        while (oggStream.PageOut(out var page, force))
        {
            if (output.Length + page.Header.Length + page.Body.Length > MaximumBytes)
                throw new NotSupportedException("编码后的 Ogg Vorbis 超出 128 MiB 上限。");
            output.Write(page.Header, 0, page.Header.Length);
            output.Write(page.Body, 0, page.Body.Length);
        }
    }
}

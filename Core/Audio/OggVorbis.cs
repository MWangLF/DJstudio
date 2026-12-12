using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DJstudio.Core.Audio;

internal readonly record struct OggPage(int Offset, bool Continued, long Granule);

internal sealed class OggVorbis
{
    public const int MaximumBytes = 128 * 1024 * 1024;
    private const int PageHeaderMinSize = 27;
    private const int IdentificationPacketSize = 30;
    private const int MaximumHeaderPacketBytes = 4 * 1024 * 1024;

    private static readonly uint[] CrcTable = BuildCrcTable();

    public ScdAudioInfo Audio { get; }
    public int HeaderLength { get; }
    public IReadOnlyList<OggPage> Pages { get; }

    private OggVorbis(ScdAudioInfo audio, int headerLength, IReadOnlyList<OggPage> pages)
    {
        Audio = audio;
        HeaderLength = headerLength;
        Pages = pages;
    }

    public static bool IsSupportedFormat(int channels, int sampleRate)
        => channels is >= 1 and <= 8 && sampleRate is >= 8_000 and <= 192_000;

    public static OggVorbis Read(ReadOnlySpan<byte> data, Dictionary<string, long>? loopTags = null)
    {
        if (data.Length < PageHeaderMinSize)
            throw new InvalidDataException("Ogg Vorbis 数据过短，无法包含有效页头。");
        if (data.Length > MaximumBytes)
            throw new NotSupportedException("Ogg Vorbis 数据超出 128 MiB 上限。");

        var pages = new List<OggPage>();
        var packetBuffer = new List<byte>(256);

        uint expectedSerial = 0;
        uint expectedSequence = 0;
        var inPacket = false;
        var seenEos = false;
        var headersCompleted = 0;
        var headerLength = 0;
        var audioPacketCount = 0;
        long lastGranule = 0;
        ScdAudioInfo? audioInfo = null;

        var offset = 0;
        while (offset < data.Length)
        {
            if (seenEos)
                throw new InvalidDataException("Ogg 流在 EOS 页之后仍存在多余数据，不支持拼接流。");
            if (data.Length - offset < PageHeaderMinSize)
                throw new InvalidDataException("Ogg 页头截断。");

            var pageHeader = data.Slice(offset, PageHeaderMinSize);
            if (!pageHeader[..4].SequenceEqual("OggS"u8))
                throw new InvalidDataException($"偏移 0x{offset:X} 处缺少 OggS 捕获模式。");
            if (pageHeader[4] != 0)
                throw new InvalidDataException($"不支持的 Ogg 结构版本 {pageHeader[4]}。");

            var headerType = pageHeader[5];
            if ((headerType & ~0x07) != 0)
                throw new InvalidDataException($"Ogg 页头包含未知标志 0x{headerType:X2}。");

            var continued = (headerType & 0x01) != 0;
            var bos = (headerType & 0x02) != 0;
            var eos = (headerType & 0x04) != 0;

            var granule = BinaryPrimitives.ReadInt64LittleEndian(pageHeader[6..]);
            var serial = BinaryPrimitives.ReadUInt32LittleEndian(pageHeader[14..]);
            var sequence = BinaryPrimitives.ReadUInt32LittleEndian(pageHeader[18..]);
            var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(pageHeader[22..]);
            var segmentCount = pageHeader[26];

            if (pages.Count == 0)
            {
                if (!bos || continued)
                    throw new InvalidDataException("Ogg 首页必须标记 BOS 且不可为续页。");
                expectedSerial = serial;
            }
            else
            {
                if (bos)
                    throw new InvalidDataException("不支持多流复用或拼接的 Ogg 文件。");
                if (serial != expectedSerial)
                    throw new InvalidDataException("Ogg 页序列号不一致，仅支持单逻辑流。");
            }

            if (sequence != expectedSequence)
                throw new InvalidDataException("Ogg 页序号不连续。");
            if (continued != inPacket)
                throw new InvalidDataException("Ogg 页续包标志与上一页封包状态不一致。");
            if (granule < -1)
                throw new InvalidDataException("Ogg 页 granule 位置无效。");

            var segmentTableStart = offset + PageHeaderMinSize;
            if (data.Length - segmentTableStart < segmentCount)
                throw new InvalidDataException("Ogg 段表截断。");

            var segments = data.Slice(segmentTableStart, segmentCount);
            var bodyLength = 0;
            for (var i = 0; i < segments.Length; i++)
                bodyLength += segments[i];

            var bodyStart = segmentTableStart + segmentCount;
            if (data.Length - bodyStart < bodyLength)
                throw new InvalidDataException("Ogg 页体截断。");

            var pageLength = PageHeaderMinSize + segmentCount + bodyLength;
            if (ComputeCrc(data.Slice(offset, pageLength)) != expectedCrc)
                throw new InvalidDataException($"偏移 0x{offset:X} 处的 Ogg 页 CRC32 校验失败。");

            var body = data.Slice(bodyStart, bodyLength);
            var bodyOffset = 0;
            var pageCompletedHeader3 = false;
            var pagePacketCount = 0;

            for (var i = 0; i < segments.Length; i++)
            {
                var lacing = segments[i];
                var segmentBytes = body.Slice(bodyOffset, lacing);
                bodyOffset += lacing;

                if (pageCompletedHeader3)
                    throw new InvalidDataException("Vorbis Setup 头结束后同一 Ogg 页不可混入音频包。");

                if (headersCompleted < 3)
                {
                    if (packetBuffer.Count + lacing > MaximumHeaderPacketBytes)
                        throw new InvalidDataException("Vorbis 头封包超出允许大小上限。");
                    for (var b = 0; b < segmentBytes.Length; b++)
                        packetBuffer.Add(segmentBytes[b]);

                    if (lacing < 255)
                    {
                        inPacket = false;
                        pagePacketCount++;
                        var packet = packetBuffer.ToArray();
                        packetBuffer.Clear();

                        if (headersCompleted == 0)
                        {
                            if (pages.Count != 0 || pagePacketCount != 1 || i != segments.Length - 1)
                                throw new InvalidDataException("Vorbis 标识头必须独占 Ogg 首页。");
                            audioInfo = ParseIdentificationPacket(packet);
                            headersCompleted = 1;
                        }
                        else if (headersCompleted == 1)
                        {
                            ParseCommentPacket(packet, loopTags);
                            headersCompleted = 2;
                        }
                        else
                        {
                            ParseSetupPacket(packet);
                            headersCompleted = 3;
                            pageCompletedHeader3 = true;
                        }
                    }
                    else
                    {
                        inPacket = true;
                    }
                }
                else
                {
                    if (!inPacket)
                    {
                        if (lacing == 0)
                            throw new InvalidDataException("Vorbis 音频包不可为空。");
                        if ((segmentBytes[0] & 0x01) != 0)
                            throw new InvalidDataException("Vorbis 音频包起始位必须为 0。");
                        audioPacketCount++;
                    }

                    inPacket = lacing == 255;
                }
            }

            if (headersCompleted < 3)
            {
                if (granule is not (0 or -1))
                    throw new InvalidDataException("Vorbis 头页的 granule 位置必须为 0 或 -1。");
                if (pages.Count == 0 && (granule != 0 || eos))
                    throw new InvalidDataException("Vorbis 标识头页必须为非 EOS 且 granule 为 0。");
            }
            else if (pageCompletedHeader3)
            {
                if (granule != 0)
                    throw new InvalidDataException("Vorbis Setup 头结束页的 granule 位置必须为 0。");
                if (eos)
                    throw new InvalidDataException("Ogg Vorbis 仅包含头页，缺少音频数据。");
                headerLength = offset + pageLength;
            }
            else
            {
                if (granule >= 0)
                {
                    if (granule < lastGranule)
                        throw new InvalidDataException("Ogg Vorbis 音频页的 granule 位置未单调递增。");
                    lastGranule = granule;
                }
            }

            pages.Add(new OggPage(offset, continued, granule));
            seenEos = eos;
            expectedSequence++;
            offset += pageLength;
        }

        if (!seenEos)
            throw new InvalidDataException("Ogg Vorbis 缺少 EOS 结束页。");
        if (inPacket)
            throw new InvalidDataException("Ogg Vorbis 末尾存在未闭合封包。");
        if (headersCompleted != 3 || audioInfo is null || headerLength <= 0 || headerLength >= data.Length)
            throw new InvalidDataException("Ogg Vorbis 缺少完整的三段头封包或音频页。");
        if (audioPacketCount == 0 || lastGranule <= 0)
            throw new InvalidDataException("Ogg Vorbis 不包含有效采样。");

        return new OggVorbis(audioInfo, headerLength, pages);
    }

    private static ScdAudioInfo ParseIdentificationPacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length != IdentificationPacketSize
            || packet[0] != 0x01
            || !packet.Slice(1, 6).SequenceEqual("vorbis"u8))
            throw new InvalidDataException("Ogg 首包不是有效的 Vorbis 标识头（可能为 Opus 或其他编码）。");

        var version = BinaryPrimitives.ReadUInt32LittleEndian(packet[7..]);
        if (version != 0)
            throw new InvalidDataException($"不支持的 Vorbis 版本 {version}。");

        var channels = packet[11];
        var sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(packet[12..]);
        if (sampleRate > int.MaxValue || !IsSupportedFormat(channels, (int)sampleRate))
            throw new NotSupportedException($"不支持的 Vorbis 参数：{channels} 声道、{sampleRate} Hz。");

        var blockSizes = packet[28];
        var block0 = blockSizes & 0x0F;
        var block1 = (blockSizes >> 4) & 0x0F;
        if (block0 < 6 || block0 > 13 || block1 < 6 || block1 > 13 || block0 > block1)
            throw new InvalidDataException("Vorbis 标识头的块大小指数无效。");
        if ((packet[29] & 0x01) == 0)
            throw new InvalidDataException("Vorbis 标识头缺少帧尾标志位。");

        return new ScdAudioInfo(channels, (int)sampleRate);
    }

    private static void ParseCommentPacket(ReadOnlySpan<byte> packet, Dictionary<string, long>? loopTags)
    {
        if (packet.Length < 7 || packet[0] != 0x03 || !packet.Slice(1, 6).SequenceEqual("vorbis"u8))
            throw new InvalidDataException("缺少有效的 Vorbis 注释头。");

        var pos = 7;
        if (packet.Length - pos < 4)
            throw new InvalidDataException("Vorbis 注释头缺少厂商字符串长度。");
        var vendorLength = BinaryPrimitives.ReadUInt32LittleEndian(packet[pos..]);
        pos += 4;
        if (vendorLength > (uint)(packet.Length - pos))
            throw new InvalidDataException("Vorbis 注释头厂商字符串越界。");
        pos += (int)vendorLength;

        if (packet.Length - pos < 4)
            throw new InvalidDataException("Vorbis 注释头缺少标签数量字段。");
        var commentCount = BinaryPrimitives.ReadUInt32LittleEndian(packet[pos..]);
        pos += 4;
        if (commentCount > (uint)(packet.Length - pos) / 4)
            throw new InvalidDataException("Vorbis 注释标签数量超出封包长度。");

        for (uint i = 0; i < commentCount; i++)
        {
            if (packet.Length - pos < 4)
                throw new InvalidDataException("Vorbis 注释标签长度字段越界。");
            var length = BinaryPrimitives.ReadUInt32LittleEndian(packet[pos..]);
            pos += 4;
            if (length > (uint)(packet.Length - pos))
                throw new InvalidDataException("Vorbis 注释标签内容越界。");

            var entry = packet.Slice(pos, (int)length);
            pos += (int)length;
            CheckForLoopComment(entry, loopTags);
        }

        if (pos >= packet.Length || (packet[pos] & 0x01) == 0)
            throw new InvalidDataException("Vorbis 注释头缺少帧尾标志位。");
    }

    private static void CheckForLoopComment(ReadOnlySpan<byte> entry, Dictionary<string, long>? loopTags)
    {
        var separator = entry.IndexOf((byte)'=');
        if (separator <= 0)
            return;

        var key = Encoding.ASCII.GetString(entry[..separator]);
        if (!key.Equals("LOOPSTART", StringComparison.OrdinalIgnoreCase)
            && !key.Equals("LOOPEND", StringComparison.OrdinalIgnoreCase)
            && !key.Equals("LOOPLENGTH", StringComparison.OrdinalIgnoreCase))
            return;

        var value = Encoding.UTF8.GetString(entry[(separator + 1)..]).Trim();
        if (string.IsNullOrEmpty(value))
            return;
        if (loopTags != null)
        {
            if (!long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var samples) ||
                !loopTags.TryAdd(key, samples))
                throw new InvalidDataException("Vorbis 循环采样位置无效或重复。");
        }
        else if (value != "0")
            throw new NotSupportedException($"暂不支持携带循环标签（{key}={value}）的 Ogg Vorbis 音频。");
    }

    private static void ParseSetupPacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 8 || packet[0] != 0x05 || !packet.Slice(1, 6).SequenceEqual("vorbis"u8))
            throw new InvalidDataException("缺少有效的 Vorbis Setup 头。");
    }

    private static uint ComputeCrc(ReadOnlySpan<byte> page)
    {
        uint crc = 0;
        var table = CrcTable;
        for (var i = 0; i < page.Length; i++)
        {
            var value = (uint)(i is >= 22 and < 26 ? 0 : page[i]);
            crc = (crc << 8) ^ table[((crc >> 24) & 0xFF) ^ value];
        }

        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var value = i << 24;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 0x8000_0000u) != 0 ? (value << 1) ^ 0x04C1_1DB7u : value << 1;
            table[i] = value;
        }

        return table;
    }
}

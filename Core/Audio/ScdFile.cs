using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace DJstudio.Core.Audio;

public enum ScdCodec { Vorbis = 6, MsAdpcm = 12 }

public enum ScdAudioType
{
    KeepTemplate = 0,
    BgmDucking = 1,
    Bgm = 2,
    Se = 3,
    Voice = 4,
    System = 5,
    Ambient = 6,
}

public sealed record ScdSoundOptions(
    bool Loop = false,
    ScdAudioType AudioType = ScdAudioType.KeepTemplate,
    float? Volume = null);

public sealed record ScdTemplateMetadata(int AudioCount, byte BusNumber, float Volume);

public sealed record ScdAudioInfo(int Channels, int SampleRate, ScdCodec Codec = ScdCodec.Vorbis, int BlockAlign = 0);

/// <summary>Inspects and replaces the physically last Audio entry in a supported FFXIV SCD bank.</summary>
public static class ScdFile
{
    private const int ContainerHeaderSize = 0x30;
    private const int DirectorySize = 0x20;
    private const int AudioHeaderSize = 0x20;
    private const int VorbisHeaderSize = 0x20;
    private const int MaximumSeekEntries = 262_144;

    /// <param name="template">The complete SCD file.</param>
    /// <param name="audioIndex">The zero-based slot in the Audio offset table, including empty slots.</param>
    public static ScdAudioInfo Inspect(byte[] template, int audioIndex)
        => ReadTemplate(template, audioIndex).Audio;

    public static ScdTemplateMetadata? TryReadMetadata(byte[] template)
    {
        if (template is null || template.Length < ContainerHeaderSize + DirectorySize + sizeof(int))
            return null;
        ReadOnlySpan<byte> file = template;
        if (!file[..8].SequenceEqual("SEDBSSCF"u8))
            return null;
        var soundCount = ReadUShort(file, ContainerHeaderSize);
        var audioCount = ReadUShort(file, ContainerHeaderSize + 4);
        if (soundCount == 0 || audioCount == 0)
            return null;
        var soundOffset = ReadInt(file, ContainerHeaderSize + DirectorySize);
        if (soundOffset <= 0 || soundOffset + 0x10 > file.Length)
            return null;
        var bus = file[soundOffset + 1];
        var volume = BinaryPrimitives.ReadSingleLittleEndian(file[(soundOffset + 0x08)..]);
        if (!float.IsFinite(volume) || volume <= 0f || volume > 4f)
            volume = 0.75f;
        return new ScdTemplateMetadata(audioCount, bus, volume);
    }

    /// <param name="template">The complete SCD file.</param>
    /// <param name="audioIndex">The zero-based slot in the Audio offset table, including empty slots.</param>
    /// <param name="ogg">A complete, single-stream non-looping Ogg Vorbis file matching the entry.</param>
    /// <param name="options">Optional loop, audio bus type, and volume overrides.</param>
    public static byte[] ReplaceVorbis(byte[] template, int audioIndex, byte[] ogg, ScdSoundOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(ogg);
        var entry = ReadTemplate(template, audioIndex);
        if (entry.Audio.Codec != ScdCodec.Vorbis)
            throw new NotSupportedException("此模板需要 MS ADPCM 编码。");
        var vorbis = OggVorbis.Read(ogg);
        if (vorbis.Audio != entry.Audio)
            throw new InvalidDataException($"Ogg Vorbis 是 {vorbis.Audio.Channels} 声道、{vorbis.Audio.SampleRate} Hz，模板要求 {entry.Audio.Channels} 声道、{entry.Audio.SampleRate} Hz。");

        var splitSize = entry.Mode == 0 ? 0 : vorbis.HeaderLength;
        var payloadSize = ogg.Length - splitSize;
        var seeks = BuildSeekTable(vorbis, splitSize, entry.SeekInterval);
        var seekSize = seeks.Count * sizeof(int);
        var subInfoSize = VorbisHeaderSize + seekSize + splitSize;
        var miniHeader = entry.Offset + AudioHeaderSize;
        var seekStart = miniHeader + VorbisHeaderSize;
        var result = AllocateReplacement(template, entry, subInfoSize, payloadSize, seekStart);
        WriteInt(result, miniHeader + 0x10, seekSize);
        WriteInt(result, miniHeader + 0x14, splitSize);
        for (var i = 0; i < seeks.Count; i++)
            WriteInt(result, seekStart + i * sizeof(int), seeks[i]);

        var outputOgg = result.AsSpan(seekStart + seekSize, ogg.Length);
        ogg.CopyTo(outputOgg);
        ScdVorbisXor.Transform(outputOgg, entry.Mode, entry.XorByte, splitSize, payloadSize);
        ApplySoundOptions(result, entry.Offset, payloadSize, options);
        return result;
    }

    public static byte[] ReplaceAdpcm(byte[] template, int audioIndex, byte[] wave, ScdSoundOptions? options = null)
    {
        var entry = ReadTemplate(template, audioIndex);
        if (entry.Audio.Codec != ScdCodec.MsAdpcm)
            throw new NotSupportedException("此模板需要 Vorbis 编码。");
        var (format, data) = AdpcmWave.Read(wave);
        var encoded = AdpcmWave.ReadFormat(format.Span);
        if (encoded.Channels != entry.Audio.Channels || encoded.SampleRate != entry.Audio.SampleRate ||
            data.Length == 0 || data.Length % encoded.BlockAlign != 0)
            throw new InvalidDataException("MS ADPCM 编码输出的声道、采样率或数据块不完整。");

        var headerEnd = entry.Offset + AudioHeaderSize;
        var result = AllocateReplacement(template, entry, format.Length, data.Length, headerEnd);
        format.Span.CopyTo(result.AsSpan(headerEnd));
        data.Span.CopyTo(result.AsSpan(headerEnd + format.Length));
        ApplySoundOptions(result, entry.Offset, data.Length, options);
        return result;
    }

    /// <summary>
    /// Creates a complete single-entry SEDBSSCF v3 Vorbis SCD with genuine Layout, SoundEntry,
    /// TrackEntry (proper KeyOn/LoopStart/Interval/LoopEnd or KeyOn/Interval/KeyOff), and Attribute sections.
    /// </summary>
    public static byte[] CreateVorbis(byte[] ogg, ScdSoundOptions? options = null, byte defaultBus = 16, float defaultVolume = 0.75f)
    {
        ArgumentNullException.ThrowIfNull(ogg);
        var vorbis = OggVorbis.Read(ogg);
        const float seekInterval = 1.0f;
        var seeks = BuildSeekTable(vorbis, splitSize: 0, seekInterval);
        var seekSize = seeks.Count * sizeof(int);
        var subInfoSize = VorbisHeaderSize + seekSize;

        var loop = options?.Loop ?? false;
        var bus = ResolveBusNumber(options?.AudioType ?? ScdAudioType.KeepTemplate, defaultBus);
        var volume = ResolveVolume(options?.Volume, defaultVolume);
        var useBusDucking = bus == 16;

        long maxGranule = 0;
        foreach (var page in vorbis.Pages)
        {
            if (page.Granule > maxGranule)
                maxGranule = page.Granule;
        }
        var durationMs = maxGranule > 0
            ? (int)Math.Clamp(maxGranule * 1000L / vorbis.Audio.SampleRate, 1_000L, int.MaxValue - 10_000L)
            : 180_000;

        const int soundTable = 0x50;
        const int trackTable = 0x60;
        const int audioTable = 0x70;
        const int layoutTable = 0x80;
        const int attrTable = 0x90;
        const int layoutEntry = 0xA0;  // 0x80 bytes
        const int soundEntry = 0x120;  // 0x30 bytes
        const int trackEntry = 0x150;  // 0x70 bytes
        const int attrEntry = 0x1C0;   // 0x80 bytes
        const int audioEntry = 0x240;

        var miniHeader = audioEntry + AudioHeaderSize;
        var seekStart = miniHeader + VorbisHeaderSize;
        var rawSize = (long)seekStart + seekSize + ogg.Length;
        var physicalSize = (rawSize + 15) & ~15L;
        if (physicalSize > Array.MaxLength)
            throw new InvalidDataException("生成的 SCD 超出可写文件大小。");

        var result = new byte[(int)physicalSize];

        // SEDBSSCF v3 header
        "SEDBSSCF"u8.CopyTo(result);
        WriteInt(result, 0x08, 3);
        result[0x0D] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(0x0E), ContainerHeaderSize);
        WriteInt(result, 0x10, result.Length);

        // Directory: 1 sound, 1 track, 1 audio + layout + attribute tables.
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(0x30), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(0x32), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(0x34), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(0x36), 0x270C);
        WriteInt(result, 0x38, trackTable);
        WriteInt(result, 0x3C, audioTable);
        WriteInt(result, 0x40, layoutTable);
        WriteInt(result, 0x44, 0);
        WriteInt(result, 0x48, attrTable);
        WriteInt(result, soundTable, soundEntry);
        WriteInt(result, trackTable, trackEntry);
        WriteInt(result, audioTable, audioEntry);
        WriteInt(result, layoutTable, layoutEntry);
        WriteInt(result, attrTable, attrEntry);

        // Standard SE Layout entry (0xA0..0x11F).
        StandardLayoutTemplate.CopyTo(result.AsSpan(layoutEntry));

        // SoundEntry (0x120..0x14F): trackCount=1, BusNumber, Priority=194, Type=Normal(1).
        result[soundEntry] = 1;
        result[soundEntry + 1] = bus;
        result[soundEntry + 2] = 0xC2;
        result[soundEntry + 3] = 1;
        var attributes = (loop ? 0x0001 : 0) | (useBusDucking ? 0x0400 : 0);
        WriteInt(result, soundEntry + 0x04, attributes);
        BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(soundEntry + 0x08), volume);
        BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(soundEntry + 0x0C), 1); // LocalNumber
        if (useBusDucking)
        {
            // SoundBusDucking (16 bytes at 0x130) followed by SoundTracks { TrackIndex=0, AudioIndex=0 } at 0x140.
            result[soundEntry + 0x10] = 0x10;
            result[soundEntry + 0x11] = 0x01;
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(soundEntry + 0x14), 0x04B0);
        }

        // TrackEntry (0x150..0x1BF): genuine SE sequencer init + KeyOn + loop or full-duration playback.
        StandardTrackPrefix.CopyTo(result.AsSpan(trackEntry));
        var cmd = trackEntry + StandardTrackPrefix.Length; // 0x19E
        if (loop)
        {
            // Interval(1000ms) -> LoopStart(0, 0) -> Interval(durationMs) -> LoopEnd -> End
            WriteUShort(result, cmd, 0x0003);
            WriteInt(result, cmd + 2, 1_000);
            cmd += 6;
            WriteUShort(result, cmd, 0x000D);
            WriteInt(result, cmd + 2, 0);
            WriteInt(result, cmd + 6, 0);
            cmd += 10;
            WriteUShort(result, cmd, 0x0003);
            WriteInt(result, cmd + 2, durationMs);
            cmd += 6;
            WriteUShort(result, cmd, 0x000E);
            cmd += 2;
            WriteUShort(result, cmd, 0x0000);
        }
        else
        {
            // Interval(durationMs + 500ms) -> KeyOff -> End
            WriteUShort(result, cmd, 0x0003);
            WriteInt(result, cmd + 2, durationMs + 500);
            cmd += 6;
            WriteUShort(result, cmd, 0x000C);
            cmd += 2;
            WriteUShort(result, cmd, 0x0000);
        }

        // Standard SE Attribute entry (0x1C0..0x23F).
        StandardAttributeTemplate.CopyTo(result.AsSpan(attrEntry));

        // AudioEntry (0x240): Vorbis, mode=0, LoopStart=0, LoopEnd = loop ? ogg.Length : 0.
        WriteInt(result, audioEntry, ogg.Length);
        WriteInt(result, audioEntry + 0x04, vorbis.Audio.Channels);
        WriteInt(result, audioEntry + 0x08, vorbis.Audio.SampleRate);
        WriteInt(result, audioEntry + 0x0C, (int)ScdCodec.Vorbis);
        WriteInt(result, audioEntry + 0x10, 0);
        WriteInt(result, audioEntry + 0x14, loop ? ogg.Length : 0);
        WriteInt(result, audioEntry + 0x18, subInfoSize);

        BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(miniHeader + 0x0C), seekInterval);
        WriteInt(result, miniHeader + 0x10, seekSize);
        for (var i = 0; i < seeks.Count; i++)
            WriteInt(result, seekStart + i * sizeof(int), seeks[i]);
        ogg.CopyTo(result.AsSpan(seekStart + seekSize));
        return result;
    }

    public static byte ResolveBusNumber(ScdAudioType type, byte fallback) => type switch
    {
        ScdAudioType.BgmDucking => 16,
        ScdAudioType.Bgm => 1,
        ScdAudioType.Se => 2,
        ScdAudioType.Voice => 3,
        ScdAudioType.System => 4,
        ScdAudioType.Ambient => 5,
        _ => fallback,
    };

    public static float ResolveVolume(float? overrideVolume, float fallback)
        => Math.Clamp(overrideVolume ?? fallback, 0.05f, 4.0f);

    private static void ApplySoundOptions(byte[] scd, int audioOffset, int loopEndBytes, ScdSoundOptions? options)
    {
        var loop = options?.Loop ?? false;
        WriteInt(scd, audioOffset + 0x10, 0);
        WriteInt(scd, audioOffset + 0x14, loop ? loopEndBytes : 0);

        if (options is null)
            return;

        const int soundTable = ContainerHeaderSize + DirectorySize;
        var soundCount = ReadUShort(scd, ContainerHeaderSize);
        for (var i = 0; i < soundCount; i++)
        {
            var tablePos = soundTable + i * sizeof(int);
            if (tablePos + sizeof(int) > scd.Length)
                break;
            var soundOffset = ReadInt(scd, tablePos);
            if (soundOffset <= 0 || soundOffset + 0x10 > audioOffset)
                continue;

            // SoundEntry layout: +0x00 trackCount, +0x01 BusNumber, +0x02 Priority, +0x03 Type, +0x04 Attributes(int), +0x08 Volume(float).
            if (options.AudioType != ScdAudioType.KeepTemplate)
                scd[soundOffset + 1] = ResolveBusNumber(options.AudioType, scd[soundOffset + 1]);

            var attributes = ReadInt(scd, soundOffset + 0x04);
            const int attrLoop = 0x0001;
            if (loop)
                attributes |= attrLoop;
            else
                attributes &= ~attrLoop;
            WriteInt(scd, soundOffset + 0x04, attributes);

            if (options.Volume is { } volume)
                BinaryPrimitives.WriteSingleLittleEndian(scd.AsSpan(soundOffset + 0x08), Math.Clamp(volume, 0.05f, 4.0f));
        }
    }

    private static readonly byte[] StandardLayoutTemplate =
    [
        0x80, 0x00, 0x03, 0x01, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x80, 0x3F, 0x00, 0x00, 0x80, 0x3F, 0x00, 0x00, 0x80, 0x3F, 0x00, 0x00, 0x80, 0x3F,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x80, 0x3F,
        0x00, 0x00, 0x40, 0x40, 0x00, 0x00, 0x48, 0x43, 0x00, 0x00, 0x20, 0x41, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x80, 0x3F, 0x00, 0x00, 0x80, 0x3F, 0x00, 0x00, 0x80, 0x3F, 0x00, 0x00, 0x80, 0x3F,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xCD, 0xCC, 0x4C, 0x3E, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0xD0, 0x07, 0xD0, 0x07, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    ];

    private static readonly byte[] StandardTrackPrefix =
    [
        0x2F, 0x00, 0x0B, 0x00, 0x05, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1D, 0x00, 0x03, 0x00, 0x00, 0x00,
        0x1D, 0x00, 0x02, 0x00, 0x00, 0x00, 0x1D, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
        0x80, 0x3F, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x80, 0x3F, 0x00, 0x00, 0x00, 0x00,
        0x06, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x21, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x3F, 0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x07, 0x00,
    ];

    private static readonly byte[] StandardAttributeTemplate =
    [
        0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x40, 0x40, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x40, 0x40, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x40, 0x40, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x40, 0x40, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    ];

    private static void WriteUShort(byte[] data, int offset, ushort value)
        => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), value);

    private static byte[] AllocateReplacement(byte[] template, TemplateEntry entry, int subInfoSize, int payloadSize, int prefixSize)
    {
        var rawSize = (long)entry.Offset + AudioHeaderSize + subInfoSize + payloadSize;
        var physicalSize = entry.PadLastEntry ? (rawSize + 15) & ~15L : rawSize;
        if (physicalSize > Array.MaxLength)
            throw new InvalidDataException("替换后的 SCD 超出可写文件大小。");

        var result = new byte[(int)physicalSize];
        template.AsSpan(0, prefixSize).CopyTo(result);
        var reportedSize = result.Length;
        if (entry.ExcludesAlignmentBytes)
        {
            var totalPadding = entry.PreviousAlignmentBytes + (int)(physicalSize - rawSize);
            reportedSize -= totalPadding & ~15;
        }
        WriteInt(result, 0x10, reportedSize);
        WriteInt(result, entry.Offset, payloadSize);
        WriteInt(result, entry.Offset + 0x18, subInfoSize);
        return result;
    }

    private static TemplateEntry ReadTemplate(byte[] template, int audioIndex)
    {
        ArgumentNullException.ThrowIfNull(template);
        ReadOnlySpan<byte> file = template;
        if (file.Length < ContainerHeaderSize + DirectorySize || !file[..8].SequenceEqual("SEDBSSCF"u8))
            throw new InvalidDataException("缺少完整的 SEDBSSCF 文件头。");
        if (ReadInt(file, 8) != 3 || file[0x0C] != 0 || file[0x0D] != 4 || ReadUShort(file, 0x0E) != ContainerHeaderSize)
            throw new NotSupportedException("仅支持 SEDB v3、小端、SSCF 版本字段为 4、目录位于 0x30 的 FFXIV SCD。");

        var directory = ContainerHeaderSize;
        var soundCount = ReadUShort(file, directory);
        var trackCount = ReadUShort(file, directory + 2);
        var audioCount = ReadUShort(file, directory + 4);
        if ((uint)audioIndex >= audioCount)
            throw new ArgumentOutOfRangeException(nameof(audioIndex), audioIndex, $"Audio 表有 {audioCount} 个槽位，索引从零开始。");

        var sounds = directory + DirectorySize;
        var tracks = EndOfTable(file, sounds, soundCount);
        CheckTablePointer(file, directory + 8, tracks, trackCount);
        var audio = EndOfTable(file, tracks, trackCount);
        CheckTablePointer(file, directory + 0x0C, audio, audioCount);
        var tableEnd = EndOfTable(file, audio, audioCount);
        var layouts = ReadInt(file, directory + 0x10);
        if (layouts != 0)
        {
            if (layouts != tableEnd)
                throw new NotSupportedException("Layout 偏移表不在受支持的顺序位置。");
            tableEnd = EndOfTable(file, layouts, soundCount);
        }

        var selected = ReadInt(file, audio + audioIndex * sizeof(int));
        if (selected == 0)
            throw new NotSupportedException($"Audio 索引 {audioIndex} 是空槽位。");
        var positions = new List<int>(audioCount);
        for (var slot = 0; slot < audioCount; slot++)
        {
            var position = ReadInt(file, audio + slot * sizeof(int));
            if (position == 0)
                continue;
            if (position < tableEnd || position > file.Length - AudioHeaderSize || (position & 15) != 0)
                throw new InvalidDataException($"Audio 索引 {slot} 的条目偏移无效。");
            positions.Add(position);
        }

        positions.Sort();
        var firstAudio = positions[0];
        var firstRecord = firstAudio;
        CheckMetadataOffsets(file, sounds, soundCount, tableEnd, firstAudio, ref firstRecord);
        CheckMetadataOffsets(file, tracks, trackCount, tableEnd, firstAudio, ref firstRecord);
        if (layouts != 0)
            CheckMetadataOffsets(file, layouts, soundCount, tableEnd, firstAudio, ref firstRecord);
        var attributes = ReadInt(file, directory + 0x18);
        if (attributes != 0)
        {
            if (attributes != tableEnd || attributes >= firstRecord || ((firstRecord - attributes) & 15) != 0)
                throw new NotSupportedException("Attribute 偏移表的边界不符合受支持的布局。");
            var attributeCount = (firstRecord - attributes) / sizeof(int);
            tableEnd = firstRecord;
            CheckMetadataOffsets(file, attributes, attributeCount, tableEnd, firstAudio, ref firstRecord);
        }

        var routing = ReadInt(file, directory + 0x14);
        if (routing != 0 && (routing < tableEnd || routing >= firstAudio))
            throw new NotSupportedException("Routing 数据位于受支持的元数据区之外。");

        if (selected != positions[^1])
            throw new NotSupportedException($"Audio 索引 {audioIndex} 不是文件中物理位置最后的条目。");

        var previousAlignment = 0;
        var end = 0;
        for (var i = 0; i < positions.Count; i++)
        {
            var position = positions[i];
            var limit = i + 1 < positions.Count ? positions[i + 1] : file.Length;
            var dataLength = ReadInt(file, position);
            var subInfoLength = ReadInt(file, position + 0x18);
            var endOffset = (long)position + AudioHeaderSize + subInfoLength + dataLength;
            if (dataLength < 0 || subInfoLength < 0 || endOffset > limit)
                throw new InvalidDataException("SCD Audio 条目的长度越界，或多个条目重叠。");
            end = (int)endOffset;
            if (i == positions.Count - 1)
                break;
            previousAlignment += limit - end <= 15 ? limit - end : 0;
        }

        var padded = Align16(end) == file.Length || file.Length > end;
        if (!IsZero(file[end..]))
            throw new NotSupportedException("末尾 Audio 条目后存在非零尾部数据。");
        var declaredSize = ReadInt(file, 0x10);
        var excludesAlignment = declaredSize != file.Length;
        if (declaredSize <= 0 || declaredSize > file.Length)
            throw new InvalidDataException("SCD 文件头记录的长度超出物理文件大小。");

        var codec = (ScdCodec)ReadInt(file, selected + 0x0C);
        if (codec is not (ScdCodec.Vorbis or ScdCodec.MsAdpcm))
            throw new NotSupportedException($"Audio 索引 {audioIndex} 使用不支持的编码 0x{(int)codec:X}。");
        // Only the known version flag may coexist with a marker-free, unsplit Audio entry.
        if ((ReadInt(file, selected + 0x1C) & ~0x01000000) != 0)
            throw new NotSupportedException("SCD Audio 条目含有 aux、Marker、声道拆分或未知标志。");

        var info = new ScdAudioInfo(ReadInt(file, selected + 4), ReadInt(file, selected + 8));
        if (!OggVorbis.IsSupportedFormat(info.Channels, info.SampleRate))
            throw new NotSupportedException($"SCD Audio 的 {info.Channels} 声道、{info.SampleRate} Hz 超出支持范围。");

        var mini = selected + AudioHeaderSize;
        var subSize = ReadInt(file, selected + 0x18);
        if (codec == ScdCodec.MsAdpcm)
        {
            var adpcm = AdpcmWave.ReadFormat(file.Slice(mini, subSize));
            var length = ReadInt(file, selected);
            if (adpcm.Channels != info.Channels || adpcm.SampleRate != info.SampleRate ||
                length == 0 || length % adpcm.BlockAlign != 0)
                throw new InvalidDataException("模板 MS ADPCM 子头和 Audio 条目不一致。");
            return new TemplateEntry(selected, adpcm, 0, 0, 0, padded, excludesAlignment, previousAlignment);
        }
        if (subSize < VorbisHeaderSize)
            throw new NotSupportedException("SCD Vorbis 缺少新版 0x20 字节的子头。");
        var mode = ReadUShort(file, mini);
        var xorByte = file[mini + 2];
        if (mode is not (0 or 0x2002 or 0x2003) || (mode != 0x2003 && file[mini + 3] != 0) || (mode != 0x2002 && xorByte != 0)
            || ReadInt(file, mini + 4) != 0 || ReadInt(file, mini + 8) != 0)
            throw new NotSupportedException("SCD Vorbis 子头含有未知编码模式或 XOR 元数据。");
        var interval = BinaryPrimitives.ReadSingleLittleEndian(file[(mini + 0x0C)..]);
        var seekSize = ReadInt(file, mini + 0x10);
        var splitSize = ReadInt(file, mini + 0x14);
        if (!float.IsFinite(interval) || interval < 0.02f || seekSize < 0 || seekSize % sizeof(int) != 0 || seekSize > MaximumSeekEntries * sizeof(int)
            || splitSize < 0 || (mode == 0) != (splitSize == 0) || VorbisHeaderSize + (long)seekSize + splitSize != subSize)
            throw new InvalidDataException("SCD Vorbis 子头的寻址间隔、寻址表或头部长度无效。");
        var oggStart = mini + VorbisHeaderSize + seekSize;
        var encoded = file[oggStart..end];
        if (encoded.Length > OggVorbis.MaximumBytes)
            throw new NotSupportedException("模板 Vorbis 数据超出 128 MiB 上限。");

        var vorbis = ReadStoredOgg(encoded, mode, xorByte, splitSize);
        if (vorbis.Audio != info || (mode != 0 && vorbis.HeaderLength != splitSize))
            throw new InvalidDataException("模板 Vorbis 页边界、声道或采样率与 SCD 条目不一致。");
        ValidateSeekOffsets(file.Slice(mini + VorbisHeaderSize, seekSize), vorbis, splitSize);
        return new TemplateEntry(selected, info, mode, xorByte, interval, padded, excludesAlignment, previousAlignment);
    }

    internal static OggVorbis ReadStoredOgg(ReadOnlySpan<byte> encoded, int mode, byte xorByte, int splitSize,
        Dictionary<string, long>? loopTags = null)
    {
        if (mode == 0 || (mode == 0x2002 && xorByte == 0))
            return OggVorbis.Read(encoded, loopTags);

        var decoded = encoded.ToArray();
        ScdVorbisXor.Transform(decoded, mode, xorByte, splitSize, decoded.Length - splitSize);
        return OggVorbis.Read(decoded, loopTags);
    }

    private static List<int> BuildSeekTable(OggVorbis ogg, int splitSize, float interval)
    {
        var result = new List<int> { 0 };
        var lastIndependentPage = 0;
        foreach (var page in ogg.Pages)
        {
            if (page.Offset < ogg.HeaderLength)
                continue;
            if (!page.Continued)
                lastIndependentPage = page.Offset - splitSize;
            if (page.Granule < 0)
                continue;

            var time = (double)page.Granule / ogg.Audio.SampleRate;
            while (interval * (double)result.Count - time < 0.02)
            {
                if (result.Count == MaximumSeekEntries)
                    throw new NotSupportedException("音频时长超出 SCD 模板寻址表的支持范围。");
                result.Add(lastIndependentPage);
            }
        }

        return result;
    }

    private static void ValidateSeekOffsets(ReadOnlySpan<byte> table, OggVorbis ogg, int splitSize)
    {
        var previous = 0;
        var page = 0;
        for (var offset = 0; offset < table.Length; offset += sizeof(int))
        {
            var value = ReadInt(table, offset);
            if (value < previous || (long)value + splitSize > int.MaxValue)
                throw new InvalidDataException("模板 Vorbis 寻址偏移不是递增的有效字节位置。");
            var absolute = value + splitSize;
            while (page < ogg.Pages.Count && ogg.Pages[page].Offset < absolute)
                page++;
            if (page == ogg.Pages.Count || ogg.Pages[page].Offset != absolute)
                throw new InvalidDataException("模板 Vorbis 寻址偏移没有指向 Ogg 页边界。");
            previous = value;
        }
    }

    private static int EndOfTable(ReadOnlySpan<byte> file, int start, int count)
    {
        var end = Align16(start + count * sizeof(int));
        if (end > file.Length)
            throw new InvalidDataException("SCD 偏移表超出文件边界。");
        return end;
    }

    private static void CheckTablePointer(ReadOnlySpan<byte> file, int pointer, int expected, int count)
    {
        var actual = ReadInt(file, pointer);
        if (actual != expected && (count != 0 || actual != 0))
            throw new NotSupportedException("Track 或 Audio 偏移表不在受支持的顺序位置。");
    }

    private static void CheckMetadataOffsets(ReadOnlySpan<byte> file, int start, int count, int minimum, int firstAudio, ref int earliest)
    {
        for (var i = 0; i < count; i++)
        {
            var position = ReadInt(file, start + i * sizeof(int));
            if (position == 0)
                continue;
            if (position < minimum || position >= firstAudio)
                throw new InvalidDataException("SCD 的 Sound、Track、Layout 或 Attribute 记录偏移落在元数据区之外。");
            earliest = Math.Min(earliest, position);
        }
    }

    private static int Align16(int value) => value > int.MaxValue - 15 ? int.MaxValue : (value + 15) & ~15;
    private static bool IsZero(ReadOnlySpan<byte> bytes) => bytes.IndexOfAnyExcept((byte)0) < 0;
    private static ushort ReadUShort(ReadOnlySpan<byte> bytes, int position) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[position..]);
    private static int ReadInt(ReadOnlySpan<byte> bytes, int position) => BinaryPrimitives.ReadInt32LittleEndian(bytes[position..]);
    private static void WriteInt(Span<byte> bytes, int position, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes[position..], value);

    private sealed record TemplateEntry(int Offset, ScdAudioInfo Audio, int Mode, byte XorByte, float SeekInterval,
        bool PadLastEntry, bool ExcludesAlignmentBytes, int PreviousAlignmentBytes);
}

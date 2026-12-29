using System.Buffers.Binary;
using System.Text;
using DJstudio.Core.Mods;

namespace DJstudio.Core.Audio;

/// <summary>
/// Builds and patches FFXIV TMLB timelines (standalone .tmb or embedded inside .pap)
/// to trigger a C063 sound event across the entire emote/action without breaking animations.
/// </summary>
public static class TmbBuilder
{
    private const int TmlbHeaderSize = 12;
    private const int TmdhSize = 0x10;
    private const int TmalSize = 0x10;
    private const int TmacSize = 0x1C;
    private const int TmtrSize = 0x18;
    private const int C063Size = 0x20;
    private const int InsertedBytes = TmtrSize + C063Size; // 0x38 (56 bytes)

    /// <summary>
    /// Creates a minimal standalone TMLB timeline with TMDH -> TMAL -> TMAC -> TMTR -> C063
    /// (Duration = -1 so the sound spans the full action).
    /// </summary>
    public static byte[] CreateSoundTmb(string scdGamePath, int soundIndex = 0)
    {
        var path = PenumbraModFiles.ValidateGamePath(scdGamePath);
        if (soundIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(soundIndex), soundIndex, "Sound 索引不能为负数。");

        const int recordsEnd = TmlbHeaderSize + TmdhSize + TmalSize + TmacSize + TmtrSize + C063Size;
        const int timelineOffset = recordsEnd;
        const int timelineSize = 3 * sizeof(short);
        var pathBytes = Encoding.ASCII.GetBytes(path);
        var stringOffset = timelineOffset + timelineSize;
        var rawLength = stringOffset + pathBytes.Length + 1;
        var totalLength = (rawLength + 3) & ~3;

        var buffer = new byte[totalLength];

        "TMLB"u8.CopyTo(buffer.AsSpan(0, 4));
        WriteInt(buffer, 4, totalLength);
        WriteInt(buffer, 8, 5);

        var tmdh = TmlbHeaderSize;
        "TMDH"u8.CopyTo(buffer.AsSpan(tmdh, 4));
        WriteInt(buffer, tmdh + 4, TmdhSize);
        WriteShort(buffer, tmdh + 8, 1);
        WriteShort(buffer, tmdh + 10, 0);
        WriteShort(buffer, tmdh + 12, 0x46);
        WriteShort(buffer, tmdh + 14, 3);

        var tmal = tmdh + TmdhSize;
        "TMAL"u8.CopyTo(buffer.AsSpan(tmal, 4));
        WriteInt(buffer, tmal + 4, TmalSize);
        WriteInt(buffer, tmal + 8, timelineOffset - (tmal + 8));
        WriteInt(buffer, tmal + 12, 1);

        var tmac = tmal + TmalSize;
        "TMAC"u8.CopyTo(buffer.AsSpan(tmac, 4));
        WriteInt(buffer, tmac + 4, TmacSize);
        WriteShort(buffer, tmac + 8, 2);
        WriteShort(buffer, tmac + 10, 0);
        WriteInt(buffer, tmac + 12, 0);
        WriteInt(buffer, tmac + 16, 0);
        WriteInt(buffer, tmac + 20, (timelineOffset + 2) - (tmac + 8));
        WriteInt(buffer, tmac + 24, 1);

        var tmtr = tmac + TmacSize;
        "TMTR"u8.CopyTo(buffer.AsSpan(tmtr, 4));
        WriteInt(buffer, tmtr + 4, TmtrSize);
        WriteShort(buffer, tmtr + 8, 3);
        WriteShort(buffer, tmtr + 10, 0);
        WriteInt(buffer, tmtr + 12, (timelineOffset + 4) - (tmtr + 8));
        WriteInt(buffer, tmtr + 16, 1);
        WriteInt(buffer, tmtr + 20, 0);

        var c063 = tmtr + TmtrSize;
        WriteC063(buffer, c063, id: 4, stringOffset, soundIndex);

        WriteShort(buffer, timelineOffset, 2);
        WriteShort(buffer, timelineOffset + 2, 3);
        WriteShort(buffer, timelineOffset + 4, 4);

        pathBytes.CopyTo(buffer.AsSpan(stringOffset));
        buffer[stringOffset + pathBytes.Length] = 0;

        return buffer;
    }

    /// <summary>
    /// Losslessly injects a TMTR + C063 (Duration = -1) sound event into an existing TMLB timeline
    /// while preserving all existing animation (C009), VFX (C012/C173), weapon (C043), and other entries.
    /// </summary>
    public static byte[] InjectSoundIntoTmb(ReadOnlySpan<byte> tmb, string scdGamePath, int soundIndex = 0)
    {
        var path = PenumbraModFiles.ValidateGamePath(scdGamePath);
        if (soundIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(soundIndex), soundIndex, "Sound 索引不能为负数。");
        if (tmb.Length < TmlbHeaderSize || !tmb[..4].SequenceEqual("TMLB"u8))
            throw new InvalidDataException("源时间轴缺少有效的 TMLB 文件头。");

        var oldLength = ReadInt(tmb, 4);
        var itemCount = ReadInt(tmb, 8);
        if (oldLength < TmlbHeaderSize || oldLength > tmb.Length || itemCount < 1)
            throw new InvalidDataException("源 TMLB 的长度或条目数量无效。");

        var source = tmb[..oldLength];
        var records = new List<(int Offset, int Size, string Tag)>(itemCount);
        short maxId = 1;
        var firstTmac = -1;
        var offset = TmlbHeaderSize;

        for (var i = 0; i < itemCount; i++)
        {
            if (source.Length - offset < 8)
                throw new InvalidDataException("源 TMLB 记录头越界。");
            var tag = Encoding.ASCII.GetString(source.Slice(offset, 4));
            var size = ReadInt(source, offset + 4);
            if (size < 8 || size > source.Length - offset)
                throw new InvalidDataException($"源 TMLB 记录 {tag} 长度无效。");

            records.Add((offset, size, tag));
            if (tag != "TMAL" && tag != "TMPP" && size >= 10)
            {
                var id = ReadShort(source, offset + 8);
                if (id > maxId)
                    maxId = id;
            }
            if (tag == "TMAC" && size == TmacSize && firstTmac < 0)
                firstTmac = offset;

            offset += size;
        }

        if (firstTmac < 0)
            throw new InvalidDataException("源 TMLB 中未找到 TMAC 节点，无法注入音效轨道。");

        var oldRecordsEnd = offset;
        var trailingLength = oldLength - oldRecordsEnd;

        // Read existing track IDs from the first TMAC.
        var oldTrackRel = ReadInt(source, firstTmac + 20);
        var oldTrackCount = ReadInt(source, firstTmac + 24);
        var oldTrackPos = firstTmac + 8 + oldTrackRel;
        if (oldTrackCount < 0 || oldTrackPos < oldRecordsEnd || oldTrackPos + oldTrackCount * 2 > oldLength)
            throw new InvalidDataException("源 TMLB 的 TMAC 轨道列表越界。");

        // Index existing C063 and TMTR records so repeated publishes never stack duplicate C063 sounds
        // and any previously stacked duplicate C063 tracks are pruned down to a single active sound.
        var c063Entries = new Dictionary<short, (int Duration, string Path, int SoundIndex)>();
        var tmtrSingleEntry = new Dictionary<short, short>();
        foreach (var (recOffset, recSize, tag) in records)
        {
            if (tag == "C063" && recSize == C063Size)
            {
                var id = ReadShort(source, recOffset + 8);
                var duration = ReadInt(source, recOffset + 12);
                var pathRel = ReadInt(source, recOffset + 20);
                var entrySoundIndex = ReadInt(source, recOffset + 24);
                var entryPath = pathRel != 0
                    ? ReadNullTerminatedAscii(source, recOffset + 8 + pathRel, oldRecordsEnd, oldLength)
                    : string.Empty;
                c063Entries[id] = (duration, entryPath, entrySoundIndex);
            }
            else if (tag == "TMTR" && recSize == TmtrSize)
            {
                var id = ReadShort(source, recOffset + 8);
                var entryRel = ReadInt(source, recOffset + 12);
                var entryCount = ReadInt(source, recOffset + 16);
                if (entryCount == 1)
                {
                    var entryPos = recOffset + 8 + entryRel;
                    if (entryPos >= oldRecordsEnd && entryPos + sizeof(short) <= oldLength)
                        tmtrSingleEntry[id] = ReadShort(source, entryPos);
                }
            }
        }

        var filteredTrackIds = new List<short>(oldTrackCount);
        var hasMatchingC063 = false;
        var removedCount = 0;
        for (var i = 0; i < oldTrackCount; i++)
        {
            var trackId = ReadShort(source, oldTrackPos + i * sizeof(short));
            if (tmtrSingleEntry.TryGetValue(trackId, out var entryId) &&
                c063Entries.TryGetValue(entryId, out var c063))
            {
                var isExactMatch =
                    string.Equals(c063.Path, path, StringComparison.OrdinalIgnoreCase) &&
                    c063.SoundIndex == soundIndex &&
                    c063.Duration == -1;
                if (isExactMatch)
                {
                    if (!hasMatchingC063)
                    {
                        hasMatchingC063 = true;
                        filteredTrackIds.Add(trackId);
                    }
                    else
                    {
                        removedCount++;
                    }
                    continue;
                }

                if (c063.Path.StartsWith("sound/djstudio/", StringComparison.OrdinalIgnoreCase))
                {
                    removedCount++;
                    continue;
                }
            }

            filteredTrackIds.Add(trackId);
        }

        if (hasMatchingC063)
        {
            if (removedCount == 0)
                return source.ToArray();

            var pruned = source.ToArray();
            for (var i = 0; i < filteredTrackIds.Count; i++)
                WriteShort(pruned, oldTrackPos + i * sizeof(short), filteredTrackIds[i]);
            for (var i = filteredTrackIds.Count; i < oldTrackCount; i++)
                WriteShort(pruned, oldTrackPos + i * sizeof(short), 0);
            WriteInt(pruned, firstTmac + 24, filteredTrackIds.Count);
            return pruned;
        }

        var newTrackId = checked((short)(maxId + 1));
        var newC063Id = checked((short)(maxId + 2));

        var pathBytes = Encoding.ASCII.GetBytes(path);
        var newRecordsEnd = oldRecordsEnd + InsertedBytes;
        var appendStart = newRecordsEnd + trailingLength;
        if ((appendStart & 1) != 0)
            appendStart++;

        var newTmacListPos = appendStart;
        var newTmacListBytes = (filteredTrackIds.Count + 1) * sizeof(short);
        var newTmtrListPos = newTmacListPos + newTmacListBytes;
        var newStringPos = newTmtrListPos + sizeof(short);
        var rawTotal = newStringPos + pathBytes.Length + 1;
        var totalLength = (rawTotal + 3) & ~3;

        var output = new byte[totalLength];
        // Copy header + existing records
        source[..oldRecordsEnd].CopyTo(output);
        // Copy existing trailing section shifted forward by InsertedBytes
        source[oldRecordsEnd..oldLength].CopyTo(output.AsSpan(newRecordsEnd));

        // Patch TMLB header
        WriteInt(output, 4, totalLength);
        WriteInt(output, 8, itemCount + 2);

        // Shift relative offsets in all existing records that point into the old trailing section.
        foreach (var (recOffset, recSize, tag) in records)
        {
            switch (tag)
            {
                case "TMAL" when recSize == TmalSize:
                    ShiftOffset(output, recOffset, 8, oldRecordsEnd, oldLength);
                    break;
                case "TMPP" when recSize >= 12:
                    ShiftOptionalOffset(output, recOffset, 8, oldRecordsEnd, oldLength);
                    break;
                case "TMAC" when recSize == TmacSize:
                    ShiftOffset(output, recOffset, 20, oldRecordsEnd, oldLength);
                    break;
                case "TMTR" when recSize == TmtrSize:
                    if (ReadInt(output, recOffset + 16) > 0)
                        ShiftOffset(output, recOffset, 12, oldRecordsEnd, oldLength);
                    ShiftOptionalOffset(output, recOffset, 20, oldRecordsEnd, oldLength);
                    break;
                case "C009" when recSize == 0x18:
                case "C063" when recSize == C063Size:
                    ShiftOptionalOffset(output, recOffset, 20, oldRecordsEnd, oldLength);
                    break;
                case "C010" when recSize >= 0x28:
                    ShiftOptionalOffset(output, recOffset, 32, oldRecordsEnd, oldLength);
                    break;
                case "C012" when recSize == 0x48:
                case "C173" when recSize == 0x44:
                    ShiftOptionalOffset(output, recOffset, 20, oldRecordsEnd, oldLength);
                    ShiftOptionalOffset(output, recOffset, 32, oldRecordsEnd, oldLength);
                    ShiftOptionalOffset(output, recOffset, 40, oldRecordsEnd, oldLength);
                    ShiftOptionalOffset(output, recOffset, 48, oldRecordsEnd, oldLength);
                    ShiftOptionalOffset(output, recOffset, 56, oldRecordsEnd, oldLength);
                    break;
            }
        }

        // Point first TMAC to the expanded track ID list.
        WriteInt(output, firstTmac + 20, newTmacListPos - (firstTmac + 8));
        WriteInt(output, firstTmac + 24, filteredTrackIds.Count + 1);

        // Write new TMTR at oldRecordsEnd.
        var newTmtrOffset = oldRecordsEnd;
        "TMTR"u8.CopyTo(output.AsSpan(newTmtrOffset, 4));
        WriteInt(output, newTmtrOffset + 4, TmtrSize);
        WriteShort(output, newTmtrOffset + 8, newTrackId);
        WriteShort(output, newTmtrOffset + 10, 0);
        WriteInt(output, newTmtrOffset + 12, newTmtrListPos - (newTmtrOffset + 8));
        WriteInt(output, newTmtrOffset + 16, 1);
        WriteInt(output, newTmtrOffset + 20, 0);

        // Write new C063 right after new TMTR.
        var newC063Offset = newTmtrOffset + TmtrSize;
        WriteC063(output, newC063Offset, newC063Id, newStringPos, soundIndex);

        // Write expanded TMAC track list, new TMTR entry list, and SCD path string.
        for (var i = 0; i < filteredTrackIds.Count; i++)
            WriteShort(output, newTmacListPos + i * sizeof(short), filteredTrackIds[i]);
        WriteShort(output, newTmacListPos + filteredTrackIds.Count * sizeof(short), newTrackId);
        WriteShort(output, newTmtrListPos, newC063Id);
        pathBytes.CopyTo(output.AsSpan(newStringPos));
        output[newStringPos + pathBytes.Length] = 0;

        return output;
    }

    /// <summary>
    /// Losslessly injects a C063 sound event into the first embedded TMLB timeline of an existing .pap file,
    /// preserving the PAP header, animation table, Havok data, and all other embedded timelines byte-for-byte.
    /// </summary>
    public static byte[] InjectSoundIntoPap(ReadOnlySpan<byte> pap, string scdGamePath, int soundIndex = 0)
    {
        if (pap.Length < 26 || !pap[..4].SequenceEqual("pap "u8))
            throw new InvalidDataException("源动作文件不是有效的 PAP 文件。");

        var count = ReadShort(pap, 8);
        var footer = ReadInt(pap, 22);
        if (count < 1 || footer < 26 || footer >= pap.Length)
            throw new InvalidDataException("源 PAP 文件的动画数量或时间轴偏移无效。");

        var blocks = new List<byte[]>(count);
        var offset = footer;
        for (var i = 0; i < count; i++)
        {
            if (pap.Length - offset < TmlbHeaderSize || !pap.Slice(offset, 4).SequenceEqual("TMLB"u8))
                throw new InvalidDataException($"源 PAP 第 {i} 段缺少 TMLB 时间轴。");
            var tmbLength = ReadInt(pap, offset + 4);
            if (tmbLength < TmlbHeaderSize || tmbLength > pap.Length - offset)
                throw new InvalidDataException($"源 PAP 第 {i} 段 TMLB 长度无效。");

            var slice = pap.Slice(offset, tmbLength);
            blocks.Add(i == 0 ? InjectSoundIntoTmb(slice, scdGamePath, soundIndex) : slice.ToArray());
            offset += tmbLength;
            if (i + 1 < count)
            {
                var rem = (offset - footer) & 3;
                if (rem != 0)
                    offset += 4 - rem;
            }
        }

        using var stream = new MemoryStream(pap.Length + 256);
        stream.Write(pap[..footer]);
        for (var i = 0; i < blocks.Count; i++)
        {
            stream.Write(blocks[i]);
            if (i + 1 < blocks.Count)
            {
                var rem = (int)(stream.Position - footer) & 3;
                if (rem != 0)
                {
                    for (var pad = 4 - rem; pad > 0; pad--)
                        stream.WriteByte(0);
                }
            }
        }

        return stream.ToArray();
    }

    private static void WriteC063(byte[] buffer, int c063, short id, int stringOffset, int soundIndex)
    {
        "C063"u8.CopyTo(buffer.AsSpan(c063, 4));
        WriteInt(buffer, c063 + 4, C063Size);
        WriteShort(buffer, c063 + 8, id);
        WriteShort(buffer, c063 + 10, 1);  // Time = 1 frame (matches Azula's working C063)
        WriteInt(buffer, c063 + 12, -1);   // Duration = -1 (0xFFFFFFFF: spans entire emote/action)
        WriteInt(buffer, c063 + 16, 0);    // Unk1
        WriteInt(buffer, c063 + 20, stringOffset - (c063 + 8));
        WriteInt(buffer, c063 + 24, soundIndex);
        buffer[c063 + 28] = 3;             // SoundPosition = 3 (character-attached)
        buffer[c063 + 29] = 0;             // BindId
        WriteShort(buffer, c063 + 30, 0);  // Unk2
    }

    private static void ShiftOffset(byte[] buffer, int recordOffset, int fieldOffset, int oldRecordsEnd, int oldLength)
    {
        var rel = ReadInt(buffer, recordOffset + fieldOffset);
        var abs = (long)recordOffset + 8 + rel;
        if (abs >= oldRecordsEnd && abs < oldLength)
            WriteInt(buffer, recordOffset + fieldOffset, rel + InsertedBytes);
    }

    private static void ShiftOptionalOffset(byte[] buffer, int recordOffset, int fieldOffset, int oldRecordsEnd, int oldLength)
    {
        var rel = ReadInt(buffer, recordOffset + fieldOffset);
        if (rel == 0)
            return;
        var abs = (long)recordOffset + 8 + rel;
        if (abs >= oldRecordsEnd && abs < oldLength)
            WriteInt(buffer, recordOffset + fieldOffset, rel + InsertedBytes);
    }

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> buffer, int offset, int minOffset, int maxLength)
    {
        if (offset < minOffset || offset >= maxLength)
            return string.Empty;
        var end = offset;
        while (end < maxLength && buffer[end] != 0)
            end++;
        return end > offset ? Encoding.ASCII.GetString(buffer[offset..end]) : string.Empty;
    }

    private static int ReadInt(ReadOnlySpan<byte> buffer, int offset)
        => BinaryPrimitives.ReadInt32LittleEndian(buffer[offset..]);

    private static short ReadShort(ReadOnlySpan<byte> buffer, int offset)
        => BinaryPrimitives.ReadInt16LittleEndian(buffer[offset..]);

    private static void WriteInt(byte[] buffer, int offset, int value)
        => BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset), value);

    private static void WriteShort(byte[] buffer, int offset, short value)
        => BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(offset), value);
}

using System.Buffers.Binary;
using System.Text;

namespace DJstudio.Core.Audio;

public readonly record struct TimelineSoundRef(string Path, int? Index, short? Frame = null);

public sealed class TimelineReferences
{
    public List<TimelineSoundRef> Sounds { get; } = [];
    public List<string> Effects { get; } = [];
}

/// <summary>
/// Pure-managed parser for FFXIV PAP / TMLB / AVFX binary resources to extract
/// referenced SCD sound paths and AVFX effect paths without loading full Havok motion data.
/// </summary>
public static class TimelineSoundReader
{
    public const int DefaultMaxResourceBytes = 8 * 1024 * 1024;
    private const int MaxTimelineRecords = 8192;
    private const int MaxPapAnimations = 256;
    private const int MaxPathLength = 260;

    /// <summary>
    /// Reads only the 26-byte PAP header and seeks directly to the TMLB footer so large PAPs
    /// (such as 25-91 MB stage animations) parse in milliseconds with minimal memory.
    /// </summary>
    public static TimelineReferences ReadPapStream(Stream stream, int maxFooterBytes = DefaultMaxResourceBytes)
    {
        var result = new TimelineReferences();
        if (!stream.CanSeek || stream.Length < 26)
            return result;

        Span<byte> header = stackalloc byte[26];
        stream.Seek(0, SeekOrigin.Begin);
        if (!TryReadExact(stream, header) || !header[..4].SequenceEqual("pap "u8))
            return result;

        var count = ReadId(header, 8);
        var footer = ReadInt(header, 22);
        if (count is < 1 or > MaxPapAnimations || footer < 26 || footer >= stream.Length)
            return result;

        var footerLength = stream.Length - footer;
        if (footerLength <= 0 || footerLength > maxFooterBytes)
            return result;

        var buffer = new byte[(int)footerLength];
        stream.Seek(footer, SeekOrigin.Begin);
        if (!TryReadExact(stream, buffer))
            return result;

        ReadPapFooter(buffer, count, result);
        return result;
    }

    public static TimelineReferences ReadPapBytes(ReadOnlySpan<byte> bytes)
    {
        var result = new TimelineReferences();
        // PAP header: "pap " (4), version (4), numAnimations (2), modelId (2), modelType (1), variant (1),
        // infoOffset (4), havokPosition (4), footerPosition (4). Total 26 bytes.
        if (bytes.Length < 26 || !bytes[..4].SequenceEqual("pap "u8))
            return result;

        var count = ReadId(bytes, 8);
        var footer = ReadInt(bytes, 22);
        if (count is < 1 or > MaxPapAnimations || footer < 26 || footer >= bytes.Length)
            return result;

        ReadPapFooter(bytes[footer..], count, result);
        return result;
    }

    public static TimelineReferences ReadTimelineBytes(ReadOnlySpan<byte> bytes)
    {
        var result = new TimelineReferences();
        ReadTimelineInto(bytes, result);
        return result;
    }

    public static List<TimelineSoundRef> ReadAvfxBytes(ReadOnlySpan<byte> bytes)
    {
        // AVFX serializes FourCCs in reverse byte order and pads each payload to four bytes.
        if (!TryReadChunk(ref bytes, out var tag, out var root) || !tag.SequenceEqual("XFVA"u8))
            return [];

        var sounds = new List<TimelineSoundRef>();
        while (!root.IsEmpty)
        {
            if (!TryReadChunk(ref root, out var childTag, out var child))
                return [];

            if (childTag.SequenceEqual("timE"u8) && ReadEmitter(child) is { } sound)
                sounds.Add(sound);
        }

        return sounds;
    }

    public static string? NormalizePath(string path, string extension)
    {
        if (path.Length > MaxPathLength || path.IndexOf('/') <= 0 || !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (var c in path)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or '/'))
                return null;
        }

        foreach (var segment in path.AsSpan().Split('/'))
        {
            var part = path.AsSpan()[segment];
            if (part.IsEmpty || part.SequenceEqual(".") || part.SequenceEqual(".."))
                return null;
        }

        return path.ToLowerInvariant();
    }

    private static void ReadPapFooter(ReadOnlySpan<byte> footerBytes, int count, TimelineReferences result)
    {
        var offset = 0;
        for (var i = 0; i < count; i++)
        {
            if (footerBytes.Length - offset < 12 || !footerBytes.Slice(offset, 4).SequenceEqual("TMLB"u8))
                break;

            var length = ReadInt(footerBytes, offset + 4);
            if (length < 12 || length > footerBytes.Length - offset)
                break;

            ReadTimelineInto(footerBytes.Slice(offset, length), result);
            offset += length;

            if (i + 1 < count)
            {
                var remainder = offset & 3;
                if (remainder != 0)
                    offset += 4 - remainder;
            }
        }
    }

    private static void ReadTimelineInto(ReadOnlySpan<byte> bytes, TimelineReferences result)
    {
        if (bytes.Length < 12 || !bytes[..4].SequenceEqual("TMLB"u8))
            return;

        var length = ReadInt(bytes, 4);
        var count = ReadInt(bytes, 8);
        if (length < 12 || length > bytes.Length || count is < 1 or > MaxTimelineRecords)
            return;

        bytes = bytes[..length];
        var records = new Dictionary<short, TimelineRecord>();
        var actorList = -1;
        var offset = 12;
        for (var i = 0; i < count; i++)
        {
            if (bytes.Length - offset < 8)
                return;

            var tag = bytes.Slice(offset, 4);
            var size = ReadInt(bytes, offset + 4);
            if (size < 8 || size > bytes.Length - offset)
                return;

            if (tag.SequenceEqual("TMAL"u8))
            {
                if (size != 0x10 || actorList >= 0)
                    return;
                actorList = offset;
            }
            else
            {
                var kind = GetTimelineKind(tag, size);
                if (kind != TimelineKind.Other && !records.TryAdd(ReadId(bytes, offset + 8), new(offset, kind)))
                    return;
            }

            offset += size;
        }

        if (actorList < 0)
            return;

        // TMAL references TMAC IDs, TMAC references TMTR IDs, and TMTR references event IDs.
        // A TMB can also contain leftover records which the timeline never triggers.
        var tracks = new HashSet<short>();
        var events = new HashSet<short>();
        var actorIds = ReadTimelineIds(bytes, offset, actorList, 8);
        for (var actorIndex = 0; actorIndex < actorIds.Length; actorIndex += 2)
        {
            if (!records.TryGetValue(ReadId(actorIds, actorIndex), out var actor) || actor.Kind != TimelineKind.Actor)
                continue;

            var trackIds = ReadTimelineIds(bytes, offset, actor.Offset, 20);
            for (var trackIndex = 0; trackIndex < trackIds.Length; trackIndex += 2)
            {
                var trackId = ReadId(trackIds, trackIndex);
                if (!tracks.Add(trackId) || !records.TryGetValue(trackId, out var track) || track.Kind != TimelineKind.Track)
                    continue;

                var eventIds = ReadTimelineIds(bytes, offset, track.Offset, 12);
                for (var eventIndex = 0; eventIndex < eventIds.Length; eventIndex += 2)
                {
                    var eventId = ReadId(eventIds, eventIndex);
                    if (events.Add(eventId) && records.TryGetValue(eventId, out var timelineEvent))
                        ReadTimelineEvent(bytes, offset, timelineEvent, result);
                }
            }
        }
    }

    private static TimelineKind GetTimelineKind(ReadOnlySpan<byte> tag, int size)
    {
        if (size == 0x1c && tag.SequenceEqual("TMAC"u8))
            return TimelineKind.Actor;
        if (size == 0x18 && tag.SequenceEqual("TMTR"u8))
            return TimelineKind.Track;
        if (size == 0x20 && tag.SequenceEqual("C063"u8))
            return TimelineKind.Sound;
        if ((size == 0x48 && tag.SequenceEqual("C012"u8)) || (size == 0x44 && tag.SequenceEqual("C173"u8)))
            return TimelineKind.Effect;
        return TimelineKind.Other;
    }

    private static void ReadTimelineEvent(ReadOnlySpan<byte> bytes, int recordEnd, TimelineRecord record, TimelineReferences result)
    {
        if (record.Kind is not (TimelineKind.Sound or TimelineKind.Effect))
            return;

        // C063, C012, and C173 store their path offset after the timed header and two Int32 fields.
        // TmbReader resolves it from the end of the eight-byte record header.
        var relativeOffset = ReadInt(bytes, record.Offset + 20);
        var position = (long)record.Offset + 8 + relativeOffset;
        if (position < recordEnd || position >= bytes.Length)
            return;

        var path = ReadPath(bytes[(int)position..], record.Kind == TimelineKind.Sound ? ".scd" : ".avfx");
        if (path == null)
            return;

        if (record.Kind == TimelineKind.Effect)
        {
            result.Effects.Add(path);
            return;
        }

        var index = ReadInt(bytes, record.Offset + 24);
        if (index >= 0)
            result.Sounds.Add(new(path, index, ReadId(bytes, record.Offset + 10)));
    }

    private static ReadOnlySpan<byte> ReadTimelineIds(ReadOnlySpan<byte> bytes, int recordEnd, int record, int field)
    {
        var position = (long)record + 8 + ReadInt(bytes, record + field);
        var count = ReadInt(bytes, record + field + 4);
        if (count is < 1 or > MaxTimelineRecords || position < recordEnd || position + count * 2 > bytes.Length)
            return [];

        return bytes.Slice((int)position, count * 2);
    }

    private static TimelineSoundRef? ReadEmitter(ReadOnlySpan<byte> emitter)
    {
        string? path = null;
        int? index = null;
        var sawPath = false;
        while (!emitter.IsEmpty)
        {
            if (!TryReadChunk(ref emitter, out var tag, out var field))
                return null;

            if (tag.SequenceEqual("mNdS"u8)) // SdNm
            {
                if (sawPath)
                    return null;
                sawPath = true;
                path = ReadPath(field, ".scd");
            }
            else if (tag.SequenceEqual("oNdS"u8)) // SdNo
            {
                if (index.HasValue || field.Length != 4)
                    return null;
                index = ReadInt(field, 0);
            }
        }

        return path != null && index is not < 0 ? new(path, index) : null;
    }

    private static bool TryReadChunk(ref ReadOnlySpan<byte> bytes, out ReadOnlySpan<byte> tag, out ReadOnlySpan<byte> payload)
    {
        tag = payload = default;
        if (bytes.Length < 8)
            return false;

        var length = ReadInt(bytes, 4);
        if (length < 0 || length > bytes.Length - 8)
            return false;

        var paddedLength = (length + 3) & ~3;
        if (paddedLength > bytes.Length - 8)
            return false;

        tag = bytes[..4];
        payload = bytes.Slice(8, length);
        bytes = bytes[(8 + paddedLength)..];
        return true;
    }

    private static string? ReadPath(ReadOnlySpan<byte> bytes, string extension)
    {
        var terminator = bytes[..Math.Min(bytes.Length, MaxPathLength + 1)].IndexOf((byte)0);
        return terminator > 0 ? NormalizePath(Encoding.ASCII.GetString(bytes[..terminator]), extension) : null;
    }

    private static bool TryReadExact(Stream stream, Span<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer[offset..]);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    private static int ReadInt(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);

    private static short ReadId(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt16LittleEndian(bytes[offset..]);

    private enum TimelineKind { Other, Actor, Track, Sound, Effect }

    private readonly record struct TimelineRecord(int Offset, TimelineKind Kind);
}

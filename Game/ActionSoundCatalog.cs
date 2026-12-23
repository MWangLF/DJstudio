using System.Buffers.Binary;
using System.Text;
using Dalamud.Plugin.Services;
using DJstudio.Core;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Scd;
using Lumina.Excel.Sheets;
using ActionRow = Lumina.Excel.Sheets.Action;

namespace DJstudio.Game;

internal sealed record SoundCandidate(string Stage, string ResourcePath, string ScdPath, int? SoundIndex)
{
    public int? AudioIndex { get; init; }
}

internal sealed record PrimaryTimeline(string TimelinePath, bool ExistsInGame);

internal sealed class ActionSoundCatalog(IDataManager data)
{
    private const int MaxResourceSize = 8 * 1024 * 1024;
    private const int MaxTimelineRecords = 8192;
    private const int MaxPapAnimations = 256;
    private const int MaxPathLength = 260;
    private const int MaxCandidates = 256;

    public string DisplayName(int id, bool emote)
    {
        if (id <= 0) return I18n.T("anchored.unbound");
        var name = emote
            ? data.GetExcelSheet<Emote>().GetRowOrDefault((uint)id)?.Name.ExtractText()
            : data.GetExcelSheet<ActionRow>().GetRowOrDefault((uint)id)?.Name.ExtractText();
        return string.IsNullOrWhiteSpace(name) ? I18n.T(emote ? "anchored.emote_num" : "anchored.action_num", id) : $"{name}  #{id}";
    }

    /// <summary>
    /// Finds sound references for an Action or Emote sheet row. ResourcePath is the TMB, PAP,
    /// or AVFX containing the sound reference. SoundIndex is the SCD sound index, if present.
    /// </summary>
    public IReadOnlyList<SoundCandidate> Find(uint rowId, bool emote)
    {
        var resources = new List<(string Stage, string Path)>();
        if (emote)
        {
            if (data.GetExcelSheet<Emote>().TryGetRow(rowId, out var row))
            {
                var slot = 0;
                foreach (var timeline in row.ActionTimeline)
                {
                    var key = timeline.ValueNullable?.Key.ToString();
                    var stage = $"Emote[{slot}]";
                    AddResource(stage, key, ".tmb");
                    // Most emotes embed their sound and VFX timelines inside the common human PAP.
                    AddResource(stage, key, ".pap");
                    slot++;
                }
            }
        }
        else if (data.GetExcelSheet<ActionRow>().TryGetRow(rowId, out var row))
        {
            var start = row.AnimationStart.ValueNullable;
            var end = row.AnimationEnd.ValueNullable;
            AddResource("Start", start?.Name.ValueNullable?.Key.ToString(), ".tmb");
            AddResource("Start", start?.VFX.ValueNullable?.Location.ToString(), ".avfx");
            AddResource("Cast", row.VFX.ValueNullable?.VFX.ValueNullable?.Location.ToString(), ".avfx");
            AddResource("End", end?.Key.ToString(), ".tmb");
            AddResource("Hit", row.ActionTimelineHit.ValueNullable?.Key.ToString(), ".tmb");
            AddResource("Weapon", end?.WeaponTimeline.ValueNullable?.File.ToString(), ".tmb");
        }

        var timelines = new Dictionary<string, TimelineReferences>();
        var effects = new Dictionary<string, List<SoundReference>>();
        var scdExists = new Dictionary<string, bool>();
        var seen = new HashSet<SoundCandidate>();
        var candidates = new List<SoundCandidate>();

        foreach (var (stage, path) in resources)
        {
            if (candidates.Count >= MaxCandidates)
                break;

            if (path.EndsWith(".avfx", StringComparison.Ordinal))
            {
                AddEffect(stage, path);
                continue;
            }

            if (!timelines.TryGetValue(path, out var references))
            {
                var bytes = ReadResource(path);
                references = path.EndsWith(".pap", StringComparison.Ordinal)
                    ? ReadPapTimelines(bytes)
                    : ReadTimeline(bytes);
                timelines.Add(path, references);
            }

            AddSounds(stage, path, references.Sounds);
            foreach (var effect in references.Effects)
            {
                if (candidates.Count >= MaxCandidates)
                    break;
                AddEffect(stage, effect);
            }
        }

        return candidates.AsReadOnly();

        void AddResource(string stage, string? key, string extension)
        {
            if (string.IsNullOrEmpty(key))
                return;

            var root = extension switch
            {
                ".tmb" => "chara/action/",
                ".pap" => "chara/human/c0101/animation/a0001/bt_common/",
                _ => "vfx/common/eff/",
            };
            var path = NormalizePath(root + key + extension, extension);
            if (path != null)
                resources.Add((stage, path));
        }

        void AddEffect(string stage, string path)
        {
            if (!effects.TryGetValue(path, out var sounds))
            {
                sounds = ReadEffect(ReadResource(path));
                effects.Add(path, sounds);
            }

            AddSounds(stage, path, sounds);
        }

        void AddSounds(string stage, string resource, List<SoundReference> sounds)
        {
            foreach (var sound in sounds)
            {
                if (candidates.Count >= MaxCandidates)
                    return;

                if (!scdExists.TryGetValue(sound.Path, out var exists))
                {
                    exists = data.FileExists(sound.Path);
                    scdExists.Add(sound.Path, exists);
                }

                var candidate = new SoundCandidate(stage, resource, sound.Path, sound.Index);
                if (exists && seen.Add(candidate))
                    candidates.Add(candidate);
            }
        }
    }

    public int? FindAudioIndex(SoundCandidate candidate)
    {
        var scd = data.GetFile<ScdFile>(candidate.ScdPath);
        if (scd is null)
            return null;
        var soundIndex = candidate.SoundIndex ?? (scd.SoundDataCount == 1 ? 0 : -1);
        if (soundIndex < 0 || soundIndex >= scd.SoundDataCount)
            return null;
        var indices = scd.GetSound(soundIndex).TrackInfos switch
        {
            List<TrackInfo> tracks => tracks.Select(track => (int)track.AudioDataIndex).Distinct().ToArray(),
            List<RandomTrackInfo> random => random.Select(track => (int)track.BaseInfo.AudioDataIndex).Distinct().ToArray(),
            _ => [],
        };
        return indices.Length == 1 && indices[0] >= 0 && indices[0] < scd.AudioDataCount ? indices[0] : null;
    }

    public PrimaryTimeline? FindPrimaryTimeline(uint rowId, bool emote)
    {
        var keys = new List<string>();
        if (emote)
        {
            if (data.GetExcelSheet<Emote>().TryGetRow(rowId, out var row))
            {
                foreach (var timeline in row.ActionTimeline)
                {
                    var key = timeline.ValueNullable?.Key.ToString();
                    if (!string.IsNullOrWhiteSpace(key))
                        keys.Add(key);
                }
            }

            // Emotes play their animations from bt_common/*.pap; injecting C063 into the existing PAP
            // preserves C009 animation playback and attaches the sound across the entire emote.
            foreach (var key in keys)
            {
                var pap = NormalizePath("chara/human/c0101/animation/a0001/bt_common/" + key + ".pap", ".pap");
                if (pap is not null && data.FileExists(pap))
                    return new PrimaryTimeline(pap, ExistsInGame: true);
            }
        }
        else if (data.GetExcelSheet<ActionRow>().TryGetRow(rowId, out var row))
        {
            var endKey = row.AnimationEnd.ValueNullable?.Key.ToString();
            var startKey = row.AnimationStart.ValueNullable?.Name.ValueNullable?.Key.ToString();
            var hitKey = row.ActionTimelineHit.ValueNullable?.Key.ToString();
            if (!string.IsNullOrWhiteSpace(endKey))
                keys.Add(endKey);
            if (!string.IsNullOrWhiteSpace(startKey))
                keys.Add(startKey);
            if (!string.IsNullOrWhiteSpace(hitKey))
                keys.Add(hitKey);
        }

        // Prefer an existing .tmb so we can losslessly inject C063 without removing existing animations.
        PrimaryTimeline? fallback = null;
        foreach (var key in keys)
        {
            var path = NormalizePath("chara/action/" + key + ".tmb", ".tmb");
            if (path is null)
                continue;
            if (data.FileExists(path))
                return new PrimaryTimeline(path, ExistsInGame: true);
            fallback ??= new PrimaryTimeline(path, ExistsInGame: false);
        }

        return fallback;
    }

    private ReadOnlySpan<byte> ReadResource(string path)
    {
        var file = data.GetFile(path);
        return file is not null && file.Data.Length <= MaxResourceSize ? file.DataSpan : [];
    }

    // Match the event to the already playing voice. A PAP can contain multiple animation segments,
    // so a repeated cue at different frames cannot establish a unique start frame.
    internal async Task<MusicCue?> FindPlayingCueAsync(ushort timelineId, string file, int sound,
        Penumbra.PenumbraPublisher publisher, CancellationToken token)
    {
        if (timelineId == 0 || !data.GetExcelSheet<ActionTimeline>().TryGetRow(timelineId, out var row))
            return null;
        var key = row.Key.ToString();
        if (string.IsNullOrWhiteSpace(key))
            return null;
        foreach (var path in new[] { $"chara/human/c0101/animation/a0001/bt_common/{key}.pap", $"chara/action/{key}.tmb" })
        {
            var resolved = await publisher.ResolvePathAsync(path, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(resolved))
                continue;
            byte[] bytes;
            if (Path.IsPathFullyQualified(resolved))
            {
                if (resolved[1] != ':' || !resolved.EndsWith(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase))
                    continue;
                await using var stream = File.OpenRead(resolved);
                if (stream.Length is <= 0 or > MaxResourceSize)
                    continue;
                bytes = new byte[stream.Length];
                await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            }
            else
            {
                if (data.GetFile(resolved)?.Data is not { Length: > 0 and <= MaxResourceSize } original)
                    continue;
                bytes = original;
            }
            var references = path.EndsWith(".pap", StringComparison.Ordinal) ? ReadPapTimelines(bytes) : ReadTimeline(bytes);
            foreach (var group in references.Sounds.Where(s => s.Index == sound).GroupBy(s => s.Path).Take(16))
            {
                var actual = await publisher.ResolvePathAsync(group.Key, token).ConfigureAwait(false);
                if (actual == null || !string.Equals(actual.Replace('/', '\\'), file, StringComparison.OrdinalIgnoreCase))
                    continue;
                var frames = group.Select(s => s.Frame).Distinct().Take(2).ToArray();
                return new MusicCue(group.Key, frames.Length == 1 ? frames[0] : null);
            }
        }
        return null;
    }

    private static TimelineReferences ReadPapTimelines(ReadOnlySpan<byte> bytes)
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

        var offset = footer;
        for (var i = 0; i < count; i++)
        {
            if (bytes.Length - offset < 12 || !bytes.Slice(offset, 4).SequenceEqual("TMLB"u8))
                break;

            var length = ReadInt(bytes, offset + 4);
            if (length < 12 || length > bytes.Length - offset)
                break;

            ReadTimelineInto(bytes.Slice(offset, length), result);
            offset += length;

            if (i + 1 < count)
            {
                var remainder = (offset - footer) & 3;
                if (remainder != 0)
                    offset += 4 - remainder;
            }
        }

        return result;
    }

    private static TimelineReferences ReadTimeline(ReadOnlySpan<byte> bytes)
    {
        var result = new TimelineReferences();
        ReadTimelineInto(bytes, result);
        return result;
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

    private static List<SoundReference> ReadEffect(ReadOnlySpan<byte> bytes)
    {
        // AVFX serializes FourCCs in reverse byte order and pads each payload to four bytes.
        if (!TryReadChunk(ref bytes, out var tag, out var root) || !tag.SequenceEqual("XFVA"u8))
            return [];

        var sounds = new List<SoundReference>();
        while (!root.IsEmpty)
        {
            if (!TryReadChunk(ref root, out var childTag, out var child))
                return [];

            if (childTag.SequenceEqual("timE"u8) && ReadEmitter(child) is { } sound)
                sounds.Add(sound);
        }

        return sounds;
    }

    private static SoundReference? ReadEmitter(ReadOnlySpan<byte> emitter)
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

    private static string? NormalizePath(string path, string extension)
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

    private static int ReadInt(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);

    private static short ReadId(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt16LittleEndian(bytes[offset..]);

    private enum TimelineKind { Other, Actor, Track, Sound, Effect }

    private readonly record struct TimelineRecord(int Offset, TimelineKind Kind);

    internal sealed record MusicCue(string Path, short? Frame);

    private readonly record struct SoundReference(string Path, int? Index, short? Frame = null);

    private sealed class TimelineReferences
    {
        public List<SoundReference> Sounds { get; } = [];
        public HashSet<string> Effects { get; } = [];
    }
}

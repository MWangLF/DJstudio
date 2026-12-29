using Dalamud.Plugin.Services;
using DJstudio.Core;
using DJstudio.Core.Audio;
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
    private const int MaxResourceSize = TimelineSoundReader.DefaultMaxResourceBytes;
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
    /// Finds sound references for an Action or Emote sheet row using vanilla/default game data.
    /// </summary>
    public IReadOnlyList<SoundCandidate> Find(uint rowId, bool emote) =>
        FindCoreAsync(rowId, emote, publisher: null, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// Finds sound references for an Action or Emote sheet row, resolving modded .pap/.tmb/.avfx
    /// files through Penumbra so large stage PAPs and audio-free placeholder SCD paths are discovered.
    /// </summary>
    public Task<IReadOnlyList<SoundCandidate>> FindAsync(uint rowId, bool emote,
        Penumbra.PenumbraPublisher publisher, CancellationToken token) =>
        FindCoreAsync(rowId, emote, publisher, token);

    private async Task<IReadOnlyList<SoundCandidate>> FindCoreAsync(uint rowId, bool emote,
        Penumbra.PenumbraPublisher? publisher, CancellationToken token)
    {
        var resources = CollectResources(rowId, emote);
        var timelines = new Dictionary<string, (TimelineReferences Refs, bool IsModded)>();
        var effects = new Dictionary<string, (List<TimelineSoundRef> Sounds, bool IsModded)>();
        var scdExists = new Dictionary<string, bool>();
        var seen = new HashSet<SoundCandidate>();
        var candidates = new List<SoundCandidate>();

        foreach (var (stage, path) in resources)
        {
            token.ThrowIfCancellationRequested();
            if (candidates.Count >= MaxCandidates)
                break;

            if (path.EndsWith(".avfx", StringComparison.Ordinal))
            {
                await AddEffectAsync(stage, path).ConfigureAwait(false);
                continue;
            }

            if (!timelines.TryGetValue(path, out var entry))
            {
                entry = await ReadTimelineResourceAsync(path, publisher, token).ConfigureAwait(false);
                timelines.Add(path, entry);
            }

            AddSounds(stage, path, entry.Refs.Sounds, entry.IsModded, isEffect: false);
            foreach (var effect in entry.Refs.Effects.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if (candidates.Count >= MaxCandidates)
                    break;
                await AddEffectAsync(stage, effect).ConfigureAwait(false);
            }
        }

        return candidates.AsReadOnly();

        async Task AddEffectAsync(string stage, string path)
        {
            if (!effects.TryGetValue(path, out var entry))
            {
                entry = await ReadEffectResourceAsync(path, publisher, token).ConfigureAwait(false);
                effects.Add(path, entry);
            }

            AddSounds(stage, path, entry.Sounds, entry.IsModded, isEffect: true);
        }

        void AddSounds(string stage, string resource, List<TimelineSoundRef> sounds, bool isModded, bool isEffect)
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

                // Allow virtual/placeholder SCD paths referenced by modded timelines (e.g. audio-free stage packs)
                // even when no .scd file exists on disk yet.
                var allowVirtual = isModded && (!isEffect || !sound.Path.StartsWith("sound/vfx/", StringComparison.OrdinalIgnoreCase));
                var candidate = new SoundCandidate(stage, resource, sound.Path, sound.Index);
                if ((exists || allowVirtual) && seen.Add(candidate))
                    candidates.Add(candidate);
            }
        }
    }

    private List<(string Stage, string Path)> CollectResources(uint rowId, bool emote)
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

        return resources;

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
            var path = TimelineSoundReader.NormalizePath(root + key + extension, extension);
            if (path != null)
                resources.Add((stage, path));
        }
    }

    public int? FindAudioIndex(SoundCandidate candidate)
    {
        var scd = data.GetFile<Lumina.Data.Files.ScdFile>(candidate.ScdPath);
        if (scd is null)
            return candidate.SoundIndex is null or 0 ? 0 : null;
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
                var pap = TimelineSoundReader.NormalizePath("chara/human/c0101/animation/a0001/bt_common/" + key + ".pap", ".pap");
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
            var path = TimelineSoundReader.NormalizePath("chara/action/" + key + ".tmb", ".tmb");
            if (path is null)
                continue;
            if (data.FileExists(path))
                return new PrimaryTimeline(path, ExistsInGame: true);
            fallback ??= new PrimaryTimeline(path, ExistsInGame: false);
        }

        return fallback;
    }

    public ushort[] FindTimelineIds(uint rowId, bool emote)
    {
        var ids = new HashSet<ushort>();
        if (emote)
        {
            if (data.GetExcelSheet<Emote>().TryGetRow(rowId, out var row))
            {
                foreach (var timeline in row.ActionTimeline)
                {
                    if (timeline.RowId is > 0 and <= ushort.MaxValue)
                        ids.Add((ushort)timeline.RowId);
                }
            }
        }
        else if (data.GetExcelSheet<ActionRow>().TryGetRow(rowId, out var row))
        {
            if (row.AnimationEnd.RowId is > 0 and <= ushort.MaxValue)
                ids.Add((ushort)row.AnimationEnd.RowId);
            if (row.AnimationStart.ValueNullable?.Name.RowId is > 0 and <= ushort.MaxValue)
                ids.Add((ushort)row.AnimationStart.ValueNullable.Value.Name.RowId);
            if (row.ActionTimelineHit.RowId is > 0 and <= ushort.MaxValue)
                ids.Add((ushort)row.ActionTimelineHit.RowId);
        }
        return [.. ids];
    }

    private async Task<(TimelineReferences Refs, bool IsModded)> ReadTimelineResourceAsync(
        string path, Penumbra.PenumbraPublisher? publisher, CancellationToken token)
    {
        var isPap = path.EndsWith(".pap", StringComparison.Ordinal);
        if (publisher is not null)
        {
            var resolved = await publisher.ResolvePathAsync(path, token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resolved) && Path.IsPathFullyQualified(resolved) &&
                resolved[1] == ':' && resolved.EndsWith(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase) &&
                File.Exists(resolved))
            {
                try
                {
                    await using var stream = File.OpenRead(resolved);
                    if (isPap)
                        return (TimelineSoundReader.ReadPapStream(stream, MaxResourceSize), true);
                    if (stream.Length is > 0 and <= MaxResourceSize)
                    {
                        var bytes = new byte[stream.Length];
                        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                        return (TimelineSoundReader.ReadTimelineBytes(bytes), true);
                    }
                    return (new TimelineReferences(), true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return (new TimelineReferences(), true);
                }
            }
        }

        var vanilla = ReadResource(path);
        var refs = isPap
            ? TimelineSoundReader.ReadPapBytes(vanilla)
            : TimelineSoundReader.ReadTimelineBytes(vanilla);
        return (refs, false);
    }

    private async Task<(List<TimelineSoundRef> Sounds, bool IsModded)> ReadEffectResourceAsync(
        string path, Penumbra.PenumbraPublisher? publisher, CancellationToken token)
    {
        if (publisher is not null)
        {
            var resolved = await publisher.ResolvePathAsync(path, token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resolved) && Path.IsPathFullyQualified(resolved) &&
                resolved[1] == ':' && resolved.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(resolved))
            {
                try
                {
                    await using var stream = File.OpenRead(resolved);
                    if (stream.Length is > 0 and <= MaxResourceSize)
                    {
                        var bytes = new byte[stream.Length];
                        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                        return (TimelineSoundReader.ReadAvfxBytes(bytes), true);
                    }
                    return ([], true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return ([], true);
                }
            }
        }

        return (TimelineSoundReader.ReadAvfxBytes(ReadResource(path)), false);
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

            TimelineReferences references;
            if (Path.IsPathFullyQualified(resolved))
            {
                if (resolved[1] != ':' || !resolved.EndsWith(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase) || !File.Exists(resolved))
                    continue;
                await using var stream = File.OpenRead(resolved);
                if (path.EndsWith(".pap", StringComparison.Ordinal))
                {
                    references = TimelineSoundReader.ReadPapStream(stream, MaxResourceSize);
                }
                else
                {
                    if (stream.Length is <= 0 or > MaxResourceSize)
                        continue;
                    var bytes = new byte[stream.Length];
                    await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                    references = TimelineSoundReader.ReadTimelineBytes(bytes);
                }
            }
            else
            {
                if (data.GetFile(resolved)?.Data is not { Length: > 0 and <= MaxResourceSize } original)
                    continue;
                references = path.EndsWith(".pap", StringComparison.Ordinal)
                    ? TimelineSoundReader.ReadPapBytes(original)
                    : TimelineSoundReader.ReadTimelineBytes(original);
            }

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

    internal sealed record MusicCue(string Path, short? Frame);
}

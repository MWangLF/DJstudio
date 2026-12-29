using System.Security.Cryptography;
using Dalamud.Plugin.Services;
using DJstudio.Core;
using DJstudio.Core.Audio;
using DJstudio.Core.Mods;
using DJstudio.Core.Sources;
using DJstudio.Game;
using DJstudio.Penumbra;
using Lumina.Data;

namespace DJstudio.Audio;

internal sealed record TemplateInspection(ScdAudioInfo Audio, LocalizedText SourceLabel);

internal sealed class ActionReplacement(IDataManager data, TrackSources sources, PenumbraPublisher publisher, ScdCache? scdCache = null)
{
    private static readonly ScdAudioInfo StandardVorbisAudio = new(2, 48_000, ScdCodec.Vorbis);

    public async Task<TemplateInspection> InspectAsync(string path, int audioIndex, CancellationToken cancellationToken)
    {
        var (template, sourceLabel) = await TryReadTemplateAsync(path, cancellationToken).ConfigureAwait(false);
        if (template is not null)
        {
            var meta = ScdFile.TryReadMetadata(template);
            if (audioIndex == 0 && meta is null or { AudioCount: <= 1 })
                return new TemplateInspection(StandardVorbisAudio, I18n.L("audio.single_vorbis", sourceLabel));

            return new TemplateInspection(ScdFile.Inspect(template, audioIndex), sourceLabel);
        }

        if (audioIndex != 0)
            throw new InvalidOperationException(I18n.T("audio.err_custom_idx0"));

        return new TemplateInspection(StandardVorbisAudio, I18n.L("audio.custom_vorbis"));
    }

    public async Task<byte[]> BuildTimelineBytesAsync(string timelinePath, string scdGamePath, CancellationToken cancellationToken)
    {
        var normalized = PenumbraModFiles.ValidateTimelinePath(timelinePath);
        byte[]? existing = null;

        var resolved = await publisher.ResolvePathAsync(normalized, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(resolved) && Path.IsPathFullyQualified(resolved) && File.Exists(resolved))
            existing = await File.ReadAllBytesAsync(resolved, cancellationToken).ConfigureAwait(false);
        else if (data.GetFile<FileResource>(normalized)?.Data is { Length: > 0 } vanilla)
            existing = vanilla;

        if (normalized.EndsWith(".pap", StringComparison.Ordinal))
        {
            if (existing is null)
                throw new FileNotFoundException(I18n.T("audio.err_vanilla_missing", normalized));
            return TmbBuilder.InjectSoundIntoPap(existing, scdGamePath, soundIndex: 0);
        }

        return existing is not null
            ? TmbBuilder.InjectSoundIntoTmb(existing, scdGamePath, soundIndex: 0)
            : TmbBuilder.CreateSoundTmb(scdGamePath, soundIndex: 0);
    }

    public Task<ScdAudioInfo> PublishAsync(Track track, string path, int audioIndex, Guid collectionId,
        CancellationToken cancellationToken,
        string? timelinePath = null, byte[]? timelineBytes = null, ScdSoundOptions? soundOptions = null) =>
        PublishCoreAsync(track, path, audioIndex, soundOptions,
            (scd, token) => publisher.PublishAsync(path, scd, collectionId, token, timelinePath, timelineBytes),
            cancellationToken);

    public Task<ScdAudioInfo> PublishAsync(Track track, string path, int audioIndex, Guid collectionId,
        ulong expectedObjectId, int expectedObjectIndex, nint expectedAddress,
        CancellationToken cancellationToken,
        string? timelinePath = null, byte[]? timelineBytes = null, ScdSoundOptions? soundOptions = null) =>
        PublishCoreAsync(track, path, audioIndex, soundOptions,
            (scd, token) => publisher.PublishAsync(path, scd, collectionId, expectedObjectId, expectedObjectIndex, expectedAddress, token, timelinePath, timelineBytes),
            cancellationToken);

    internal sealed record PublishedMusic(string File, int AudioIndex, Track Track);
    private volatile PublishedMusic? lastPublished;
    internal PublishedMusic? LastPublished { get => lastPublished; init => lastPublished = value; }

    private sealed record Encoded(byte[] Bytes, ScdAudioInfo Audio, Func<CancellationToken, Task>? Remember);

    private readonly record struct SourceVersion(OnlineProvider? Provider, string? Hash);

    private async Task<SourceVersion> VersionAsync(Track track, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // ConfigureOnline replaces immutable provider instances. Re-resolving also rejects disabled sources.
        if (track.Online != null) return new(sources.Online(track.SourceId), null);
        // Reopen through the library to respect removals and detect even same-size, same-timestamp edits.
        await using var stream = await sources.OpenAudioAsync(track, token).ConfigureAwait(false);
        return new(null, Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)));
    }

    private sealed class Prepared(AnchoredBinding binding, Track track, SourceVersion version, Encoded encoded) : IDisposable
    {
        private Encoded? payload = encoded;
        public Encoded? Take(AnchoredBinding expected, Track song, SourceVersion current)
        {
            var value = Interlocked.Exchange(ref payload, null);
            return binding == expected && track == song && version == current ? value : null;
        }
        public void Dispose() => Interlocked.Exchange(ref payload, null);
    }

    internal async Task<object> PrepareAsync(AnchoredBinding binding, Track track, CancellationToken token)
    {
        var version = await VersionAsync(track, token).ConfigureAwait(false);
        var encoded = await EncodeAsync(track, binding.ScdPath, binding.AudioIndex,
            binding.SoundOptions, true, token, version).ConfigureAwait(false);
        return new Prepared(binding, track, version, encoded);
    }

    internal async Task<(PublishedMusic Published, Func<CancellationToken, Task>? Remember)> PublishAnchoredAsync(
        Track track, AnchoredBinding binding, ActorSnapshot actor, object? prepared, byte[]? timeline, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var version = await VersionAsync(track, token).ConfigureAwait(false);
        var encoded = (prepared as Prepared)?.Take(binding, track, version);
        encoded ??= await EncodeAsync(track, binding.ScdPath, binding.AudioIndex,
            binding.SoundOptions, true, token, version).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var file = await publisher.PublishAsync(binding.ScdPath, encoded.Bytes, binding.CollectionId, actor.ObjectId,
            actor.ObjectIndex, actor.Address, token, binding.TimelinePath, timeline).ConfigureAwait(false);
        var published = new PublishedMusic(file, binding.AudioIndex, track);
        lastPublished = published;
        return (published, encoded.Remember);
    }

    private async Task<ScdAudioInfo> PublishCoreAsync(Track track, string path, int audioIndex,
        ScdSoundOptions? soundOptions, Func<byte[], CancellationToken, Task<string>> publish, CancellationToken cancellationToken)
    {
        SourceVersion? version = scdCache?.IsEnabled == true
            ? await VersionAsync(track, cancellationToken).ConfigureAwait(false)
            : null;
        var encoded = await EncodeAsync(track, path, audioIndex, soundOptions, false, cancellationToken, version).ConfigureAwait(false);
        var file = await publish(encoded.Bytes, cancellationToken).ConfigureAwait(false);
        lastPublished = new PublishedMusic(file, audioIndex, track);
        return encoded.Audio;
    }

    private static string? BuildSourceIdentity(Track track, SourceVersion? version)
    {
        if (version is not { } v) return null;
        if (track.Online != null)
        {
            if (v.Provider == null || string.IsNullOrWhiteSpace(track.Id)) return null;
            return $"online:{v.Provider.CacheIdentity}:{track.LyricKey}:{track.Online.Bitrate}";
        }
        return !string.IsNullOrWhiteSpace(v.Hash) ? $"local:{v.Hash}" : null;
    }

    private static Func<CancellationToken, Task>? CombineRemember(Func<CancellationToken, Task>? first, Func<CancellationToken, Task>? second)
    {
        if (first == null) return second;
        if (second == null) return first;
        return async ct =>
        {
            try { await first(ct).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            await second(ct).ConfigureAwait(false);
        };
    }

    private async Task<Encoded> EncodeAsync(Track track, string path, int audioIndex,
        ScdSoundOptions? soundOptions, bool deferCache, CancellationToken cancellationToken, SourceVersion? sourceVersion = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Func<CancellationToken, Task>? remember = null;
        Action<Func<CancellationToken, Task>>? onDecoded = deferCache ? update => remember = update : null;
        var (template, _) = await TryReadTemplateAsync(path, cancellationToken).ConfigureAwait(false);
        var metadata = template is not null ? ScdFile.TryReadMetadata(template) : null;
        var isMultiTemplate = template is not null && (audioIndex > 0 || metadata is { AudioCount: > 1 });
        if (!isMultiTemplate && audioIndex != 0)
            throw new InvalidOperationException(I18n.T("audio.err_single_idx0"));

        var audio = isMultiTemplate ? ScdFile.Inspect(template!, audioIndex) : StandardVorbisAudio;
        var defaultBus = metadata?.BusNumber ?? (byte)16;
        var defaultVolume = metadata?.Volume ?? 0.75f;
        var sourceIdentity = scdCache?.IsEnabled == true ? BuildSourceIdentity(track, sourceVersion) : null;
        string? cacheKey = null;
        if (sourceIdentity != null)
        {
            cacheKey = isMultiTemplate
                ? ScdCache.BuildTemplateKey(sourceIdentity, template!, audioIndex, soundOptions, AudioTranscoder.VorbisQuality)
                : ScdCache.BuildSingleVorbisKey(
                    sourceIdentity,
                    soundOptions?.Loop ?? false,
                    ScdFile.ResolveBusNumber(soundOptions?.AudioType ?? ScdAudioType.KeepTemplate, defaultBus),
                    ScdFile.ResolveVolume(soundOptions?.Volume, defaultVolume),
                    AudioTranscoder.VorbisQuality);
        }

        if (cacheKey != null && scdCache != null)
        {
            var cachedScd = await scdCache.TryReadAsync(cacheKey, cancellationToken).ConfigureAwait(false);
            if (cachedScd != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Func<CancellationToken, Task>? touchMusic = track.Online != null
                    ? ct => sources.TouchCachedAsync(track, ct)
                    : null;
                if (deferCache)
                    return new Encoded(cachedScd, audio, CombineRemember(touchMusic, ct => scdCache.TouchAsync(cacheKey, ct)));
                if (touchMusic != null)
                {
                    try { await touchMusic(cancellationToken).ConfigureAwait(false); }
                    catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
                }
                await scdCache.TouchAsync(cacheKey, cancellationToken).ConfigureAwait(false);
                return new Encoded(cachedScd, audio, null);
            }
        }

        var transcoder = new AudioTranscoder();
        byte[] scd;

        // Multi-entry SCD bank: preserve other entries by replacing only the targeted slot.
        if (isMultiTemplate)
        {
            var encoded = await sources.DecodeAsync(track, input => audio.Codec == ScdCodec.MsAdpcm
                ? transcoder.EncodeAdpcmAsync(input, audio, cancellationToken)
                : transcoder.EncodeVorbisAsync(input, audio.Channels, audio.SampleRate, cancellationToken), cancellationToken, onDecoded).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            scd = audio.Codec == ScdCodec.MsAdpcm
                ? ScdFile.ReplaceAdpcm(template!, audioIndex, encoded, soundOptions)
                : ScdFile.ReplaceVorbis(template!, audioIndex, encoded, soundOptions);
        }
        else
        {
            var ogg = await sources.DecodeAsync(track, input =>
                transcoder.EncodeVorbisAsync(input, audio.Channels, audio.SampleRate, cancellationToken), cancellationToken, onDecoded).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            scd = ScdFile.CreateVorbis(ogg, soundOptions, defaultBus, defaultVolume);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (cacheKey != null && scdCache != null)
        {
            var title = track.Title;
            if (deferCache)
                remember = CombineRemember(remember, ct => scdCache.SaveAsync(cacheKey, scd, title, ct));
            else
                await scdCache.SaveAsync(cacheKey, scd, title, cancellationToken).ConfigureAwait(false);
        }
        return new Encoded(scd, audio, remember);
    }

    private async Task<(byte[]? Bytes, LocalizedText SourceLabel)> TryReadTemplateAsync(string path, CancellationToken cancellationToken)
    {
        var normalized = PenumbraModFiles.ValidateGamePath(path);

        // 1. Prefer Penumbra-resolved file on disk from external mods (never feed DJstudio's own generated SCD back as template).
        var resolved = await publisher.ResolveExternalPathAsync(normalized, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(resolved) && Path.IsPathFullyQualified(resolved) && File.Exists(resolved))
        {
            var bytes = await File.ReadAllBytesAsync(resolved, cancellationToken).ConfigureAwait(false);
            return (bytes, I18n.L("audio.src_penumbra"));
        }

        // 2. Fallback to vanilla game file in sqpack.
        if (data.GetFile<FileResource>(normalized)?.Data is { Length: > 0 } vanilla)
            return (vanilla, I18n.L("audio.src_vanilla"));

        // 3. No existing template found (new custom SCD path).
        return (null, I18n.L("audio.src_custom"));
    }
}

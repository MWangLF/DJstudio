using DJstudio.Core.Audio;
using DJstudio.Core.Sources;

internal static class ScdCacheTests
{
    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("ScdCacheTests failed: " + reason);
    }

    public static async Task Check(string temp)
    {
        var folder = Path.Combine(temp, "scd-cache-test");
        var storage = Path.Combine(folder, "DJstudio");
        var scdDir = Path.Combine(storage, "ScdCache");

        // 1. Storage layout paths.
        Require(MusicStorage.ScdCacheDirectory("") == "" && MusicStorage.ScdCacheDirectory(" ") == "",
            "empty folder yields empty ScdCacheDirectory");
        Require(MusicStorage.ScdCacheDirectory(folder) == scdDir &&
            MusicStorage.ScdCacheDirectory(storage) == scdDir &&
            MusicStorage.ScdCacheDirectory(storage + Path.DirectorySeparatorChar) == scdDir,
            "ScdCacheDirectory resolves under DJstudio/ScdCache");

        // 2. Deterministic key generation and sensitivity to parameters.
        var kSingle1 = ScdCache.BuildSingleVorbisKey("local:abc", true, 16, 0.75f, AudioTranscoder.VorbisQuality);
        var kSingle2 = ScdCache.BuildSingleVorbisKey("local:abc", true, 16, 0.75f, AudioTranscoder.VorbisQuality);
        var kSingleNoLoop = ScdCache.BuildSingleVorbisKey("local:abc", false, 16, 0.75f, AudioTranscoder.VorbisQuality);
        var kSingleOtherBus = ScdCache.BuildSingleVorbisKey("local:abc", true, 1, 0.75f, AudioTranscoder.VorbisQuality);
        var kSingleOtherVol = ScdCache.BuildSingleVorbisKey("local:abc", true, 16, 1.0f, AudioTranscoder.VorbisQuality);
        Require(kSingle1.Length == 64 && kSingle1 == kSingle2, "single Vorbis key is deterministic");
        Require(kSingle1 != kSingleNoLoop && kSingle1 != kSingleOtherBus && kSingle1 != kSingleOtherVol,
            "single Vorbis key distinguishes loop, bus and volume");

        byte[] tplA = [1, 2, 3, 4];
        byte[] tplB = [1, 2, 3, 5];
        var kTpl1 = ScdCache.BuildTemplateKey("local:abc", tplA, 0, new ScdSoundOptions(true, ScdAudioType.BgmDucking, 0.8f), AudioTranscoder.VorbisQuality);
        var kTpl2 = ScdCache.BuildTemplateKey("local:abc", tplA, 0, new ScdSoundOptions(true, ScdAudioType.BgmDucking, 0.8f), AudioTranscoder.VorbisQuality);
        var kTplOther = ScdCache.BuildTemplateKey("local:abc", tplB, 0, new ScdSoundOptions(true, ScdAudioType.BgmDucking, 0.8f), AudioTranscoder.VorbisQuality);
        var kTplIdx = ScdCache.BuildTemplateKey("local:abc", tplA, 1, new ScdSoundOptions(true, ScdAudioType.BgmDucking, 0.8f), AudioTranscoder.VorbisQuality);
        Require(kTpl1 == kTpl2 && kTpl1 != kTplOther && kTpl1 != kTplIdx && kTpl1 != kSingle1,
            "template key distinguishes template bytes, audioIndex and single-entry mode");

        // 3. Disabled state creates nothing and returns null.
        using var cache = new ScdCache();
        await cache.ConfigureAsync(folder, 0);
        Require(!cache.IsEnabled && !Directory.Exists(scdDir), "limit 0 keeps SCD cache disabled");
        Require(await cache.TryReadAsync(kSingle1, default) == null, "disabled cache returns null");

        // 4. Enable with limit 2, save, read, touch LRU, evict oldest, keep unrelated user file.
        await cache.ConfigureAsync(folder, 2);
        Require(cache.IsEnabled && Directory.Exists(scdDir), "configured SCD cache creates DJstudio/ScdCache");
        var unrelated = Path.Combine(scdDir, "unrelated.scd");
        await File.WriteAllBytesAsync(unrelated, [9, 8, 7]);

        byte[] dataA = [0x53, 0x45, 0x44, 0x42, 0x01, 0x02, 0x03, 0x04];
        byte[] dataB = [0x53, 0x45, 0x44, 0x42, 0x11, 0x12, 0x13, 0x14, 0x15];
        byte[] dataC = [0x53, 0x45, 0x44, 0x42, 0x21, 0x22, 0x23];
        var keyA = ScdCache.BuildSingleVorbisKey("local:A", true, 16, 0.75f, AudioTranscoder.VorbisQuality);
        var keyB = ScdCache.BuildSingleVorbisKey("local:B", true, 16, 0.75f, AudioTranscoder.VorbisQuality);
        var keyC = ScdCache.BuildSingleVorbisKey("local:C", true, 16, 0.75f, AudioTranscoder.VorbisQuality);

        await cache.SaveAsync(keyA, dataA, "Song A", default);
        await cache.SaveAsync(keyB, dataB, "Song B", default);
        Require(cache.Count == 2 && cache.TotalBytes == dataA.Length + dataB.Length, "count and total bytes after 2 saves");

        var hitA = await cache.TryReadAsync(keyA, default);
        Require(hitA != null && hitA.AsSpan().SequenceEqual(dataA), "TryReadAsync returns exact cached SCD bytes");
        // Touch A so B becomes the oldest entry; saving C should evict B and keep A and C.
        await cache.TouchAsync(keyA, default);
        await cache.SaveAsync(keyC, dataC, "Song C", default);
        Require(cache.Count == 2 && cache.TotalBytes == dataA.Length + dataC.Length, "evicted B and kept A + C");
        Require(await cache.TryReadAsync(keyB, default) == null, "evicted B is gone");
        Require((await cache.TryReadAsync(keyA, default)).AsSpan().SequenceEqual(dataA), "touched A survives eviction");
        Require((await cache.TryReadAsync(keyC, default)).AsSpan().SequenceEqual(dataC), "newly saved C is readable");
        Require(Directory.GetFiles(scdDir, "*.djscd").Length == 2 && Directory.GetFiles(scdDir, "*.djscdmeta").Length == 2,
            "eviction deletes both .djscd and .djscdmeta pairs");
        Require(File.Exists(unrelated), "eviction preserves unrelated files");

        // 5. Lowering limit trims oldest; disabling keeps existing files on disk; restarting restores index.
        await cache.ConfigureAsync(storage, 1);
        Require(cache.Count == 1 && (await cache.TryReadAsync(keyC, default)).AsSpan().SequenceEqual(dataC),
            "lowering limit trims older A and retains newest C");
        await cache.ConfigureAsync(storage, 0);
        Require(!cache.IsEnabled && Directory.GetFiles(scdDir, "*.djscd").Length == 1,
            "disabling keeps existing cached files on disk");

        using (var restarted = new ScdCache())
        {
            await restarted.ConfigureAsync(folder, 5);
            Require(restarted.Count == 1 && restarted.TotalBytes == dataC.Length, "restart restores index and size");
            Require((await restarted.TryReadAsync(keyC, default)).AsSpan().SequenceEqual(dataC), "restart reads cached SCD");

            // 6. Corruption detection rejects modified bytes cleanly.
            var dataFile = Path.Combine(scdDir, keyC + ".djscd");
            var corrupted = dataC.ToArray();
            corrupted[^1] ^= 0xFF;
            await File.WriteAllBytesAsync(dataFile, corrupted);
            Require(await restarted.TryReadAsync(keyC, default) == null, "SHA-256 check rejects corrupted SCD");

            // Re-saving overwrites corrupted payload cleanly.
            await restarted.SaveAsync(keyC, dataC, "Song C", default);
            Require((await restarted.TryReadAsync(keyC, default)).AsSpan().SequenceEqual(dataC), "re-saving repairs entry");

            // 7. ClearAsync deletes all managed files while preserving unrelated user files.
            await restarted.ClearAsync();
            Require(restarted.Count == 0 && restarted.TotalBytes == 0, "ClearAsync resets count and size");
            Require(Directory.GetFiles(scdDir, "*.djscd").Length == 0 && Directory.GetFiles(scdDir, "*.djscdmeta").Length == 0,
                "ClearAsync removes all .djscd and .djscdmeta files");
            Require(File.Exists(unrelated), "ClearAsync preserves unrelated user files");

            // 8. Rapid concurrent ConfigureAsync calls never throw ObjectDisposedException.
            await restarted.SaveAsync(keyA, dataA, "Song A", default);
            var reconfigTasks = new List<Task>();
            for (var i = 0; i < 12; i++)
            {
                reconfigTasks.Add(restarted.ConfigureAsync(folder, i % 2 == 0 ? 5 : 2));
                reconfigTasks.Add(restarted.TryReadAsync(keyA, default));
            }
            await Task.WhenAll(reconfigTasks);
            await restarted.ConfigureAsync(folder, 5);
            Require(restarted.Count == 1 && (await restarted.TryReadAsync(keyA, default)).AsSpan().SequenceEqual(dataA),
                "rapid ConfigureAsync settles cleanly without ObjectDisposedException");
        }

        Console.WriteLine("PASS: SCD reuse cache keys, LRU eviction, restart restore, integrity check and clear");
    }
}

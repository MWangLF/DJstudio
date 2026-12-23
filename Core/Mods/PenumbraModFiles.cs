using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DJstudio.Core.Mods;

public sealed class PenumbraModFiles
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private const string AudioDirectory = "audio";
    private const string TimelineDirectory = "timeline";
    private const string ManifestName = "meta.json";
    private readonly string root;
    private readonly string directory;
    private readonly string manifestPath;
    private readonly string characterName;
    private readonly Guid identifier;

    public PenumbraModFiles(string root, Guid collectionId, string characterName, uint homeWorldId)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new ArgumentException(I18n.T("penumbra.err_mod_root_invalid"), nameof(root));
        if (collectionId == Guid.Empty)
            throw new ArgumentException(I18n.T("penumbra.err_collection_id_invalid"), nameof(collectionId));
        if (string.IsNullOrWhiteSpace(characterName))
            throw new ArgumentException(I18n.T("penumbra.err_char_name_invalid"), nameof(characterName));

        this.root = Path.GetFullPath(root);
        this.characterName = characterName;
        DirectoryName = $"DJstudio-{collectionId:N}";
        directory = Path.Combine(this.root, DirectoryName);
        manifestPath = Path.Combine(directory, ManifestName);
        var owner = FormattableString.Invariant($"DJstudio/v1/{collectionId:N}/{homeWorldId}/{characterName}");
        identifier = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(owner)).AsSpan(0, 16));
    }

    public string DirectoryName { get; }
    public string DirectoryPath => directory;

    public bool OwnsPath(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate))
            return false;
        var fullCandidate = Path.GetFullPath(candidate);
        var fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(fullDirectory, StringComparison.OrdinalIgnoreCase);
    }

    public sealed record Asset(string GamePath, string RelativePath, string FullPath);
    public sealed record Manifest(byte[] Bytes, Asset? Mapping, Asset? Timeline = null);

    public static string ValidateGamePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length > 255 ||
            !(path.StartsWith("sound/", StringComparison.Ordinal) || path.StartsWith("vfx/", StringComparison.Ordinal)) ||
            !path.EndsWith(".scd", StringComparison.Ordinal) ||
            path.Split('/').Any(part => part is "" or "." or "..") ||
            path.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('/' or '_' or '-' or '.')))
            throw new ArgumentException(I18n.T("penumbra.err_scd_path"), nameof(path));
        return path;
    }

    public static string ValidateTimelinePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var validTmb = path.StartsWith("chara/action/", StringComparison.Ordinal) && path.EndsWith(".tmb", StringComparison.Ordinal);
        var validPap = path.StartsWith("chara/human/", StringComparison.Ordinal) && path.EndsWith(".pap", StringComparison.Ordinal);
        if (path.Length > 255 ||
            !(validTmb || validPap) ||
            path.Split('/').Any(part => part is "" or "." or "..") ||
            path.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('/' or '_' or '-' or '.')))
            throw new ArgumentException(I18n.T("penumbra.err_timeline_path"), nameof(path));
        return path;
    }

    public Manifest? Read(bool registered)
    {
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException(I18n.T("penumbra.err_mod_root_unavail", root));
        if (!CheckEntry(directory, directoryExpected: true))
        {
            if (registered)
                throw new IOException(I18n.T("penumbra.err_mod_ownership", DirectoryName));
            return null;
        }

        if (!CheckEntry(manifestPath, directoryExpected: false))
            throw new IOException(I18n.T("penumbra.err_mod_manifest_missing", DirectoryName));
        return Parse(File.ReadAllBytes(manifestPath));
    }

    public Manifest Create()
    {
        var empty = new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = identifier.ToString("D"),
            ["LastWrite"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["Name"] = $"DJstudio · {characterName}",
            ["Author"] = "DJstudio",
            ["Description"] = I18n.T("penumbra.mod_description"),
            ["DefaultData"] = new JsonObject
            {
                ["Files"] = new JsonObject(),
                ["FileSwaps"] = new JsonObject(),
                ["Manipulations"] = new JsonArray(),
            },
        };
        var baseline = Parse(JsonSerializer.SerializeToUtf8Bytes(empty, JsonOptions));
        var staging = Path.Combine(root, $".DJstudio-{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(staging);
        var stagedManifest = Path.Combine(staging, ManifestName);
        try
        {
            WriteNewFile(stagedManifest, baseline.Bytes);
            Directory.Move(staging, directory);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                DeleteTemporaryFile(stagedManifest);
                Directory.Delete(staging);
            }
        }

        Verify(baseline);
        return baseline;
    }

    public Asset Store(string gamePath, byte[] scd, CancellationToken cancellationToken)
        => StoreAsset(ValidateGamePath(gamePath), scd, AudioDirectory, ".scd", "SCD", cancellationToken);

    public Asset StoreTimeline(string timelinePath, byte[] payload, CancellationToken cancellationToken)
    {
        var validated = ValidateTimelinePath(timelinePath);
        var extension = validated.EndsWith(".pap", StringComparison.Ordinal) ? ".pap" : ".tmb";
        return StoreAsset(validated, payload, TimelineDirectory, extension, extension == ".pap" ? "PAP" : "TMB", cancellationToken);
    }

    private Asset StoreAsset(string gamePath, byte[] payload, string subDirectory, string extension, string label, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length == 0)
            throw new ArgumentException(I18n.T("penumbra.err_payload_empty", label), nameof(payload));
        if (!CheckEntry(directory, directoryExpected: true))
            throw new DirectoryNotFoundException(directory);

        var targetDir = Path.Combine(directory, subDirectory);
        if (!CheckEntry(targetDir, directoryExpected: true))
            Directory.CreateDirectory(targetDir);
        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var destination = new Asset(gamePath, $"{subDirectory}/{hash}{extension}", Path.Combine(targetDir, hash + extension));
        if (!CheckEntry(destination.FullPath, directoryExpected: false))
        {
            var temporary = TemporaryPath(targetDir);
            try
            {
                WriteNewFile(temporary, payload);
                VerifyHash(temporary, hash);
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temporary, destination.FullPath);
                }
                catch (IOException) when (File.Exists(destination.FullPath))
                {
                    // An identical content address can already exist. The readback below validates it.
                }
            }
            finally
            {
                DeleteTemporaryFile(temporary);
            }
        }

        VerifyAsset(destination);
        return destination;
    }

    public Manifest Build(Manifest baseline, Asset replacement, Asset? timeline = null)
    {
        var filesObject = new JsonObject { [replacement.GamePath] = replacement.RelativePath };
        if (timeline is not null)
            filesObject[timeline.GamePath] = timeline.RelativePath;
        var json = JsonNode.Parse(baseline.Bytes)!.AsObject();
        json["LastWrite"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        json["DefaultData"] = new JsonObject
        {
            ["Files"] = filesObject,
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = new JsonArray(),
        };
        return Parse(JsonSerializer.SerializeToUtf8Bytes(json, JsonOptions));
    }

    public void Replace(Manifest expected, Manifest replacement)
    {
        Verify(expected);
        var temporary = TemporaryPath(directory);
        try
        {
            WriteNewFile(temporary, replacement.Bytes);
            File.Replace(temporary, manifestPath, null);
        }
        finally
        {
            DeleteTemporaryFile(temporary);
        }
    }

    public void Verify(Manifest expected)
    {
        var current = Read(registered: true)!;
        if (!current.Bytes.AsSpan().SequenceEqual(expected.Bytes))
            throw new IOException(I18n.T("penumbra.err_manifest_changed", DirectoryName));
    }

    public void VerifyAsset(Asset asset)
    {
        var subDirectory = asset.RelativePath.Split('/')[0];
        if (!CheckEntry(directory, directoryExpected: true) ||
            !CheckEntry(Path.Combine(directory, subDirectory), directoryExpected: true) ||
            !CheckEntry(asset.FullPath, directoryExpected: false))
            throw new FileNotFoundException(I18n.T("penumbra.err_asset_missing"), asset.FullPath);
        VerifyHash(asset.FullPath, Path.GetFileNameWithoutExtension(asset.RelativePath));
    }

    /// <summary>Deletes unused SCD and timeline files in the DJstudio mod directory.</summary>
    public void PruneUnusedAssets(Manifest active)
    {
        PruneDirectory(Path.Combine(directory, AudioDirectory), active.Mapping?.FullPath);
        PruneDirectory(Path.Combine(directory, TimelineDirectory), active.Timeline?.FullPath);
    }

    private static void PruneDirectory(string subDirectory, string? keepFullPath)
    {
        if (!Directory.Exists(subDirectory))
            return;
        var keep = string.IsNullOrWhiteSpace(keepFullPath) ? null : Path.GetFullPath(keepFullPath);
        foreach (var file in Directory.EnumerateFiles(subDirectory))
        {
            if (keep is not null && string.Equals(Path.GetFullPath(file), keep, StringComparison.OrdinalIgnoreCase))
                continue;
            DeleteTemporaryFile(file);
        }
    }

    private Manifest Parse(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var json = document.RootElement;
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("Identifier", out var id) ||
            id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var actual) || actual != identifier)
            throw new IOException(I18n.T("penumbra.err_mod_not_owned", DirectoryName));
        if (!json.TryGetProperty("FileVersion", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var number) || number != 4)
            throw new IOException(I18n.T("penumbra.err_manifest_v4", DirectoryName));
        if (!json.TryGetProperty("Name", out var name) || name.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(name.GetString()) || !IsEmpty(json, "Groups", JsonValueKind.Array))
            throw new IOException(I18n.T("penumbra.err_manifest_groups", DirectoryName));
        if (!json.TryGetProperty("DefaultData", out var data) || data.ValueKind == JsonValueKind.Null)
            return new Manifest(bytes, null);
        if (data.ValueKind != JsonValueKind.Object || !IsEmpty(data, "FileSwaps", JsonValueKind.Object) ||
            !IsEmpty(data, "Manipulations", JsonValueKind.Array))
            throw new IOException(I18n.T("penumbra.err_manifest_swaps", DirectoryName));
        if (IsEmpty(data, "Files", JsonValueKind.Object))
            return new Manifest(bytes, null);
        if (data.GetProperty("Files").ValueKind != JsonValueKind.Object)
            throw new IOException(I18n.T("penumbra.err_manifest_files_fmt", DirectoryName));

        Asset? audioMapping = null;
        Asset? timelineMapping = null;
        foreach (var mapping in data.GetProperty("Files").EnumerateObject())
        {
            if (mapping.Value.ValueKind != JsonValueKind.String)
                throw new IOException(I18n.T("penumbra.err_manifest_value_fmt", DirectoryName));
            var relative = mapping.Value.GetString()!.Replace('\\', '/');
            var parts = relative.Split('/');
            if (parts.Length == 2 && parts[0] == AudioDirectory && parts[1].Length == 68 &&
                parts[1].EndsWith(".scd", StringComparison.Ordinal) && parts[1][..64].All(char.IsAsciiHexDigitLower))
            {
                if (audioMapping is not null)
                    throw new IOException(I18n.T("penumbra.err_manifest_single_scd", DirectoryName));
                audioMapping = new Asset(ValidateGamePath(mapping.Name), relative, Path.Combine(directory, AudioDirectory, parts[1]));
            }
            else if (parts.Length == 2 && parts[0] == TimelineDirectory && parts[1].Length == 68 &&
                (parts[1].EndsWith(".tmb", StringComparison.Ordinal) || parts[1].EndsWith(".pap", StringComparison.Ordinal)) &&
                parts[1][..64].All(char.IsAsciiHexDigitLower))
            {
                if (timelineMapping is not null)
                    throw new IOException(I18n.T("penumbra.err_manifest_single_tl", DirectoryName));
                timelineMapping = new Asset(ValidateTimelinePath(mapping.Name), relative, Path.Combine(directory, TimelineDirectory, parts[1]));
            }
            else
            {
                throw new IOException(I18n.T("penumbra.err_manifest_scope", DirectoryName));
            }
        }

        if (audioMapping is null && timelineMapping is not null)
            throw new IOException(I18n.T("penumbra.err_manifest_no_scd", DirectoryName));
        return new Manifest(bytes, audioMapping, timelineMapping);
    }

    private static bool IsEmpty(JsonElement parent, string property, JsonValueKind kind)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
            return true;
        return value.ValueKind == kind && (kind == JsonValueKind.Array
            ? value.GetArrayLength() == 0
            : !value.EnumerateObject().MoveNext());
    }

    private static bool CheckEntry(string path, bool directoryExpected)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directoryExpected)
            throw new IOException(I18n.T("penumbra.err_file_type", path));
        return true;
    }

    private static void VerifyHash(string path, string expected)
    {
        using var stream = File.OpenRead(path);
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(stream)), expected, StringComparison.Ordinal))
            throw new IOException(I18n.T("penumbra.err_scd_hash", path));
    }

    private static string TemporaryPath(string parent) => Path.Combine(parent, $".DJstudio-{Guid.NewGuid():N}.tmp");

    private static void WriteNewFile(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static void DeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

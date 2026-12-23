using System.Text.Json;

namespace DJstudio.Core.Mods;

public sealed record PenumbraSoundPath(string GamePath, string Location);

public static class PenumbraPathReader
{
    private const int MaxManifestBytes = 16 * 1024 * 1024;
    private const int ReadBlockBytes = 64 * 1024;

    public static IReadOnlyList<PenumbraSoundPath> Read(string root, string directoryName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new ArgumentException(I18n.T("penumbra.err_mod_root_invalid"), nameof(root));
        if (string.IsNullOrWhiteSpace(directoryName) || directoryName.EndsWith('.') || directoryName.EndsWith(' ') ||
            directoryName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            directoryName.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '"' or '<' or '>' or '|' or '?' or '*'))
            throw new ArgumentException(I18n.T("penumbra.err_dir_name"), nameof(directoryName));

        var directory = new DirectoryInfo(Path.Combine(Path.GetFullPath(root), directoryName));
        var manifestPath = Path.Combine(directory.FullName, "meta.json");
        var bytes = ReadManifest(directory, manifestPath, token);
        using var document = ParseManifest(bytes, manifestPath);
        var manifest = document.RootElement;
        if (manifest.ValueKind != JsonValueKind.Object || !manifest.TryGetProperty("FileVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var fileVersion) || fileVersion != 4)
            throw new InvalidDataException(I18n.T("penumbra.err_manifest_v4_file", manifestPath));

        var locations = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (TryReadProperty(manifest, "DefaultData", JsonValueKind.Object, out var defaultData))
            ReadContainer(defaultData, I18n.T("penumbra.default_data"), locations, token);
        if (TryReadProperty(manifest, "Groups", JsonValueKind.Array, out var groups))
        {
            var groupNumber = 0;
            foreach (var group in groups.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                RequireObject(group, "Groups");
                ReadGroup(group, ++groupNumber, locations, token);
            }
        }

        var result = new List<PenumbraSoundPath>(locations.Count);
        foreach (var (gamePath, sources) in locations.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            result.Add(new PenumbraSoundPath(gamePath, string.Join("；", sources.Order(StringComparer.Ordinal))));
        }

        token.ThrowIfCancellationRequested();
        return result.AsReadOnly();
    }

    private static byte[] ReadManifest(DirectoryInfo directory, string manifestPath, CancellationToken token)
    {
        var ancestors = new Stack<string>();
        for (DirectoryInfo? current = directory; current is not null; current = current.Parent)
            ancestors.Push(current.FullName);
        foreach (var ancestor in ancestors)
        {
            token.ThrowIfCancellationRequested();
            CheckEntry(ancestor, directoryExpected: true);
        }

        CheckEntry(manifestPath, directoryExpected: false);
        using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = stream.Length;
        if (length > MaxManifestBytes)
            throw new InvalidDataException(I18n.T("penumbra.err_manifest_size", MaxManifestBytes / (1024 * 1024), manifestPath));

        var bytes = new byte[(int)length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            var count = stream.Read(bytes.AsSpan(offset, Math.Min(ReadBlockBytes, bytes.Length - offset)));
            if (count == 0)
                throw new IOException(I18n.T("penumbra.err_manifest_shorter", manifestPath));
            offset += count;
        }

        token.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1)
            throw new IOException(I18n.T("penumbra.err_manifest_longer", manifestPath));
        return bytes;
    }

    private static void CheckEntry(string path, bool directoryExpected)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directoryExpected)
            throw new IOException(I18n.T("penumbra.err_manifest_reparse", path));
    }

    private static JsonDocument ParseManifest(byte[] bytes, string manifestPath)
    {
        ReadOnlyMemory<byte> content = bytes;
        if (content.Span.StartsWith("\uFEFF"u8))
            content = content[3..];
        try
        {
            return JsonDocument.Parse(content);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(I18n.T("penumbra.err_manifest_json", manifestPath), ex);
        }
    }

    private static void ReadGroup(JsonElement group, int groupNumber,
        Dictionary<string, HashSet<string>> locations, CancellationToken token)
    {
        var type = ReadText(group, "Type") ?? "Single";
        var (property, kind) = type switch
        {
            "Single" or "Multi" => ("Options", I18n.T("penumbra.kind_option")),
            "Combining" => ("Containers", I18n.T("penumbra.kind_container")),
            _ => (null, null),
        };
        if (property is null || !TryReadProperty(group, property, JsonValueKind.Array, out var containers))
            return;

        var groupName = ReadLocationName(group, groupNumber);
        var containerNumber = 0;
        foreach (var container in containers.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            RequireObject(container, property);
            ++containerNumber;
            var containerName = ReadLocationName(container, containerNumber);
            ReadContainer(container, I18n.T("penumbra.group_label", groupName, kind!, containerName), locations, token);
        }
    }

    private static void ReadContainer(JsonElement container, string location,
        Dictionary<string, HashSet<string>> locations, CancellationToken token)
    {
        ReadMappings(container, "Files", location, locations, token);
        ReadMappings(container, "FileSwaps", location, locations, token);
    }

    private static void ReadMappings(JsonElement container, string property, string location,
        Dictionary<string, HashSet<string>> locations, CancellationToken token)
    {
        if (!TryReadProperty(container, property, JsonValueKind.Object, out var mappings))
            return;

        foreach (var mapping in mappings.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            var path = mapping.Name.Replace('\\', '/').ToLowerInvariant();
            if (!path.EndsWith(".scd", StringComparison.Ordinal))
                continue;

            string gamePath;
            try
            {
                gamePath = PenumbraModFiles.ValidateGamePath(path);
            }
            catch (ArgumentException)
            {
                continue;
            }

            if (!locations.TryGetValue(gamePath, out var sources))
            {
                sources = new HashSet<string>(StringComparer.Ordinal);
                locations.Add(gamePath, sources);
            }

            sources.Add(location);
        }
    }

    private static bool TryReadProperty(JsonElement parent, string name, JsonValueKind kind, out JsonElement value)
    {
        if (!parent.TryGetProperty(name, out value) || value.ValueKind == JsonValueKind.Null)
            return false;
        if (value.ValueKind != kind)
            throw new InvalidDataException(I18n.T("penumbra.err_manifest_field_type", name));
        return true;
    }

    private static void RequireObject(JsonElement value, string property)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(I18n.T("penumbra.err_manifest_entry_obj", property));
    }

    private static string ReadLocationName(JsonElement element, int number)
    {
        const int maxLength = 120;
        var name = ReadText(element, "Name");
        if (name is null)
            return $"#{number}";
        if (name.Length <= maxLength)
            return name;

        var end = char.IsHighSurrogate(name[maxLength - 1]) ? maxLength - 1 : maxLength;
        return $"{name[..end]}… (#{number})";
    }

    private static string? ReadText(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }
}

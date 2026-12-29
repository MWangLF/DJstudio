namespace DJstudio.Core.Mods;

[Serializable]
public sealed class PenumbraModAssociation
{
    public string ModDirectory { get; set; } = "";
    public string ModName { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int? Priority { get; set; }
    public Dictionary<string, List<string>> Settings { get; set; } = new(StringComparer.Ordinal);

    public PenumbraModAssociation Clone()
    {
        var copy = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (Settings != null)
        {
            foreach (var (group, options) in Settings)
                copy[group] = options != null ? [..options] : [];
        }
        return new PenumbraModAssociation
        {
            ModDirectory = ModDirectory ?? "",
            ModName = ModName ?? "",
            Enabled = Enabled,
            Priority = Priority,
            Settings = copy,
        };
    }

    public bool ContentEquals(PenumbraModAssociation? other)
    {
        if (other is null) return false;
        if (!string.Equals(ModDirectory, other.ModDirectory, StringComparison.OrdinalIgnoreCase) ||
            Enabled != other.Enabled || Priority != other.Priority)
            return false;
        var left = Settings ?? [];
        var right = other.Settings ?? [];
        if (left.Count != right.Count) return false;
        foreach (var (group, options) in left)
        {
            if (!right.TryGetValue(group, out var otherOptions)) return false;
            var a = options ?? [];
            var b = otherOptions ?? [];
            if (a.Count != b.Count) return false;
            for (var i = 0; i < a.Count; i++)
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    public string DisplayName => string.IsNullOrWhiteSpace(ModName) ? ModDirectory : ModName;

    public string OptionSummary(string defaultLabel)
    {
        if (Settings is null || Settings.Count == 0) return defaultLabel;
        var parts = new List<string>(Settings.Count);
        foreach (var (group, options) in Settings)
        {
            if (options is { Count: > 0 })
                parts.Add($"{group}: {string.Join(", ", options)}");
        }
        return parts.Count > 0 ? string.Join(" · ", parts) : defaultLabel;
    }
}

[Serializable]
public sealed class ActionPreset
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool IsDefault { get; set; }
    public int ActionId { get; set; }
    public bool IsEmote { get; set; } = true;
    public string ScdPath { get; set; } = "";
    public string CustomTimelinePath { get; set; } = "";
    public int AudioIndex { get; set; }
    public List<PenumbraModAssociation> ModAssociations { get; set; } = [];

    public ActionPreset Clone() => new()
    {
        Id = Id,
        Name = Name ?? "",
        IsDefault = IsDefault,
        ActionId = ActionId,
        IsEmote = IsEmote,
        ScdPath = ScdPath ?? "",
        CustomTimelinePath = CustomTimelinePath ?? "",
        AudioIndex = AudioIndex,
        ModAssociations = ModAssociations?.Select(m => m.Clone()).ToList() ?? [],
    };
}

public static class ActionPresetStore
{
    public static bool IsSelfManagedModDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        var trimmed = directory.Trim();
        if (!trimmed.StartsWith("DJstudio-", StringComparison.OrdinalIgnoreCase)) return false;
        var suffix = trimmed.AsSpan(9);
        return suffix.Length == 32 && Guid.TryParseExact(suffix, "N", out _);
    }

    public static List<PenumbraModAssociation> NormalizeAssociations(IEnumerable<PenumbraModAssociation>? items)
    {
        var result = new List<PenumbraModAssociation>();
        if (items is null) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.ModDirectory)) continue;
            var dir = item.ModDirectory.Trim();
            if (IsSelfManagedModDirectory(dir) || !seen.Add(dir)) continue;
            var clone = item.Clone();
            clone.ModDirectory = dir;
            clone.ModName = string.IsNullOrWhiteSpace(clone.ModName) ? dir : clone.ModName.Trim();
            result.Add(clone);
        }
        return result;
    }

    public static bool EnsureInitialized(
        List<ActionPreset> presets,
        ref Guid activeId,
        int legacyActionId,
        bool legacyEmote,
        string? legacyScdPath,
        string? legacyTimelinePath,
        int legacyAudioIndex,
        string defaultName)
    {
        var changed = false;
        if (presets.Count == 0)
        {
            var preset = new ActionPreset
            {
                Id = Guid.NewGuid(),
                Name = defaultName,
                IsDefault = true,
                ActionId = legacyActionId,
                IsEmote = legacyActionId > 0 ? legacyEmote : true,
                ScdPath = legacyScdPath?.Trim() ?? "",
                CustomTimelinePath = legacyTimelinePath?.Trim() ?? "",
                AudioIndex = Math.Max(0, legacyAudioIndex),
                ModAssociations = [],
            };
            presets.Add(preset);
            activeId = preset.Id;
            return true;
        }

        // Normalize existing entries and guarantee exactly one default preset.
        var defaultIndex = presets.FindIndex(p => p.IsDefault);
        if (defaultIndex < 0)
        {
            presets[0].IsDefault = true;
            defaultIndex = 0;
            changed = true;
        }
        for (var i = 0; i < presets.Count; i++)
        {
            var p = presets[i];
            if (i != defaultIndex && p.IsDefault)
            {
                p.IsDefault = false;
                changed = true;
            }
            if (p.Id == Guid.Empty)
            {
                p.Id = Guid.NewGuid();
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(p.Name))
            {
                p.Name = p.IsDefault ? defaultName : $"Preset {i + 1}";
                changed = true;
            }
            var normalized = NormalizeAssociations(p.ModAssociations);
            if (p.ModAssociations == null || normalized.Count != p.ModAssociations.Count)
            {
                p.ModAssociations = normalized;
                changed = true;
            }
        }

        var currentActiveId = activeId;
        if (currentActiveId == Guid.Empty || presets.All(p => p.Id != currentActiveId))
        {
            activeId = presets[defaultIndex].Id;
            changed = true;
        }
        return changed;
    }

    public static bool SameAssociations(
        IReadOnlyList<PenumbraModAssociation>? left,
        IReadOnlyList<PenumbraModAssociation>? right)
    {
        var a = left ?? [];
        var b = right ?? [];
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!a[i].ContentEquals(b[i])) return false;
        return true;
    }

    public static bool SameContent(ActionPreset a, ActionPreset b)
    {
        if (a.ActionId != b.ActionId || a.IsEmote != b.IsEmote || a.AudioIndex != b.AudioIndex)
            return false;
        if (!string.Equals((a.ScdPath ?? "").Trim(), (b.ScdPath ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals((a.CustomTimelinePath ?? "").Trim(), (b.CustomTimelinePath ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        return SameAssociations(a.ModAssociations, b.ModAssociations);
    }

    public static IReadOnlyList<(Guid CollectionId, string ModDirectory)> ComputeTempRemovals(
        IReadOnlyDictionary<Guid, HashSet<string>> applied,
        Guid targetCollection,
        IEnumerable<PenumbraModAssociation> nextAssociations)
    {
        var desired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in nextAssociations)
            if (!string.IsNullOrWhiteSpace(item.ModDirectory))
                desired.Add(item.ModDirectory.Trim());

        var removals = new List<(Guid CollectionId, string ModDirectory)>();
        foreach (var (collectionId, dirs) in applied)
        {
            foreach (var dir in dirs)
            {
                if (collectionId != targetCollection || !desired.Contains(dir))
                    removals.Add((collectionId, dir));
            }
        }
        return removals;
    }
}

namespace DJstudio.Core.Sources;

// Store stable song keys, never list indices, signed URLs or a second copy of the catalog.
public static class TrackOrdering
{
    public static IReadOnlyList<T> Apply<T>(IReadOnlyList<T> rows, string[]? saved, Func<T, string> key, bool newFirst = false)
    {
        if (saved == null || saved.Length == 0 || rows.Count < 2) return rows;
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < saved.Length; i++) positions.TryAdd(saved[i], i);
        // OrderBy is stable, so new songs retain the catalog's original order among themselves.
        return rows.OrderBy(row => positions.GetValueOrDefault(key(row), newFirst ? -1 : int.MaxValue)).ToArray();
    }

    // Reorder the visible subset in place within a copy. Search-hidden songs keep their original slots.
    public static string[]? Move(IEnumerable<string> keys, string source, string target, bool after, string filter = "")
    {
        var all = keys.ToArray();
        var slots = Enumerable.Range(0, all.Length)
            .Where(i => all[i].Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        var from = Array.FindIndex(slots, i => string.Equals(all[i], source, StringComparison.OrdinalIgnoreCase));
        var to = Array.FindIndex(slots, i => string.Equals(all[i], target, StringComparison.OrdinalIgnoreCase));
        if (from < 0 || to < 0 || from == to) return null;
        if (after) to++;
        if (from < to) to--;
        if (from == to) return null;
        var step = Math.Sign(to - from);
        var item = all[slots[from]];
        for (int i = from; i != to; i += step) all[slots[i]] = all[slots[i + step]];
        all[slots[to]] = item;
        return all;
    }
}

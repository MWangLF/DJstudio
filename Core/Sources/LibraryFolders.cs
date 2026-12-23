namespace DJstudio.Core.Sources;

// A single catalog entry can appear under more than one imported root without duplicating the file.
public sealed class LibraryFolders
{
    public const string All = "all";
    public const string Singles = "files";
    public const string Gd = "gd";
    public const string Other = "other";
    public sealed record Group(string Key, string Name, string Directory);

    private readonly HashSet<string> files;
    private readonly string gd;
    private readonly string other;
    public Group[] Groups { get; }

    public LibraryFolders(IEnumerable<string> folders, IEnumerable<string> singleFiles, string storage)
    {
        files = new HashSet<string>(singleFiles, StringComparer.OrdinalIgnoreCase);
        gd = MusicStorage.DownloadDirectory(storage, true);
        other = MusicStorage.DownloadDirectory(storage, false);
        var groups = new List<Group> { new(All, I18n.T("folder.all"), ""), new(Singles, I18n.T("folder.singles"), "") };
        var roots = folders.Where(Path.IsPathFullyQualified).Select(Path.TrimEndingDirectorySeparator)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => !Same(p, gd) && !Same(p, other)).ToArray();
        var names = roots.GroupBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var path in roots)
        {
            var name = Path.GetFileName(path);
            if (name.Length == 0 || names[name] > 1) name = path;
            groups.Add(new Group(path, name, path));
        }
        groups.Add(new Group(Gd, I18n.T("folder.gd_downloads"), gd));
        groups.Add(new Group(Other, I18n.T("folder.other_downloads"), other));
        Groups = groups.ToArray();
    }

    public int IndexOf(string key) => Math.Max(0, Array.FindIndex(Groups, group => Same(group.Key, key)));

    public IReadOnlyList<Track> Filter(IReadOnlyList<Track> tracks, int index)
    {
        var group = Groups[index];
        if (group.Key == All) return tracks;
        if (group.Key == Singles) return tracks.Where(t => files.Contains(t.Id)).ToArray();
        if (group.Directory.Length == 0) return [];
        var downloads = group.Key is Gd or Other;
        return tracks.Where(t => Inside(t.Id, group.Directory) &&
            (downloads || (!Inside(t.Id, gd) && !Inside(t.Id, other)))).ToArray();
    }

    private static bool Same(string x, string y) => StringComparer.OrdinalIgnoreCase.Equals(x, y);
    private static bool Inside(string file, string folder) => folder.Length > 0 && file.Length > folder.Length &&
        file.StartsWith(folder, StringComparison.OrdinalIgnoreCase) &&
        (Path.EndsInDirectorySeparator(folder) || file[folder.Length] == Path.DirectorySeparatorChar);
}

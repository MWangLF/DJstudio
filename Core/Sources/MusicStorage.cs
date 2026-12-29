namespace DJstudio.Core.Sources;

/// <summary>Paths below the folder selected in the music settings.</summary>
public static class MusicStorage
{
    public static string Root(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return "";
        var trimmed = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.GetFileName(trimmed).Equals("DJstudio", StringComparison.OrdinalIgnoreCase)
            ? trimmed : Path.Combine(folder, "DJstudio");
    }

    public static string CacheDirectory(string folder) => string.IsNullOrWhiteSpace(folder)
        ? "" : Path.Combine(Root(folder), "Cache");

    public static string ScdCacheDirectory(string folder) => string.IsNullOrWhiteSpace(folder)
        ? "" : Path.Combine(Root(folder), "ScdCache");

    public static string DownloadDirectory(string folder, bool gd) => string.IsNullOrWhiteSpace(folder)
        ? "" : Path.Combine(Root(folder), "Downloads", gd ? "GD音乐台" : "其他音源");

    public static string LyricsDirectory(string folder) => string.IsNullOrWhiteSpace(folder)
        ? "" : Path.Combine(Root(folder), "Lyrics");

    public static void EnsureDirectory(string folder, bool gd)
    {
        var root = Root(folder);
        EnsureFolder(root);
        EnsureFolder(Path.Combine(root, "Downloads"));
        EnsureFolder(DownloadDirectory(folder, gd));
    }

    public static void EnsureLyricsDirectory(string folder)
    {
        var root = Root(folder);
        EnsureFolder(root);
        EnsureFolder(LyricsDirectory(folder));
    }

    // Check each managed component before creating anything beneath it.
    internal static void EnsureFolder(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException(I18n.T("storage.err_abs_path"));
        if (!Path.Exists(path)) Directory.CreateDirectory(path);
        CheckDirectory(path);
    }

    internal static void CheckDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) ||
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException(I18n.T("storage.err_local_dir"));
    }
}

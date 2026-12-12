using DJstudio.Core.Sources;

internal static class LibraryFolderTests
{
    public static void Check(string temp)
    {
        var root = Directory.CreateDirectory(Path.Combine(temp, "library")).FullName;
        var a = Path.Combine(root, "one", "Mix");
        var b = Path.Combine(root, "two", "Mix");
        var sibling = a + "2";
        var storage = Path.Combine(a, "Saved");
        var gd = MusicStorage.DownloadDirectory(storage, true);
        var other = MusicStorage.DownloadDirectory(storage, false);
        string Song(string folder, string title)
        {
            var path = Path.Combine(Directory.CreateDirectory(folder).FullName, title + ".mp3");
            File.WriteAllBytes(path, [1]);
            return path;
        }
        var first = Song(a, "One");
        var nested = Song(Path.Combine(a, "Sub"), "Nested");
        var second = Song(b, "Two");
        var third = Song(sibling, "Three");
        var single = Song(root, "Single");
        var saved = Song(gd, "Saved");
        var custom = Song(other, "Custom");
        string[] folders = [a, b, sibling, a + Path.DirectorySeparatorChar];
        string[] files = [first, single];
        var views = new LibraryFolders(folders, files, storage);
        var local = new LocalTrackSource();
        Require(local.Reload(files, folders, storage, default) == 0, "library reload");
        var all = local.SearchAsync("", default).Result;
        Require(all.Count == 7 && views.Groups.Length == 7, "no duplicate groups or files");
        Require(views.Groups[views.IndexOf(a)].Name != views.Groups[views.IndexOf(b)].Name, "duplicate folder names");
        Require(views.IndexOf("missing") == views.IndexOf(LibraryFolders.All), "unknown group fallback");
        void Expect(string key, params string[] paths) => Require(views.Filter(all, views.IndexOf(key)).Select(t => t.Id)
            .Order().SequenceEqual(paths.Order()), "incorrect contents of " + key);
        Expect(a, first, nested);
        Expect(b, second);
        Expect(sibling, third);
        Expect(LibraryFolders.Singles, first, single);
        Expect(LibraryFolders.Gd, saved);
        Expect(LibraryFolders.Other, custom);
        Require(views.Filter(local.SearchAsync("Nested", default).Result, views.IndexOf(a)).Single().Id == nested, "filtered folder");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { local.Reload(files, [], "", cancelled.Token); throw new Exception("cancelled reload completed"); }
            catch (OperationCanceledException) { }
        }
        Require(local.SearchAsync("", default).Result.Count == 7, "cancelled reload kept old catalog");
        local.Reload([single], [b], storage, default);
        Require(local.SearchAsync("", default).Result.Count == 4, "download directories restored independently");
        local.Reload([single], [b], Path.Combine(root, "New"), default);
        Require(local.SearchAsync("", default).Result.Count == 2 && File.Exists(saved) && File.Exists(custom), "storage change keeps old files");
        Console.WriteLine("PASS: folder switching, nested roots, duplicate names, separate downloads, refresh and cancellation");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception("Library folders: " + message);
    }
}

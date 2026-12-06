using System.Security.Cryptography;

namespace WorkControl.Packaging;

/// <summary>Removes only files inventoried in an owned temporary directory.</summary>
public static class OwnedDirectory
{
    public sealed record Inventory(Dictionary<string, string> Files, HashSet<string> Directories);

    public static Inventory Capture(string root)
    {
        root = Path.GetFullPath(root);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(string directory)
        {
            PackageArchive.RejectLinks(directory);
            foreach (var item in Directory.EnumerateFileSystemEntries(directory))
            {
                PackageArchive.RejectLinks(item);
                var name = Path.GetRelativePath(root, item);
                if (Directory.Exists(item)) { directories.Add(name); Visit(item); }
                else { using var data = File.OpenRead(item); files.Add(name, Convert.ToHexString(SHA256.HashData(data))); }
            }
        }
        Visit(root);
        return new(files, directories);
    }

    public static void DeleteCaptured(string root, Inventory expected)
    {
        root = Path.GetFullPath(root);
        var current = Capture(root);
        if (!expected.Directories.SetEquals(current.Directories) || expected.Files.Count != current.Files.Count ||
            expected.Files.Any(pair => !current.Files.TryGetValue(pair.Key, out var hash) || hash != pair.Value))
            throw new InvalidDataException("Содержимое рабочего каталога изменилось; удаление остановлено.");
        foreach (var relative in expected.Files.Keys)
        {
            var path = Path.Combine(root, relative);
            PackageArchive.RejectLinks(path);
            File.Delete(path);
        }
        foreach (var relative in expected.Directories.OrderByDescending(x => x.Length))
        {
            var path = Path.Combine(root, relative);
            PackageArchive.RejectLinks(path);
            Directory.Delete(path, false);
        }
        PackageArchive.RejectLinks(root);
        Directory.Delete(root, false);
    }
}

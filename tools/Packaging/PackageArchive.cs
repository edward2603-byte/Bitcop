using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace WorkControl.Packaging;

public static class PackageArchive
{
    private const string IndexName = "workcontrol-package-v2.json";
    private const long MaximumExtractedBytes = 2L * 1024 * 1024 * 1024;
    public sealed record PackageFile(string Path, string Blob, string Sha256, long Length);
    public sealed record PackageIndex(int Version, PackageFile[] Files);

    public static string Create(string source, string destination, bool deduplicate)
    {
        source = System.IO.Path.GetFullPath(source);
        RejectLinks(source);
        RejectLinks(destination);
        if (File.Exists(destination)) throw new IOException("Архив уже существует.");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(destination))!);
        var files = new List<string>();
        void Walk(string directory)
        {
            RejectLinks(directory);
            foreach (var item in Directory.EnumerateFileSystemEntries(directory))
            {
                RejectLinks(item);
                if (Directory.Exists(item)) Walk(item); else files.Add(item);
            }
        }
        Walk(source);
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
        {
            var map = new List<PackageFile>(); var written = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in files.Order(StringComparer.Ordinal))
            {
                var name = System.IO.Path.GetRelativePath(source, file).Replace('\\', '/');
                ValidateName(name);
                if (Forbidden(name)) throw new InvalidDataException("Пакет содержит запрещённый тип файла.");
                using var input = File.OpenRead(file);
                var hash = Convert.ToHexString(SHA256.HashData(input)); input.Position = 0;
                var blob = deduplicate ? $"blobs/{hash}" : name;
                if (written.Add(blob)) { using var data = zip.CreateEntry(blob, CompressionLevel.SmallestSize).Open(); input.CopyTo(data); }
                map.Add(new(name, blob, hash, input.Length));
            }
            if (deduplicate)
            {
                using var index = zip.CreateEntry(IndexName, CompressionLevel.SmallestSize).Open();
                JsonSerializer.Serialize(index, new PackageIndex(2, map.ToArray()));
            }
        }
        using var archive = File.OpenRead(destination);
        return Convert.ToHexString(SHA256.HashData(archive));
    }

    public static void Extract(Stream payload, string expectedHash, string destination, IEnumerable<string>? requiredFiles = null)
    {
        if (!payload.CanSeek) throw new InvalidDataException("Для проверки комплекта требуется поток с позиционированием.");
        payload.Position = 0;
        if (!Convert.ToHexString(SHA256.HashData(payload)).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Встроенный комплект повреждён.");
        payload.Position = 0;
        destination = System.IO.Path.GetFullPath(destination);
        RejectLinks(destination);
        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            throw new InvalidDataException("Распаковка допускается только в пустой каталог.");
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > 10000) throw new InvalidDataException("Слишком много файлов в пакете.");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            ValidateName(entry.FullName.TrimEnd('/'));
            if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("Ссылки в архиве запрещены.");
            if (!entries.TryAdd(entry.FullName, entry)) throw new InvalidDataException("Повторяющийся путь в архиве.");
        }
        PackageFile[] files;
        if (entries.TryGetValue(IndexName, out var indexEntry))
        {
            if (indexEntry.Length > 4 * 1024 * 1024) throw new InvalidDataException("Слишком большой индекс пакета.");
            using var indexStream = indexEntry.Open();
            PackageIndex index;
            try { index = JsonSerializer.Deserialize<PackageIndex>(indexStream) ?? throw new InvalidDataException("Отсутствует индекс."); }
            catch (JsonException error) { throw new InvalidDataException("Повреждён индекс комплекта.", error); }
            if (index.Version != 2 || index.Files is null || index.Files.Length > 10000) throw new InvalidDataException("Неверная версия или состав пакета.");
            if (index.Files.Any(f => f is null || f.Path is null || f.Blob is null || f.Sha256 is null)) throw new InvalidDataException("Неполная запись индекса.");
            files = index.Files;
            var blobs = files.Select(f => f.Blob).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (entries.Count != blobs.Count + 1 || blobs.Any(b => !entries.ContainsKey(b))) throw new InvalidDataException("Неполный состав пакета.");
        }
        else files = zip.Entries.Where(e => !e.FullName.EndsWith('/')).Select(e => new PackageFile(e.FullName, e.FullName, "", e.Length)).ToArray();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long total = 0;
        foreach (var file in files)
        {
            ValidateName(file.Path);
            if (Forbidden(file.Path) || !targets.Add(file.Path) || file.Length < 0 || file.Length > MaximumExtractedBytes ||
                (total += file.Length) > MaximumExtractedBytes || !entries.TryGetValue(file.Blob, out var entry) || entry.Length != file.Length)
                throw new InvalidDataException("Некорректный состав или размер комплекта.");
            if (indexEntry is not null && (file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit) || file.Blob != "blobs/" + file.Sha256))
                throw new InvalidDataException("Некорректная ссылка на содержимое.");
        }
        // Validate every target before creating any file.
        foreach (var target in targets)
        {
            var parent = target;
            while (parent.LastIndexOf('/') is var slash && slash >= 0)
            {
                parent = parent[..slash];
                if (targets.Contains(parent)) throw new InvalidDataException("Путь одновременно является файлом и каталогом.");
            }
        }
        if (requiredFiles is not null)
            foreach (var required in requiredFiles)
            {
                ValidateName(required);
                if (!targets.Contains(required)) throw new InvalidDataException("В комплекте отсутствует обязательный файл: " + required);
            }
        var createdFiles = new List<string>();
        var createdDirectories = new List<string>();
        void EnsureDirectory(string path)
        {
            if (Directory.Exists(path)) { RejectLinks(path); return; }
            var parent = System.IO.Path.GetDirectoryName(path);
            if (parent is not null) EnsureDirectory(parent);
            RejectLinks(path);
            Directory.CreateDirectory(path);
            createdDirectories.Add(path);
        }
        try
        {
            EnsureDirectory(destination);
            var buffer = new byte[81920];
            foreach (var file in files)
            {
                var target = System.IO.Path.GetFullPath(System.IO.Path.Combine(destination, file.Path.Replace('/', System.IO.Path.DirectorySeparatorChar)));
                if (!target.StartsWith(destination.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Путь выходит за пределы пакета.");
                RejectLinks(target);
                EnsureDirectory(System.IO.Path.GetDirectoryName(target)!);
                using var input = entries[file.Blob].Open();
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                createdFiles.Add(target);
                long copied = 0; int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    copied += count;
                    if (copied > file.Length) throw new InvalidDataException("Распакованный файл превышает заявленный размер.");
                    output.Write(buffer, 0, count);
                }
                if (output.Length != file.Length) throw new InvalidDataException("Размер файла не совпадает.");
                if (file.Sha256.Length > 0)
                {
                    output.Position = 0;
                    if (Convert.ToHexString(SHA256.HashData(output)) != file.Sha256) throw new InvalidDataException("Хеш файла не совпадает.");
                }
            }
        }
        catch
        {
            // Only paths created by this extraction are eligible for cleanup. Never
            // recursively delete a directory: unexpected files must be retained.
            foreach (var path in createdFiles.AsEnumerable().Reverse())
            {
                try { RejectLinks(path); File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (var path in createdDirectories.AsEnumerable().Reverse())
                try { RejectLinks(path); Directory.Delete(path, recursive: false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('\\') || System.IO.Path.IsPathRooted(name)) throw new InvalidDataException("Некорректный путь.");
        foreach (var part in name.Split('/'))
        {
            var stem = part.Split('.')[0].ToUpperInvariant();
            if (part.Length == 0 || part is "." or ".." || part.TrimEnd(' ', '.') != part || part.Any(c => c < 32 || "<>:\"|?*".Contains(c)) ||
                stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '1' and <= '9'))
                throw new InvalidDataException("Некорректное имя файла.");
        }
    }

    public static void RejectLinks(string path)
    {
        for (var item = System.IO.Path.GetFullPath(path); !string.IsNullOrEmpty(item); item = System.IO.Path.GetDirectoryName(item))
            if ((File.Exists(item) || Directory.Exists(item)) && (File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Ссылки в пути не допускаются.");
    }

    private static bool Forbidden(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        return new[] { ".pfx", ".p12", ".key", ".db", ".sqlite", ".sqlite3" }.Contains(System.IO.Path.GetExtension(name), StringComparer.OrdinalIgnoreCase) ||
            name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("password", StringComparison.OrdinalIgnoreCase) || name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("credential", StringComparison.OrdinalIgnoreCase);
    }
}

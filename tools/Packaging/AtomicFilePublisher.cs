using System.Security.Cryptography;

namespace WorkControl.Packaging;

/// <summary>Publishes a verified file without removing the previous file first.</summary>
public static class AtomicFilePublisher
{
    public static void Publish(string candidate, string destination, string expectedSha256)
    {
        candidate = Path.GetFullPath(candidate);
        destination = Path.GetFullPath(destination);
        if (string.Equals(candidate, destination, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Кандидат и целевой файл совпадают.");
        if (!string.Equals(Path.GetPathRoot(candidate), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Атомарная замена требует файлов на одном томе.");
        PackageArchive.RejectLinks(candidate);
        PackageArchive.RejectLinks(destination);
        using (var input = File.OpenRead(candidate))
            if (!Convert.ToHexString(SHA256.HashData(input)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Хеш нового файла не совпадает; прежний файл сохранён.");

        if (File.Exists(destination)) File.Replace(candidate, destination, null);
        else File.Move(candidate, destination);
    }
}

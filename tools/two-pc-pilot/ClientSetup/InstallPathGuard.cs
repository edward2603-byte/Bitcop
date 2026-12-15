using System.IO;

namespace WorkControl.PilotClientSetup;

// Reject an existing link before attempting to create anything beneath it.
// The checks do not protect against a concurrent replacement after validation.
public static class InstallPathGuard
{
    public static void EnsureDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? throw new InvalidOperationException("Не удалось определить корень пути установки.");
        var current = root;
        Check(current);
        foreach (var component in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            try { Check(current); }
            catch (FileNotFoundException) { Directory.CreateDirectory(current); Check(current); }
            catch (DirectoryNotFoundException) { Directory.CreateDirectory(current); Check(current); }
        }
    }

    private static void Check(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Каталог установки или его родитель является ссылкой.");
        if ((attributes & FileAttributes.Directory) == 0)
            throw new InvalidOperationException("Компонент пути установки не является каталогом.");
    }
}

using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace WorkControl.PilotClientSetup;

public static class InstallPathGuard
{
    private const uint ReadAttributes = 0x80;
    private const uint GenericRead = 0x80000000;
    private const uint ShareRead = 1;
    private const uint ShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    public static void EnsureDirectory(string path)
    {
        using var lease = AcquireDirectory(path);
    }

    // Keep every ancestor open without delete sharing while the caller uses the path.
    // This blocks renaming/replacing a checked directory during installation.
    public static IDisposable AcquireDirectory(string path)
    {
        var handles = new List<SafeFileHandle>();
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full) ?? throw new InvalidOperationException("Не удалось определить корень пути установки.");
            var current = root;
            LockAndCheck(current, handles);
            foreach (var component in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, component);
                try { _ = File.GetAttributes(current); }
                catch (FileNotFoundException) { Directory.CreateDirectory(current); }
                catch (DirectoryNotFoundException) { Directory.CreateDirectory(current); }
                LockAndCheck(current, handles);
            }
            return new DirectoryLease(handles);
        }
        catch { foreach (var handle in handles) handle.Dispose(); throw; }
    }

    public static IDisposable AcquireVerifiedFile(string path, string expectedHash)
    {
        var directory = AcquireDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        FileStream? stream = null;
        try
        {
            var handle = CreateFileW(path, GenericRead, ShareRead, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, "Не удалось безопасно открыть файл: " + path);
            }
            try { stream = new FileStream(handle, FileAccess.Read); }
            catch { handle.Dispose(); throw; }
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Файл является ссылкой.");
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Файл не совпадает с контрольной суммой пакета.");
            return new VerifiedFileLease(directory, stream);
        }
        catch { stream?.Dispose(); directory.Dispose(); throw; }
    }

    private static void LockAndCheck(string path, List<SafeFileHandle> handles)
    {
        var handle = CreateFileW(path, ReadAttributes, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, "Не удалось безопасно открыть каталог установки: " + path);
        }
        handles.Add(handle);
        Check(path);
    }

    private static void Check(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Каталог установки или его родитель является ссылкой.");
        if ((attributes & FileAttributes.Directory) == 0)
            throw new InvalidOperationException("Компонент пути установки не является каталогом.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    private sealed class DirectoryLease(List<SafeFileHandle> handles) : IDisposable
    {
        public void Dispose() { foreach (var handle in handles) handle.Dispose(); }
    }

    private sealed class VerifiedFileLease(IDisposable directory, FileStream stream) : IDisposable
    {
        public void Dispose() { stream.Dispose(); directory.Dispose(); }
    }
}

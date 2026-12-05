using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using WorkControl.Packaging;

namespace WorkControl.OneClick;

public partial class App : Application
{
    private static readonly Dictionary<string, HashSet<string>> OwnedPackages = new(StringComparer.OrdinalIgnoreCase);
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!e.Args.Contains("--self-test", StringComparer.Ordinal))
        {
            MainWindow = new MainWindow(); MainWindow.Show(); return;
        }
        var exitCode = 0; string? setup = null;
        try { setup = ExtractPackage(); WorkControl.OneClick.MainWindow.RunSelfTests(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or CryptographicException or System.ComponentModel.Win32Exception or ArgumentException)
        { exitCode = 1; }
        finally { if (setup is not null) TryCleanupPackage(setup); Shutdown(exitCode); }
    }

    internal static string ExtractPackage()
    {
        using var resource = typeof(App).Assembly.GetManifestResourceStream("WorkControl.ClientPackage.zip") ?? throw new InvalidOperationException("В установщике отсутствует комплект клиента.");
        using var hashResource = typeof(App).Assembly.GetManifestResourceStream("WorkControl.ClientPackage.sha256") ?? throw new InvalidOperationException("В установщике отсутствует контрольная сумма.");
        using var reader = new StreamReader(hashResource);
        var expectedHash = reader.ReadToEnd().Trim();
        var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "InstallerPackages");
        PackageArchive.RejectLinks(parent);
        var folder = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        PackageArchive.Extract(resource, expectedHash, folder, ["setup/WorkControl.PilotClientSetup.exe"]);
        var setup = Path.Combine(folder, "setup", "WorkControl.PilotClientSetup.exe");
        if (!File.Exists(setup)) throw new InvalidOperationException("В комплекте отсутствует установщик клиента.");
        OwnedPackages[folder] = SafeFiles(folder);
        return setup;
    }

    // Only this instance's exact staging directory is eligible after its child exits.
    // Unknown files or reparse points retain the directory for manual inspection.
    internal static void TryCleanupPackage(string setup)
    {
        var folder = Path.GetDirectoryName(Path.GetDirectoryName(setup));
        if (folder is null || !OwnedPackages.TryGetValue(folder, out var expected)) return;
        try
        {
            if (!expected.SetEquals(SafeFiles(folder))) return;
            foreach (var process in Process.GetProcessesByName("WorkControl.Agent"))
            {
                using (process)
                    if (process.MainModule?.FileName?.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true) return;
            }
            Directory.Delete(folder, recursive: true); OwnedPackages.Remove(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private static HashSet<string> SafeFiles(string directory)
    {
        PackageArchive.RejectLinks(directory);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Directory.EnumerateFileSystemEntries(directory))
        {
            PackageArchive.RejectLinks(item);
            if (Directory.Exists(item)) result.UnionWith(SafeFiles(item)); else result.Add(item);
        }
        return result;
    }
}

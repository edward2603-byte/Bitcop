using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Windows;

namespace WorkControl.OneClick;

public partial class App : Application
{
    private const string ExpectedSha256 = "5130FD15810C475B50EE84E0D77207384756AADA44289BCE9B300FB4E2F0074E";
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!e.Args.Contains("--self-test", StringComparer.Ordinal))
        {
            MainWindow = new MainWindow();
            MainWindow.Show();
            return;
        }
        var exitCode = 0;
        try
        {
            ExtractPackage();
            WorkControl.OneClick.MainWindow.RunSelfTests();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or CryptographicException or System.ComponentModel.Win32Exception or InvalidDataException or ArgumentException)
        {
            exitCode = 1;
        }
        finally { Shutdown(exitCode); }
    }

    internal static string ExtractPackage()
    {
            using var resource = typeof(App).Assembly.GetManifestResourceStream("WorkControl.ClientPackage.zip") ?? throw new InvalidOperationException("В установщике отсутствует комплект клиента.");
            using var payload = new MemoryStream();
            resource.CopyTo(payload);
            payload.Position = 0;
            if (!Convert.ToHexString(SHA256.HashData(payload)).Equals(ExpectedSha256, StringComparison.Ordinal)) throw new InvalidOperationException("Встроенный комплект повреждён.");
            payload.Position = 0;
            var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "InstallerPackages");
            Directory.CreateDirectory(parent);
            var folder = Path.Combine(parent, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var prefix = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            using (var zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true))
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in zip.Entries)
                {
                    var target = Path.GetFullPath(Path.Combine(folder, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !seen.Add(target)) throw new InvalidOperationException("Некорректный состав встроенного комплекта.");
                    if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using var input = entry.Open();
                    using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    input.CopyTo(output);
                }
            }
            var setup = Path.Combine(folder, "setup", "WorkControl.PilotClientSetup.exe");
            if (!File.Exists(setup)) throw new InvalidOperationException("Во встроенном комплекте отсутствует установщик клиента.");
            return setup;
    }
}

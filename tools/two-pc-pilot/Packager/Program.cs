using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

Console.OutputEncoding = Encoding.UTF8;
var repo = Directory.GetCurrentDirectory();
if (!File.Exists(Path.Combine(repo, "manager.bat"))) { Console.Error.WriteLine("Запустите сборку из корня проекта WorkControl."); return 1; }
var release = Path.Combine(repo, "release", "two-pc-pilot");
var currentBuild = args.Length == 1 && args[0] == "--current";
if (currentBuild)
    release = Path.Combine(repo, "release", "current", "package-work");
else if (args.Length == 2 && (args[0] == "--build" || args[0] == "--build-new" || args[0] == "--compact") && Guid.TryParseExact(args[1], "N", out _))
    release = Path.Combine(release, "builds", args[1]);
else if (args.Length > 0 && !(args.Length == 1 && args[0] == "--feedback"))
{
    Console.Error.WriteLine("Используйте --feedback или --build <идентификатор сборки>.");
    return 1;
}
var zipPath = Path.Combine(release, currentBuild ? "CLIENT_WORKCONTROL.zip" : args.Length > 0 && args[0] == "--feedback" ? "CLIENT_WORKCONTROL_FEEDBACK.zip" : args.Length > 0 && args[0] == "--build-new" ? "CLIENT_WORKCONTROL_UPDATED.zip" : args.Length > 0 && args[0] == "--compact" ? "CLIENT_WORKCONTROL_COMPACT.zip" : "CLIENT_WORKCONTROL.zip");
if (File.Exists(zipPath)) { Console.Error.WriteLine("Клиентский архив уже существует. Перезапись запрещена."); return 1; }
var certificatePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "Pilot2PC", "certificate", "server.cer");
var stage = Path.Combine(release, "package-staging-" + Guid.NewGuid().ToString("N"));
try
{
    using var certificate = X509CertificateLoader.LoadCertificateFromFile(certificatePath);
    if (certificate.HasPrivateKey || !certificate.Subject.Equals("CN=workcontrol-pilot.test", StringComparison.OrdinalIgnoreCase) || certificate.NotAfter <= DateTime.Now)
        throw new InvalidOperationException("Открытый сертификат не соответствует тестовому серверу.");
    Directory.CreateDirectory(stage);
    CopyDirectory(Path.Combine(release, args.Length > 0 && args[0] == "--feedback" ? "agent-feedback" : "agent"), Path.Combine(stage, "agent"));
    CopyDirectory(Path.Combine(release, currentBuild || args.Length > 0 && args[0] == "--compact" ? "compact-client-setup" : "client-setup"), Path.Combine(stage, "setup"));
    CopyDirectory(Path.Combine(release, currentBuild || args.Length > 0 && args[0] == "--compact" ? "compact-hosts-setup" : "hosts-setup"), Path.Combine(stage, "hosts-setup"));
    CopyDirectory(Path.Combine(release, "managed-setup"), Path.Combine(stage, "managed-setup"));
    foreach (var file in new[] { "CLIENT_START.cmd", "CLIENT_REAL_TEST.cmd", "CLIENT_SETUP.cmd", "CLIENT_UNINSTALL.cmd" })
    {
        var sourceText = File.ReadAllText(Path.Combine(repo, "tools", "two-pc-pilot", "client", file), Encoding.UTF8);
        var windowsText = sourceText.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
        File.WriteAllText(Path.Combine(stage, file), windowsText, new UTF8Encoding(false));
    }
    var publicBytes = certificate.Export(X509ContentType.Cert);
    File.WriteAllBytes(Path.Combine(stage, "pilot-public.cer"), publicBytes);
    foreach (var required in new[] { "agent/WorkControl.Agent.exe", "setup/WorkControl.PilotClientSetup.exe", "hosts-setup/WorkControl.HostsSetup.exe", "managed-setup/WorkControl.ManagedSetup.exe" })
        if (!File.Exists(Path.Combine(stage, required))) throw new InvalidOperationException("Не найден обязательный компонент клиента.");
    var files = Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal)
        .Select(file => new { path = Path.GetRelativePath(stage, file).Replace('\\', '/'), sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))) }).ToArray();
    var manifest = new { version = 1, server = "workcontrol-pilot.test", serverIp = "192.168.1.215", port = 27520, certificateSha256 = Convert.ToHexString(SHA256.HashData(publicBytes)), files };
    File.WriteAllText(Path.Combine(stage, "manifest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    ZipFile.CreateFromDirectory(stage, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
    using var zip = ZipFile.OpenRead(zipPath);
    foreach (var entry in zip.Entries)
    {
        if (Forbidden(entry.FullName)) throw new InvalidOperationException("В архиве обнаружен запрещённый файл.");
        if (entry.FullName == "manifest.json") continue;
        var expected = files.SingleOrDefault(file => string.Equals(file.path, entry.FullName, StringComparison.Ordinal));
        if (expected is null) throw new InvalidOperationException("В архиве обнаружен лишний файл.");
        using var data = entry.Open();
        if (!Convert.ToHexString(SHA256.HashData(data)).Equals(expected.sha256, StringComparison.Ordinal)) throw new InvalidOperationException("Хеш файла в архиве не совпадает.");
    }
    if (zip.Entries.Count != files.Length + 1) throw new InvalidOperationException("Состав архива неполный.");
    Console.WriteLine("Клиентский архив: " + zipPath);
    using var archive = File.OpenRead(zipPath);
    Console.WriteLine("SHA-256 архива: " + Convert.ToHexString(SHA256.HashData(archive)));
    Console.WriteLine("Сверьте отпечаток сертификата по доверенному каналу: " + manifest.certificateSha256);
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or CryptographicException)
{
    Console.Error.WriteLine("Архив не подтверждён: " + error.Message);
    Console.Error.WriteLine("Если архив был частично создан, не используйте его до отдельной проверки.");
    return 1;
}

static bool Forbidden(string path)
{
    var name = Path.GetFileName(path);
    var ext = Path.GetExtension(name);
    return new[] { ".pfx", ".p12", ".key", ".db", ".sqlite", ".sqlite3" }.Contains(ext, StringComparer.OrdinalIgnoreCase)
        || name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)
        || name.Contains("credential", StringComparison.OrdinalIgnoreCase) || name.Contains("password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase);
}

static void CopyDirectory(string source, string destination)
{
    var root = new DirectoryInfo(source);
    if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Каталог сборки отсутствует или является ссылкой.");
    Directory.CreateDirectory(destination);
    foreach (var entry in root.EnumerateFileSystemInfos())
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("В сборке обнаружена ссылка.");
        if (entry is DirectoryInfo directory) CopyDirectory(directory.FullName, Path.Combine(destination, directory.Name));
        else
        {
            if (Forbidden(entry.Name)) throw new InvalidOperationException("В сборке обнаружен запрещённый файл.");
            File.Copy(entry.FullName, Path.Combine(destination, entry.Name), overwrite: false);
        }
    }
}

using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using WorkControl.Packaging;

// Reproducible, isolated profiles. No installation, services, hosts or database changes.
var repo = Directory.GetCurrentDirectory();
if (File.Exists(Path.Combine(repo, "AGENTS.md")) && args is ["--ci-fixture"])
{
    // Not deployable. CI checks the outer bootstrap/extractor without certificates,
    // real registration or launching an installer on the runner.
    var fixture = Path.Combine(repo, "artifacts", "package-fixture");
    if (Directory.Exists(fixture)) throw new IOException("Каталог фикстуры уже существует.");
    Directory.CreateDirectory(Path.Combine(fixture, "setup"));
    File.WriteAllText(Path.Combine(fixture, "setup", "WorkControl.PilotClientSetup.exe"), "SYNTHETIC CI FIXTURE - NOT EXECUTABLE");
    File.WriteAllText(Path.Combine(fixture, "manifest.json"), "{\"synthetic\":true}");
    PackageArchive.Create(fixture, Path.Combine(repo, "artifacts", "ci-package.zip"), true);
    return 0;
}
if (!File.Exists(Path.Combine(repo, "AGENTS.md")) || args.Length != 1 || args[0] is not ("A" or "B" or "C" or "D" or "--republish-b"))
{ Console.Error.WriteLine("Из корня репозитория: dotnet run --project tools/PackageProfiles -- A|B|C|D|--republish-b"); return 1; }
var republish = args[0] == "--republish-b";
var profile = republish ? "B" : args[0];
var profileRoot = Path.Combine(repo, "release", "optimization", "profiles", profile);
var root = republish ? Path.Combine(profileRoot, ".build-work") : profileRoot;
if (!republish && Directory.Exists(root)) { Console.Error.WriteLine("Каталог профиля уже существует; он не изменён: " + root); return 2; }
if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < 900L * 1024 * 1024)
{ Console.Error.WriteLine("Для безопасного сравнения нужно не менее 900 МиБ свободного места."); return 3; }
FileStream? buildLock = null;
var ownWorkspace = false;
var publishedAll = false;
var stage = Path.Combine(root, "stage");
var contained = profile != "C"; var single = profile == "D"; var deduplicate = profile == "B";
try
{
    PackageArchive.RejectLinks(profileRoot);
    if (republish)
    {
        Directory.CreateDirectory(profileRoot);
        var lockPath = Path.Combine(profileRoot, ".republish.lock");
        PackageArchive.RejectLinks(lockPath);
        buildLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (Directory.Exists(root) || File.Exists(root))
            throw new IOException("Рабочий каталог уже существует и не изменён: " + root);
    }
    Directory.CreateDirectory(root);
    ownWorkspace = true;
    Directory.CreateDirectory(stage);
    async Task Run(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true };
        info.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(root, "selftest-runtime");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить сборку.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"Сборка завершилась с кодом {process.ExitCode}.");
    }
    foreach (var (project, folder) in new[] {
        ("src/agent/WorkControl.Agent/WorkControl.Agent.csproj", "agent"),
        ("tools/two-pc-pilot/ClientSetup/WorkControl.PilotClientSetup.csproj", "setup"),
        ("tools/two-pc-pilot/HostsSetup/WorkControl.HostsSetup.csproj", "hosts-setup"),
        ("tools/two-pc-pilot/ManagedSetup/WorkControl.ManagedSetup.csproj", "managed-setup") })
    {
        // ClientSetup identifies the installed agent by the DLL hash in manifest v1.
        // Keep that contract; profile D compresses helpers, not the agent DLL away.
        var singleComponent = single && folder != "agent";
        await Run("dotnet", "publish", project, "-c", "Release", "-r", "win-x64", "--self-contained", contained ? "true" : "false",
            "-p:UseAppHost=true", "-p:PublishReadyToRun=false", "-p:DebugType=None", "-p:DebugSymbols=false",
            "-p:PublishSingleFile=" + singleComponent.ToString().ToLowerInvariant(), "-p:EnableCompressionInSingleFile=" + singleComponent.ToString().ToLowerInvariant(),
            "-p:IncludeNativeLibrariesForSelfExtract=" + singleComponent.ToString().ToLowerInvariant(), "-o", Path.Combine(stage, folder));
    }
    var certificatePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "Pilot2PC", "certificate", "server.cer");
    using var certificate = X509CertificateLoader.LoadCertificateFromFile(certificatePath);
    if (certificate.HasPrivateKey || certificate.Subject != "CN=workcontrol-pilot.test" || certificate.NotAfter <= DateTime.Now)
        throw new InvalidOperationException("Нет действующего открытого сертификата пилота.");
    var publicBytes = certificate.Export(X509ContentType.Cert);
    File.WriteAllBytes(Path.Combine(stage, "pilot-public.cer"), publicBytes);
    foreach (var name in new[] { "CLIENT_START.cmd", "CLIENT_REAL_TEST.cmd", "CLIENT_SETUP.cmd", "CLIENT_UNINSTALL.cmd" })
        File.WriteAllText(Path.Combine(stage, name), File.ReadAllText(Path.Combine(repo, "tools", "two-pc-pilot", "client", name)).Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
    var entries = Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(file => {
        using var data = File.OpenRead(file);
        return new { path = Path.GetRelativePath(stage, file).Replace('\\', '/'), sha256 = Convert.ToHexString(SHA256.HashData(data)) };
    }).ToArray();
    File.WriteAllText(Path.Combine(stage, "manifest.json"), JsonSerializer.Serialize(new { version = 1, server = "workcontrol-pilot.test", serverIp = "192.168.1.215", port = 27520,
        certificateSha256 = Convert.ToHexString(SHA256.HashData(publicBytes)), files = entries }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    var folderBytes = Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
    var agentBytes = Directory.EnumerateFiles(Path.Combine(stage, "agent"), "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
    var zip = Path.Combine(root, "ClientPackage.zip");
    var zipHash = PackageArchive.Create(stage, zip, deduplicate);
    // Verification extracts AFTER releasing our own temporary publish tree so that
    // the comparison fits a small disk. Only this invocation's new folder is removed.
    var expected = Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).ToDictionary(file => Path.GetRelativePath(stage, file), file => {
        using var data = File.OpenRead(file); return Convert.ToHexString(SHA256.HashData(data));
    });
    var beforePack = OwnedDirectory.Capture(stage);
    if (beforePack.Files.Count != expected.Count || beforePack.Files.Any(pair => !expected.TryGetValue(pair.Key, out var hash) || hash != pair.Value))
        throw new InvalidDataException("Состав временного комплекта изменился после упаковки.");
    OwnedDirectory.DeleteCaptured(stage, beforePack);
    var unpack = Stopwatch.StartNew(); var allocated = GC.GetTotalAllocatedBytes();
    using (var payload = File.OpenRead(zip)) PackageArchive.Extract(payload, zipHash, stage);
    unpack.Stop(); allocated = GC.GetTotalAllocatedBytes() - allocated;
    var actual = Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).ToArray();
    if (actual.Length != expected.Count) throw new InvalidDataException("Потерян файл после упаковки.");
    foreach (var file in actual)
    {
        using var data = File.OpenRead(file);
        if (!expected.TryGetValue(Path.GetRelativePath(stage, file), out var hash) || hash != Convert.ToHexString(SHA256.HashData(data))) throw new InvalidDataException("Нарушена целостность после упаковки.");
    }
    var extracted = OwnedDirectory.Capture(stage);
    if (extracted.Files.Count != expected.Count || extracted.Files.Any(pair => !expected.TryGetValue(pair.Key, out var hash) || hash != pair.Value))
        throw new InvalidDataException("Состав распакованного комплекта изменился после проверки.");
    OwnedDirectory.DeleteCaptured(stage, extracted);
    var publish = Path.Combine(root, "installer");
    await Run("dotnet", "publish", "tools/two-pc-pilot/OneClick/WorkControl.OneClick.csproj", "-c", "Release", "-r", "win-x64",
        "--self-contained", contained ? "true" : "false", "-p:PackageZip=" + zip, "-p:PublishSingleFile=true", "-p:EnableCompressionInSingleFile=" + (contained ? "true" : "false"),
        "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:PublishReadyToRun=false", "-p:DebugType=None", "-p:DebugSymbols=false", "-o", publish);
    var installer = Path.Combine(publish, "Установить_WorkControl.exe");
    var selfTest = Stopwatch.StartNew(); await Run(installer, "--self-test"); selfTest.Stop();
    var temporaryRuntime = Path.Combine(root, "selftest-runtime");
    if (Directory.Exists(temporaryRuntime))
    {
        var runtime = OwnedDirectory.Capture(temporaryRuntime);
        OwnedDirectory.DeleteCaptured(temporaryRuntime, runtime);
    }
    string installerHash; long installerBytes;
    using (var installerData = File.OpenRead(installer))
    { installerBytes = installerData.Length; installerHash = Convert.ToHexString(SHA256.HashData(installerData)); }
    var report = new { profile, selfContained = contained, singleFileComponents = single, deduplicated = deduplicate,
        executableBytes = installerBytes, zipBytes = new FileInfo(zip).Length, expandedPackageBytes = folderBytes, agentBytes,
        unpackMilliseconds = unpack.Elapsed.TotalMilliseconds, unpackAllocatedBytes = allocated,
        fileCount = expected.Count, zipSha256 = zipHash, installerSha256 = installerHash, roundtripVerified = true,
        bootstrapSelfTestExitCode = 0, bootstrapSelfTestMilliseconds = selfTest.Elapsed.TotalMilliseconds,
        cleanWindowsInstallation = "NOT TESTED", generatedAtUtc = DateTimeOffset.UtcNow };
    var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
    File.WriteAllText(Path.Combine(root, "size-report.json"), json, new UTF8Encoding(false));
    if (republish)
    {
        var target = Path.Combine(profileRoot, "installer", "Установить_WorkControl.exe");
        PackageArchive.RejectLinks(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        AtomicFilePublisher.Publish(installer, target, installerHash);
        // The executable is the commit point. If later steps fail, warn explicitly;
        // the previously published archive and report are kept until replaced.
        try
        {
            AtomicFilePublisher.Publish(zip, Path.Combine(profileRoot, "ClientPackage.zip"), zipHash);
            var reportPath = Path.Combine(root, "size-report.json");
            string reportHash; using (var data = File.OpenRead(reportPath)) reportHash = Convert.ToHexString(SHA256.HashData(data));
            AtomicFilePublisher.Publish(reportPath, Path.Combine(profileRoot, "size-report.json"), reportHash);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine("Новый установщик опубликован, но ZIP или отчёт не обновлены: " + error.Message);
            Console.Error.WriteLine("Файл EXE может не соответствовать ZIP/отчёту; проверьте хеши перед использованием.");
            return 1;
        }
        Console.WriteLine("Установщик: " + target);
        publishedAll = true;
    }
    Console.WriteLine(json);
    return 0;
}
catch (Exception error) { Console.Error.WriteLine(error); Console.Error.WriteLine("Незавершённый профиль: " + root); return 1; }
finally
{
    if (republish && ownWorkspace && Directory.Exists(root))
    {
        try
        {
            if (publishedAll)
            {
                // All expected files were moved; only known empty directories may remain.
                var installerDirectory = Path.Combine(root, "installer");
                PackageArchive.RejectLinks(installerDirectory);
                if (Directory.Exists(installerDirectory)) Directory.Delete(installerDirectory, false);
                PackageArchive.RejectLinks(root);
                Directory.Delete(root, false);
            }
            else Console.Error.WriteLine("Рабочий каталог сохранён после ошибки: " + root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { Console.Error.WriteLine("Рабочий каталог сохранён; удалите его только после проверки: " + root + ". Причина: " + error.Message); }
    }
    buildLock?.Dispose();
}

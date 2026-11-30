using System.Net;
using System.Security.Principal;
using System.Text;
using WorkControl.PilotHostsSetup;

Console.OutputEncoding = Encoding.UTF8;
const string serverAddress = "192.168.1.215";
const string clientAddress = "192.168.1.41";
const string testName = "workcontrol-pilot.test";
const string tag = "# WorkControl-Pilot2PC";
if (args.Length > 1 || (args.Length == 1 && args[0] is not ("--client" or "--rollback-client")))
{
    Console.Error.WriteLine("Неизвестный режим настройки.");
    return 1;
}
var rollback = args.Length == 1 && args[0] == "--rollback-client";
var expectedLocalAddress = args.Length == 1 ? clientAddress : serverAddress;
var identity = WindowsIdentity.GetCurrent();
if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
{
    Console.Error.WriteLine("Для добавления локального имени нужны права администратора Windows.");
    return 1;
}
try
{
    if (!rollback && !System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
        .SelectMany(x => x.GetIPProperties().UnicastAddresses)
        .Any(x => x.Address.Equals(IPAddress.Parse(expectedLocalAddress))))
        throw new InvalidOperationException("Адрес компьютера изменился; настройка остановлена.");

    var hosts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");
    if ((File.GetAttributes(hosts) & FileAttributes.ReparsePoint) != 0)
        throw new InvalidOperationException("Файл hosts является ссылкой; настройка остановлена.");
    if (rollback)
    {
        var rollbackBackupDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "Pilot2PC", "backup");
        Directory.CreateDirectory(rollbackBackupDirectory);
        using var stream = new FileStream(hosts, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (stream.Length > 10 * 1024 * 1024) throw new InvalidOperationException("Слишком большой файл hosts; автоматическое изменение остановлено.");
        var before = new byte[(int)stream.Length];
        stream.ReadExactly(before);
        var after = HostsContent.RemoveOwnedEntry(before);
        if (after is null) { Console.WriteLine("Тестовая запись не найдена; файл hosts не изменён."); return 0; }
        var rollbackBackupPath = Path.Combine(rollbackBackupDirectory, "hosts-before-rollback-" + Guid.NewGuid().ToString("N") + ".bak");
        using (var backup = new FileStream(rollbackBackupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) backup.Write(before);
        try
        {
            stream.Position = 0;
            stream.Write(after);
            stream.SetLength(after.Length);
            stream.Flush(flushToDisk: true);
        }
        catch (IOException)
        {
            try { stream.Position = 0; stream.Write(before); stream.SetLength(before.Length); stream.Flush(flushToDisk: true); } catch (IOException) { }
            throw;
        }
        Console.WriteLine("Точная тестовая запись hosts удалена; остальные байты сохранены.");
        return 0;
    }
    var matches = File.ReadLines(hosts)
        .Select(line => new { Line = line, Parts = line.Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) })
        .Where(x => x.Parts.Skip(1).Any(name => name.Equals(testName, StringComparison.OrdinalIgnoreCase)))
        .ToArray();
    if (matches.Length > 0)
    {
        if (matches.Length == 1 && matches[0].Parts[0] == serverAddress && matches[0].Line.Contains(tag, StringComparison.Ordinal))
        {
            Console.WriteLine("Тестовая запись уже существует; повторное изменение не требуется.");
            return args.Length == 1 ? 10 : 0;
        }
        throw new InvalidOperationException("Имя уже присутствует в hosts; существующие записи не изменены.");
    }

    var backupDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "Pilot2PC", "backup");
    Directory.CreateDirectory(backupDirectory);
    var backupPath = Path.Combine(backupDirectory, "hosts-before-pilot-" + Guid.NewGuid().ToString("N") + ".bak");
    File.Copy(hosts, backupPath, overwrite: false);
    using (var stream = new FileStream(hosts, FileMode.Append, FileAccess.Write, FileShare.Read))
    {
        var line = Encoding.ASCII.GetBytes($"\r\n{serverAddress} {testName} {tag}\r\n");
        stream.Write(line);
        stream.Flush(flushToDisk: true);
    }
    Console.WriteLine("Локальная тестовая запись добавлена; прочие записи сохранены.");
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
{
    Console.Error.WriteLine($"Настройка имени не завершена: {error.Message}");
    return 1;
}

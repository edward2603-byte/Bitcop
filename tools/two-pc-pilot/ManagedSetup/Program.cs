using System.Diagnostics;
using System.Security.Principal;
using System.Xml.Linq;
using Microsoft.Win32;

Console.OutputEncoding = System.Text.Encoding.UTF8;
const string taskName = "WorkControlPilotClient";
const string registryPath = @"Software\WorkControl\ManagedClient";
var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WorkControl", "Pilot");
var executable = Path.Combine(root, "agent", "WorkControl.Agent.exe");
var taskFile = Path.Combine(Path.GetDirectoryName(root)!, "WorkControlPilotClient.task.xml");
bool createdKey = false;
bool createdTaskFile = false;
try
{
    using var identity = WindowsIdentity.GetCurrent();
    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) throw new InvalidOperationException("Запустите установку от администратора Windows.");
    var ownExpected = Path.Combine(root, "managed-setup", "WorkControl.ManagedSetup.exe");
    if (!string.Equals(Path.GetFullPath(Environment.ProcessPath!), ownExpected, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Установщик должен запускаться только из проверенной защищённой папки Program Files.");
    if (args.Length == 1 && args[0] == "--uninstall")
        return await ManagedUninstall.RunAsync(root, executable, taskName, registryPath);
    if (args.Length != 1) throw new InvalidOperationException("Укажите SID пользователя Windows, в сеансе которого должен работать клиент.");
    var sid = new SecurityIdentifier(args[0]);
    if (!sid.IsAccountSid()) throw new InvalidOperationException("Нужен SID конкретного пользователя Windows.");
    _ = sid.Translate(typeof(NTAccount));
    if (!File.Exists(executable) || !File.Exists(Path.Combine(root, "manifest.json"))) throw new InvalidOperationException("Комплект в защищённой папке неполон.");
    foreach (var item in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Prepend(root))
        if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Комплект содержит ссылку; установка остановлена.");
    using (var existing = Registry.LocalMachine.OpenSubKey(registryPath))
        if (existing is not null) throw new InvalidOperationException("Системная установка уже существует. Автоматическая замена и удаление запрещены.");
    if (File.Exists(taskFile)) throw new InvalidOperationException("Найден существующий служебный файл задачи. Установка остановлена.");
    if (Run("schtasks.exe", "/Query", "/TN", taskName) == 0) throw new InvalidOperationException("Задача Windows с таким именем уже существует.");

    // Reset access on the exact installation directory only. Never grant write access to Users.
    if (Run("icacls.exe", root, "/reset", "/T", "/C") != 0 ||
        Run("icacls.exe", root, "/inheritance:r", "/grant:r", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", "*S-1-5-32-545:(OI)(CI)RX", "/T", "/C") != 0)
        throw new InvalidOperationException("Не удалось настроить права каталога. Задача и системная конфигурация не созданы.");

    XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    var document = new XDocument(new XElement(ns + "Task", new XAttribute("version", "1.4"),
        new XElement(ns + "RegistrationInfo", new XElement(ns + "Description", "WorkControl: видимый агент согласованного пилота")),
        new XElement(ns + "Triggers", new XElement(ns + "LogonTrigger", new XElement(ns + "Enabled", "true"), new XElement(ns + "UserId", sid.Value))),
        new XElement(ns + "Principals", new XElement(ns + "Principal", new XAttribute("id", "User"), new XElement(ns + "UserId", sid.Value), new XElement(ns + "LogonType", "InteractiveToken"), new XElement(ns + "RunLevel", "LeastPrivilege"))),
        new XElement(ns + "Settings", new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"), new XElement(ns + "DisallowStartIfOnBatteries", "false"), new XElement(ns + "StopIfGoingOnBatteries", "false"), new XElement(ns + "ExecutionTimeLimit", "PT0S"), new XElement(ns + "Enabled", "true")),
        new XElement(ns + "Actions", new XAttribute("Context", "User"), new XElement(ns + "Exec", new XElement(ns + "Command", executable), new XElement(ns + "Arguments", "--real-pilot"), new XElement(ns + "WorkingDirectory", Path.GetDirectoryName(executable)!)))));
    using (var file = new FileStream(taskFile, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { createdTaskFile = true; document.Save(file); }
    using (var key = Registry.LocalMachine.CreateSubKey(registryPath, true) ?? throw new InvalidOperationException("Не удалось создать системную конфигурацию."))
    {
        createdKey = true;
        key.SetValue("ExecutablePath", executable, RegistryValueKind.String);
        key.SetValue("UserSid", sid.Value, RegistryValueKind.String);
    }
    if (Run("schtasks.exe", "/Create", "/TN", taskName, "/XML", taskFile) != 0) throw new InvalidOperationException("Windows не создала задачу автозапуска.");
    Console.WriteLine("Системная настройка создана. Запустите CLIENT_SETUP.cmd от имени выбранного пользователя для регистрации и согласия.");
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Security.SecurityException or System.ComponentModel.Win32Exception or IdentityNotMappedException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or KeyNotFoundException or FormatException)
{
    if (createdKey) Registry.LocalMachine.DeleteSubKey(registryPath, false);
    Console.Error.WriteLine("Системная установка не завершена: " + error.Message);
    return 1;
}
finally { if (createdTaskFile) File.Delete(taskFile); }

static int Run(string name, params string[] arguments)
{
    var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, name)) { UseShellExecute = false, CreateNoWindow = true };
    foreach (var arg in arguments) start.ArgumentList.Add(arg);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить средство Windows: " + name);
    process.WaitForExit();
    return process.ExitCode;
}

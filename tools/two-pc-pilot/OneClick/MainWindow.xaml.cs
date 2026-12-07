using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace WorkControl.OneClick;

public partial class MainWindow : Window
{
    private static string UserRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl");
    private static string Versions => Path.Combine(UserRoot, "ClientVersions");
    private static string Profile => Path.Combine(UserRoot, "Pilot2PC-Real");
    private static string ManagedExe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WorkControl", "Pilot", "managed-setup", "WorkControl.ManagedSetup.exe");
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "WorkControlRealPilot";

    public MainWindow() { InitializeComponent(); Closed += (_, _) => Application.Current.Shutdown(); RefreshStatus(); }
    private void Check_Click(object sender, RoutedEventArgs e) => RefreshStatus();
    private void RefreshStatus()
    {
        try
        {
            var versions = Directory.Exists(Versions) ? Directory.GetDirectories(Versions).Count(IsVersionDirectory) : 0;
            var profile = File.Exists(Path.Combine(Profile, "agent-settings.json")) || File.Exists(Path.Combine(Profile, "agent-credential.bin")) || File.Exists(Path.Combine(Profile, "agent-registration.pending"));
            using var machine = Registry.LocalMachine.OpenSubKey(@"Software\WorkControl\ManagedClient");
            var managed = machine is not null || File.Exists(ManagedExe);
            StatusText.Text = $"Пользовательская установка: {(versions > 0 ? $"найдена ({versions})" : "не найдена")}.\nРегистрация клиента: {(profile ? "найдена" : "не найдена")}.\nСистемная установка: {(managed ? "найдена или требует проверки" : "не найдена")}.\nПроверены известные расположения WorkControl.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { StatusText.Text = "Не удалось проверить установку: " + ex.Message; }
    }
    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEnabled) return;
        string? setup = null;
        IsEnabled = false;
        try
        {
            setup = await Task.Run(App.ExtractPackage);
            using var child = Process.Start(new ProcessStartInfo(setup) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(setup)! }) ?? throw new InvalidOperationException("Не удалось открыть установку.");
            StatusText.Text = "Открыто окно установки. Следуйте подсказкам в нём.";
            await child.WaitForExitAsync();
            RefreshStatus();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException or System.ComponentModel.Win32Exception or ArgumentException) { StatusText.Text = "Установка не запущена: " + ex.Message; }
        finally { if (setup is not null) App.TryCleanupPackage(setup); IsEnabled = true; }
    }
    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var machine = Registry.LocalMachine.OpenSubKey(@"Software\WorkControl\ManagedClient");
            if (machine is not null || File.Exists(ManagedExe))
            {
                var expectedAgent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WorkControl", "Pilot", "agent", "WorkControl.Agent.exe");
                if (!File.Exists(ManagedExe) || !string.Equals(machine?.GetValue("ExecutablePath") as string, expectedAgent, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Системная установка неполная или отличается от ожидаемой. Автоматическое удаление остановлено.");
                var systemRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WorkControl");
                foreach (var item in new[] { systemRoot, Path.Combine(systemRoot, "Pilot"), Path.GetDirectoryName(ManagedExe)!, ManagedExe }) RejectLink(item);
                if (MessageBox.Show("Найдена системная установка. Запустить её удаление? Потребуются права Windows и пароль администратора WorkControl. Локальная очередь сохранится.", "WorkControl", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                var start = new ProcessStartInfo(ManagedExe) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(ManagedExe)! };
                start.ArgumentList.Add("--uninstall");
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить системное удаление.");
                StatusText.Text = "Запущено системное удаление. Следуйте подсказкам в отдельном окне, затем нажмите «Проверить».";
                return;
            }
            var processes = Process.GetProcessesByName("WorkControl.Agent");
            try { if (processes.Length > 0) throw new InvalidOperationException("Сначала завершите клиент через значок в трее и повторите удаление."); }
            finally { foreach (var process in processes) process.Dispose(); }
            if (MessageBox.Show("Удалить клиент и его пользовательский автозапуск? Серверная история не удаляется.", "WorkControl", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            var dataChoice = MessageBox.Show("Сохранить локальную регистрацию и очередь событий?\n\nДа — сохранить данные для прежнего сотрудника.\nНет — удалить данные для подключения другого сотрудника; неотправленные события будут потеряны.\nОтмена — ничего не удалять.", "WorkControl — локальные данные", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
            if (dataChoice == MessageBoxResult.Cancel) return;
            if (Directory.Exists(UserRoot)) RejectLink(UserRoot);
            var versionDirs = PlanVersionRemoval(Versions);
            if (dataChoice == MessageBoxResult.No) ValidateProfile(Profile);
            using var run = Registry.CurrentUser.OpenSubKey(RunKey, true);
            var current = run?.GetValue(RunName) as string;
            if (current is not null && !IsOwnedRunValue(current, Versions)) throw new InvalidOperationException("Запись автозапуска отличается от ожидаемой; она не изменена.");
            if (current is not null) run!.DeleteValue(RunName, false);
            foreach (var directory in versionDirs) Directory.Delete(directory, recursive: true);
            if (dataChoice == MessageBoxResult.No && Directory.Exists(Profile)) Directory.Delete(Profile, recursive: true);
            StatusText.Text = "Пользовательский клиент удалён. " + (dataChoice == MessageBoxResult.Yes ? "Локальная регистрация и очередь сохранены." : "Локальная регистрация и очередь удалены.") + " Сертификат и сетевое имя не изменялись. Серверную регистрацию при необходимости должен отозвать администратор.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException or System.ComponentModel.Win32Exception or ArgumentException) { StatusText.Text = "Удаление не завершено: " + ex.Message; }
    }
    private static bool IsVersionDirectory(string path) { var name = Path.GetFileName(path); return name.Length == 64 && name.All(Uri.IsHexDigit); }
    private static IReadOnlyList<string> PlanVersionRemoval(string root)
    {
        if (!Directory.Exists(root)) return Array.Empty<string>();
        RejectLink(root);
        var result = new List<string>();
        foreach (var dir in Directory.GetDirectories(root))
        {
            if (!IsVersionDirectory(dir)) continue;
            RejectLink(dir);
            if (!File.Exists(Path.Combine(dir, "WorkControl.Agent.exe"))) throw new InvalidOperationException("Найдена неполная папка версии; автоматическое удаление остановлено.");
            ValidateTree(dir);
            result.Add(dir);
        }
        return result;
    }
    private static void ValidateTree(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            RejectLink(entry);
            if (Directory.Exists(entry)) ValidateTree(entry);
            else if (!new[] { ".exe", ".dll", ".json", ".pdb", ".xml", ".config" }.Contains(Path.GetExtension(entry), StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("В папке программы найден посторонний файл; удаление остановлено.");
        }
    }
    private static void ValidateProfile(string profile)
    {
        if (!Directory.Exists(profile)) return;
        RejectLink(profile);
        string[] allowed = ["agent-settings.json", "agent-credential.bin", "agent-registration.pending", "agent-buffer.db", "agent-buffer.db-wal", "agent-buffer.db-shm", "agent-buffer.db-journal"];
        foreach (var item in Directory.EnumerateFileSystemEntries(profile))
        {
            RejectLink(item);
            var name = Path.GetFileName(item);
            if (Directory.Exists(item) || (!allowed.Contains(name, StringComparer.OrdinalIgnoreCase) && !ProfileTemporaryFile.IsOwned(name)))
                throw new InvalidOperationException("В папке данных найден неизвестный файл; удаление остановлено.");
        }
    }
    private static void RejectLink(string path) { if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Обнаружена ссылка; удаление остановлено."); }
    private static bool IsOwnedRunValue(string value, string root)
    {
        if (!value.StartsWith('"')) return false;
        var end = value.IndexOf('"', 1);
        if (end < 0 || !string.Equals(value[(end + 1)..].Trim(), "--real-pilot --autostart", StringComparison.Ordinal)) return false;
        var path = Path.GetFullPath(value[1..end]);
        var parent = Path.GetDirectoryName(path);
        return parent is not null && IsVersionDirectory(parent) && string.Equals(Path.GetDirectoryName(parent), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase) && string.Equals(Path.GetFileName(path), "WorkControl.Agent.exe", StringComparison.OrdinalIgnoreCase);
    }

    internal static void RunSelfTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "WorkControl-Manager-Test-" + Guid.NewGuid().ToString("N"));
        var versions = Path.Combine(root, "ClientVersions");
        var version = Path.Combine(versions, new string('a', 64));
        var profile = Path.Combine(root, "Pilot2PC-Real");
        Directory.CreateDirectory(version);
        Directory.CreateDirectory(profile);
        try
        {
            var exe = Path.Combine(version, "WorkControl.Agent.exe");
            File.WriteAllText(exe, "test");
            File.WriteAllText(Path.Combine(profile, "agent-settings.json"), "{}");
            File.WriteAllText(Path.Combine(profile, ".agent-settings.json." + Guid.NewGuid().ToString("N") + ".tmp"), "test");
            if (PlanVersionRemoval(versions).Count != 1 || !IsOwnedRunValue($"\"{exe}\" --real-pilot --autostart", versions) || IsOwnedRunValue("other", versions)) throw new InvalidOperationException("Не пройдена проверка обнаружения клиента.");
            ValidateProfile(profile);
            var unknown = Path.Combine(profile, "unknown-file.txt");
            File.WriteAllText(unknown, "test");
            var rejected = false;
            try { ValidateProfile(profile); } catch (InvalidOperationException) { rejected = true; }
            if (!rejected) throw new InvalidOperationException("Не пройдена проверка посторонних файлов.");
            File.Delete(unknown);
            foreach (var dir in PlanVersionRemoval(versions)) Directory.Delete(dir, true);
            if (!Directory.Exists(profile) || Directory.Exists(version)) throw new InvalidOperationException("Не пройдена проверка сохранения данных.");
            ValidateProfile(profile);
            Directory.Delete(profile, true);
            if (Directory.Exists(profile)) throw new InvalidOperationException("Не пройдена проверка удаления данных.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}

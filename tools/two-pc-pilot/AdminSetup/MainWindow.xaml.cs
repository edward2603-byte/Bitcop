using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace WorkControl.PilotAdminSetup;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var password = PasswordInput.Password;
        if (string.IsNullOrWhiteSpace(password) || password != PasswordAgain.Password)
        {
            StatusText.Text = "Введите одинаковый пароль в обоих полях.";
            return;
        }
        CreateButton.IsEnabled = false;
        try
        {
            var pilot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "Pilot2PC");
            var database = Path.Combine(pilot, "data", "pilot.db");
            var certificate = Path.Combine(pilot, "certificate", "server.pfx");
            var encryptedPassword = Path.Combine(pilot, "certificate", "password.dpapi");
            var serverDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "server"));
            var serverExecutable = Path.Combine(serverDirectory, "WorkControl.Api.exe");
            if (!File.Exists(database) || !File.Exists(certificate) || !File.Exists(encryptedPassword) || !File.Exists(serverExecutable))
                throw new InvalidOperationException("Не найдена тестовая база, сертификат или серверный пакет. Подготовьте сервер заново по инструкции.");
            var encrypted = Convert.FromHexString((await File.ReadAllTextAsync(encryptedPassword)).Trim());
            var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                var start = new ProcessStartInfo(serverExecutable) { WorkingDirectory = serverDirectory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                start.ArgumentList.Add("--bootstrap-admin");
                start.Environment["WorkControl__Mode"] = "Pilot";
                start.Environment["WorkControl__SeedSyntheticPilot"] = "true";
                start.Environment["Security__PilotHost"] = "workcontrol-pilot.test";
                start.Environment["Security__DataProtectionKeyPath"] = Path.Combine(pilot, "keys");
                start.Environment["ASPNETCORE_URLS"] = "https://workcontrol-pilot.test:27520";
                start.Environment["ASPNETCORE_Kestrel__Certificates__Default__Path"] = certificate;
                start.Environment["ASPNETCORE_Kestrel__Certificates__Default__Password"] = Encoding.Unicode.GetString(plain);
                start.Environment["ConnectionStrings__WorkControl"] = $"Data Source={database}";
                start.Environment["Database__AutoMigrate"] = "true";
                start.Environment["Logging__LogLevel__Default"] = "Warning";
                start.Environment["WORKCONTROL_BOOTSTRAP_EMAIL"] = "admin@workcontrol.local";
                start.Environment["WORKCONTROL_BOOTSTRAP_PASSWORD"] = password;
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить серверный компонент.");
                start.Environment.Remove("WORKCONTROL_BOOTSTRAP_PASSWORD");
                start.Environment.Remove("ASPNETCORE_Kestrel__Certificates__Default__Password");
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                await stdoutTask;
                await stderrTask;
                StatusText.Text = process.ExitCode switch
                {
                    0 => "Администратор тестового сервера создан. Запомните пароль: программа его не показывает.",
                    2 => "В тестовой базе уже есть пользователь. Пароль не изменён.",
                    3 => "Пароль не соответствует требованиям. Попробуйте другой.",
                    _ => "Создать администратора не удалось. Проверьте подготовку тестового сервера."
                };
                if (process.ExitCode == 0) { PasswordInput.Clear(); PasswordAgain.Clear(); }
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or FormatException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            StatusText.Text = $"Настройка не выполнена: {error.Message}";
        }
        finally { CreateButton.IsEnabled = true; }
    }
}

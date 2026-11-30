using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace WorkControl.PilotServerLauncher;

public partial class MainWindow : Window
{
    private const string ServerIp = "192.168.1.215";
    private const int Port = 27520;
    private const string BaseUrl = "https://workcontrol-pilot.test:27520";
    private Process? _server;
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        var monitor = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        monitor.Tick += (_, _) =>
        {
            if (_busy || _server is null || !_server.HasExited) return;
            _server.Dispose();
            _server = null;
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            OpenButton.IsEnabled = false;
            StatusText.Text = "Сервер завершил работу. Подключение больше недоступно.";
        };
        monitor.Start();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _server is not null) return;
        _busy = true;
        StartButton.IsEnabled = false;
        try
        {
            var ip = IPAddress.Parse(ServerIp);
            if (!NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => a.Address.Equals(ip)))
                throw new InvalidOperationException("Адрес сервера изменился. Запуск остановлен; проверьте настройки пилота.");
            var resolved = await Dns.GetHostAddressesAsync("workcontrol-pilot.test");
            if (!resolved.Contains(ip)) throw new InvalidOperationException("Тестовое имя указывает на другой адрес. Проверьте локальное имя сервера.");
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x => x.Port == Port))
                throw new InvalidOperationException("Порт 27520 уже занят. Существующий процесс не остановлен.");
            var pilot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "Pilot2PC");
            var database = Path.Combine(pilot, "data", "pilot.db");
            var certificate = Path.Combine(pilot, "certificate", "server.pfx");
            var passwordFile = Path.Combine(pilot, "certificate", "password.dpapi");
            var serverDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "server"));
            var serverExecutable = Path.Combine(serverDirectory, "WorkControl.Api.exe");
            foreach (var file in new[] { database, certificate, passwordFile, serverExecutable, Path.Combine(serverDirectory, "wwwroot", "index.html") })
                if (!File.Exists(file)) throw new InvalidOperationException("Не найден компонент пилота. Проверьте подготовку сервера.");
            var encrypted = Convert.FromHexString((await File.ReadAllTextAsync(passwordFile)).Trim());
            var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                var info = new ProcessStartInfo(serverExecutable) { WorkingDirectory = serverDirectory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                info.Environment["WorkControl__Mode"] = "Pilot";
                info.Environment["WorkControl__SeedSyntheticPilot"] = "true";
                info.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
                info.Environment["Security__PilotHost"] = "workcontrol-pilot.test";
                info.Environment["Security__PilotBindAddress"] = ServerIp;
                info.Environment["Security__DataProtectionKeyPath"] = Path.Combine(pilot, "keys");
                info.Environment["ASPNETCORE_URLS"] = BaseUrl;
                info.Environment["ASPNETCORE_Kestrel__Certificates__Default__Path"] = certificate;
                info.Environment["ASPNETCORE_Kestrel__Certificates__Default__Password"] = Encoding.Unicode.GetString(plain);
                info.Environment["ConnectionStrings__WorkControl"] = $"Data Source={database}";
                info.Environment["Database__Provider"] = "Sqlite";
                // The test database is initialized separately; startup must not migrate it without a backup.
                info.Environment["Database__AutoMigrate"] = "false";
                info.Environment["Logging__LogLevel__Default"] = "Warning";
                info.Environment.Remove("WORKCONTROL_BOOTSTRAP_PASSWORD");
                _server = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить сервер.");
                info.Environment.Remove("ASPNETCORE_Kestrel__Certificates__Default__Password");
                _server.OutputDataReceived += (_, _) => { };
                _server.ErrorDataReceived += (_, _) => { };
                _server.BeginOutputReadLine();
                _server.BeginErrorReadLine();
            }
            finally { CryptographicOperations.ZeroMemory(plain); }

            StatusText.Text = "Сервер запускается; проверяется защищённое соединение…";
            using var handler = new HttpClientHandler { UseProxy = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
            var ready = false;
            for (var attempt = 0; attempt < 20 && !ready; attempt++)
            {
                if (_server.HasExited) throw new InvalidOperationException("Сервер завершился при запуске. Проверьте подготовку пилота.");
                try
                {
                    using var response = await client.GetAsync(BaseUrl + "/health");
                    if (response.IsSuccessStatusCode)
                    {
                        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                        ready = json.RootElement.TryGetProperty("mode", out var mode) && mode.GetString() == "Pilot";
                    }
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) { }
                if (!ready) await Task.Delay(250);
            }
            if (!ready) throw new InvalidOperationException("Сервер не прошёл проверку HTTPS. Проверьте имя и доверие сертификату.");
            StatusText.Text = "Сервер отвечает по HTTPS. Соединение со вторым компьютером ещё не проверено.";
            StopButton.IsEnabled = true;
            OpenButton.IsEnabled = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or FormatException or InvalidOperationException or System.Net.Sockets.SocketException or Win32Exception or JsonException)
        {
            var stopped = StopOwnedServer();
            StatusText.Text = $"Запуск не завершён: {error.Message}" + (stopped ? "" : " Не удалось остановить запущенный процесс.");
            StartButton.IsEnabled = stopped;
            StopButton.IsEnabled = !stopped;
        }
        finally { _busy = false; }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var stopped = StopOwnedServer();
        StatusText.Text = stopped ? "Сервер остановлен." : "Не удалось остановить сервер. Процесс не забыт; попробуйте ещё раз.";
        StartButton.IsEnabled = stopped;
        StopButton.IsEnabled = !stopped;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(BaseUrl) { UseShellExecute = true }); }
        catch (Win32Exception) { StatusText.Text = "Не удалось открыть браузер. Адрес панели: " + BaseUrl; }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_busy) { e.Cancel = true; return; }
        if (_server is not null && MessageBox.Show("Остановить тестовый сервер и закрыть окно?", "WorkControl", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) { e.Cancel = true; return; }
        if (!StopOwnedServer()) { e.Cancel = true; StatusText.Text = "Не удалось остановить сервер. Окно оставлено открытым."; }
    }

    private bool StopOwnedServer()
    {
        if (_server is not null)
        {
            try
            {
                if (!_server.HasExited) { _server.Kill(); if (!_server.WaitForExit(5000)) return false; }
            }
            catch (InvalidOperationException) { return false; }
            catch (Win32Exception) { return false; }
            _server.Dispose();
            _server = null;
        }
        StopButton.IsEnabled = false;
        OpenButton.IsEnabled = false;
        return true;
    }
}

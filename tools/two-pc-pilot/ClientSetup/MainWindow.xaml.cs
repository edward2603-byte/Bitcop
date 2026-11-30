using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Windows;

namespace WorkControl.PilotClientSetup;

public partial class MainWindow : Window
{
    private const string ClientIp = "192.168.1.41";
    private const string ServerIp = "192.168.1.215";
    private const string ServerName = "workcontrol-pilot.test";
    private const int Port = 27520;

    public MainWindow() => InitializeComponent();

    private async void Setup_Click(object sender, RoutedEventArgs e)
    {
        SetupButton.IsEnabled = false;
        RollbackButton.IsEnabled = false;
        var hostConfigured = false;
        var certificateAdded = false;
        try
        {
            var baseDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
            var manifestPath = Path.Combine(baseDirectory, "manifest.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
            var manifest = document.RootElement;
            if (manifest.GetProperty("version").GetInt32() != 1 || manifest.GetProperty("server").GetString() != ServerName ||
                manifest.GetProperty("serverIp").GetString() != ServerIp || manifest.GetProperty("port").GetInt32() != Port)
                throw new InvalidOperationException("Параметры пакета не соответствуют тестовому серверу.");
            var expectedCertificateHash = manifest.GetProperty("certificateSha256").GetString() ?? throw new InvalidOperationException("В пакете нет отпечатка сертификата.");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var root = baseDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if ((File.GetAttributes(baseDirectory) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Корневой каталог пакета является ссылкой.");
            foreach (var entry in manifest.GetProperty("files").EnumerateArray())
            {
                var relative = entry.GetProperty("path").GetString();
                if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) throw new InvalidOperationException("Некорректный путь в манифесте.");
                var full = Path.GetFullPath(Path.Combine(root, relative));
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !paths.Add(full)) throw new InvalidOperationException("Некорректный или повторный файл в манифесте.");
                if (!File.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Файл пакета отсутствует или является ссылкой.");
                for (var parent = Path.GetDirectoryName(full); parent is not null && parent.StartsWith(root, StringComparison.OrdinalIgnoreCase); parent = Path.GetDirectoryName(parent))
                    if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Каталог пакета является ссылкой.");
                await using var stream = File.OpenRead(full);
                if (!Convert.ToHexString(await SHA256.HashDataAsync(stream)).Equals(entry.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Проверка целостности файла пакета не прошла.");
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(baseDirectory, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Пакет содержит ссылку.");
                if ((attributes & FileAttributes.Directory) == 0 && !Path.GetFullPath(entry).Equals(manifestPath, StringComparison.OrdinalIgnoreCase) && !paths.Contains(Path.GetFullPath(entry)))
                    throw new InvalidOperationException("В папке пакета найден дополнительный файл. Распакуйте архив в пустую папку.");
            }
            var certPath = Path.GetFullPath(Path.Combine(root, "pilot-public.cer"));
            var hostSetup = Path.GetFullPath(Path.Combine(root, "hosts-setup", "WorkControl.HostsSetup.exe"));
            var agent = Path.GetFullPath(Path.Combine(root, "agent", "WorkControl.Agent.exe"));
            foreach (var required in new[] { certPath, hostSetup, agent, Path.GetFullPath(Path.Combine(root, "CLIENT_START.cmd")), Path.GetFullPath(Environment.ProcessPath!) })
                if (!paths.Contains(required)) throw new InvalidOperationException("Не хватает обязательного файла в манифесте.");
            if (!NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => a.Address.Equals(IPAddress.Parse(ClientIp))))
                throw new InvalidOperationException("Этот компьютер не имеет ожидаемого адреса 192.168.1.41. Настройки не изменены.");
            var certificateBytes = await File.ReadAllBytesAsync(certPath);
            var actualHash = Convert.ToHexString(SHA256.HashData(certificateBytes));
            if (!actualHash.Equals(expectedCertificateHash, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Отпечаток открытого сертификата не совпадает с манифестом.");
            using var certificate = X509CertificateLoader.LoadCertificate(certificateBytes);
            if (certificate.HasPrivateKey || !certificate.Subject.Equals("CN=" + ServerName, StringComparison.OrdinalIgnoreCase) ||
                DateTime.Now < certificate.NotBefore || DateTime.Now > certificate.NotAfter)
                throw new InvalidOperationException("Тестовый сертификат имеет неверное имя или срок действия.");
            var stateDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "Pilot2PC");
            var marker = Path.Combine(stateDirectory, "client-trust.json");
            if (File.Exists(marker))
            {
                using var existingState = JsonDocument.Parse(await File.ReadAllTextAsync(marker));
                if (existingState.RootElement.GetProperty("sha256").GetString() != actualHash)
                    throw new InvalidOperationException("Обнаружены настройки другого тестового сертификата. Замена не выполняется автоматически.");
            }
            var question = $"Проверьте SHA-256 по серверу:\n\n{actualHash}\n\nСрок действия до {certificate.NotAfter:g}.\n\nВы сверили отпечаток и разрешаете доверять этому сертификату текущему пользователю Windows?";
            if (MessageBox.Show(question, "WorkControl — проверка сертификата", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                throw new InvalidOperationException("Доверие сертификату не подтверждено.");
            if (MessageBox.Show($"Разрешить добавить одну локальную запись {ServerName} → {ServerIp}? Потребуется запрос администратора Windows.", "WorkControl — локальное имя", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                throw new InvalidOperationException("Изменение локального имени не подтверждено.");
            var setupStart = new ProcessStartInfo(hostSetup) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            setupStart.ArgumentList.Add("--client");
            using var setup = Process.Start(setupStart) ?? throw new InvalidOperationException("Запрос администратора не запущен.");
            await setup.WaitForExitAsync();
            if (setup.ExitCode is not (0 or 10)) throw new InvalidOperationException("Локальное имя не изменено: проверьте права и отсутствие конфликта в hosts.");
            var hostsAdded = setup.ExitCode == 0;
            hostConfigured = true;

            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            var alreadyTrusted = store.Certificates.Cast<X509Certificate2>().Any(item => item.Thumbprint == certificate.Thumbprint);
            Directory.CreateDirectory(stateDirectory);
            if (File.Exists(marker))
            {
                using var state = JsonDocument.Parse(await File.ReadAllTextAsync(marker));
                if (state.RootElement.GetProperty("sha256").GetString() != actualHash) throw new InvalidOperationException("Обнаружены настройки другого тестового сертификата. Замена не выполняется автоматически.");
                if (!state.RootElement.GetProperty("addedBySetup").GetBoolean() && !alreadyTrusted)
                    throw new InvalidOperationException("Прежнее доверие изменилось. Сначала отмените предыдущие тестовые настройки.");
            }
            else
            {
                var state = JsonSerializer.Serialize(new { sha256 = actualHash, thumbprint = certificate.Thumbprint, addedBySetup = !alreadyTrusted, hostsAddedBySetup = hostsAdded });
                await using var markerStream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await using var writer = new StreamWriter(markerStream);
                await writer.WriteAsync(state);
            }
            if (!alreadyTrusted) { store.Add(certificate); certificateAdded = true; }
            store.Close();

            var resolved = await Dns.GetHostAddressesAsync(ServerName);
            if (!resolved.Contains(IPAddress.Parse(ServerIp))) throw new InvalidOperationException("Имя сервера указывает на другой адрес.");
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Parse(ServerIp), Port).WaitAsync(TimeSpan.FromSeconds(6));
            using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await tls.AuthenticateAsClientAsync(ServerName).WaitAsync(TimeSpan.FromSeconds(6));
            using var remote = X509CertificateLoader.LoadCertificate(tls.RemoteCertificate!.Export(X509ContentType.Cert));
            if (!Convert.ToHexString(SHA256.HashData(remote.RawData)).Equals(actualHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Сервер предъявил другой сертификат. Соединение остановлено.");
            // Match the agent's system proxy behavior, so setup cannot report ready while its HTTP client fails.
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
            using var response = await client.GetAsync($"https://{ServerName}:{Port}/health");
            response.EnsureSuccessStatusCode();
            using var health = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (!health.RootElement.TryGetProperty("mode", out var mode) || mode.GetString() != "Pilot")
                throw new InvalidOperationException("Ответил не тестовый сервер WorkControl.");
            StatusText.Text = "Сервер доступен по HTTPS, сертификат проверен. Можно запустить CLIENT_START.cmd и ввести одноразовый код.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or JsonException or System.ComponentModel.Win32Exception or SocketException or TimeoutException or HttpRequestException or System.Security.Authentication.AuthenticationException or FormatException or KeyNotFoundException or OperationCanceledException)
        {
            StatusText.Text = $"Подготовка не завершена: {error.Message}" +
                (hostConfigured ? " Локальное имя уже подготовлено." : "") +
                (certificateAdded ? " Тестовый сертификат уже добавлен в доверие." : "");
        }
        finally { SetupButton.IsEnabled = true; RollbackButton.IsEnabled = true; }
    }

    private async void Rollback_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Закройте агент. Удалить только тестовую запись hosts и доверие к сертификату, добавленное этим установщиком? Очередь, учётные данные и база сохранятся.", "WorkControl — отмена настроек", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        SetupButton.IsEnabled = false;
        RollbackButton.IsEnabled = false;
        var hostsRemoved = false;
        try
        {
            var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
            var marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "Pilot2PC", "client-trust.json");
            if (!File.Exists(marker)) throw new InvalidOperationException("Не найдена запись этой установки; автоматический откат остановлен.");
            using var state = JsonDocument.Parse(await File.ReadAllTextAsync(marker));
            var hostsAdded = state.RootElement.GetProperty("hostsAddedBySetup").GetBoolean();
            var helper = Path.GetFullPath(Path.Combine(root, "hosts-setup", "WorkControl.HostsSetup.exe"));
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "manifest.json")));
            var entries = manifest.RootElement.GetProperty("files").EnumerateArray()
                .Where(x => x.GetProperty("path").GetString() == "hosts-setup/WorkControl.HostsSetup.exe").ToArray();
            if (entries.Length != 1 || !File.Exists(helper) || (File.GetAttributes(helper) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Помощник отмены не найден в манифесте.");
            await using (var input = File.OpenRead(helper))
                if (!Convert.ToHexString(await SHA256.HashDataAsync(input)).Equals(entries[0].GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Помощник отмены изменён; запуск остановлен.");
            if (hostsAdded)
            {
                var start = new ProcessStartInfo(helper) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
                start.ArgumentList.Add("--rollback-client");
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Запрос администратора не запущен.");
                await process.WaitForExitAsync();
                if (process.ExitCode != 0) throw new InvalidOperationException("Не удалось безопасно удалить тестовую запись hosts.");
                hostsRemoved = true;
            }

            if (File.Exists(marker))
            {
                var added = state.RootElement.GetProperty("addedBySetup").GetBoolean();
                var expectedSha = state.RootElement.GetProperty("sha256").GetString();
                var thumbprint = state.RootElement.GetProperty("thumbprint").GetString();
                var certificatePath = Path.Combine(root, "pilot-public.cer");
                var certBytes = await File.ReadAllBytesAsync(certificatePath);
                if (!Convert.ToHexString(SHA256.HashData(certBytes)).Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Сертификат не совпадает с записью установки. Доверие не изменено.");
                if (added)
                {
                    using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadWrite);
                    var matching = store.Certificates.Cast<X509Certificate2>().Where(item => item.Thumbprint == thumbprint &&
                        Convert.ToHexString(SHA256.HashData(item.RawData)).Equals(expectedSha, StringComparison.OrdinalIgnoreCase)).ToArray();
                    foreach (var certificate in matching) store.Remove(certificate);
                    store.Close();
                }
                File.Delete(marker);
            }
            StatusText.Text = "Отмена завершена. Очередь и учётные данные агента сохранены.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or JsonException or System.ComponentModel.Win32Exception or FormatException or KeyNotFoundException)
        {
            StatusText.Text = $"Отмена не завершена: {error.Message}" + (hostsRemoved ? " Запись hosts уже удалена или отсутствовала." : "");
        }
        finally { SetupButton.IsEnabled = true; RollbackButton.IsEnabled = true; }
    }
}

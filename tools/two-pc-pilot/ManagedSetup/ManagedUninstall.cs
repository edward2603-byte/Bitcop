using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;

public static class ManagedUninstall
{
    internal static async Task<int> RunAsync(string root, string executable, string taskName, string registryPath)
    {
        // The entire tree must still match the installed package before any destructive action.
        VerifyInstalledTree(root);
        using var key = Registry.LocalMachine.OpenSubKey(registryPath) ?? throw new InvalidOperationException("Системная запись установки отсутствует.");
        var sid = key.GetValue("UserSid") as string;
        if (string.IsNullOrWhiteSpace(sid) || !string.Equals(key.GetValue("ExecutablePath") as string, executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Системная запись не соответствует этой установке; удаление остановлено.");
        var query = Run("schtasks.exe", "/Query", "/TN", taskName, "/XML");
        if (query.ExitCode != 0 || !MatchesTask(query.Output, executable, sid))
            throw new InvalidOperationException("Задача автозапуска не найдена или отличается от установки; удаление остановлено.");
        var processes = Process.GetProcessesByName("WorkControl.Agent");
        try { if (processes.Length != 0) throw new InvalidOperationException("Сначала завершите открытый агент через меню трея с паролем администратора WorkControl."); }
        finally { foreach (var process in processes) process.Dispose(); }
        Console.Write("Логин администратора WorkControl: ");
        var email = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(email)) throw new InvalidOperationException("Логин не введён.");
        Console.Write("Пароль администратора WorkControl: ");
        var password = ReadPassword();
        if (!await VerifyAdminAsync(root, email, password)) throw new InvalidOperationException("Сервер не подтвердил права администратора WorkControl.");
        Console.Write("Удалить программу и её автозапуск, сохранив данные пользователя? Введите DELETE: ");
        if (!string.Equals(Console.ReadLine(), "DELETE", StringComparison.Ordinal)) throw new InvalidOperationException("Удаление отменено.");
        // Recheck immediately before deleting; an unexpected change is never treated as ours.
        VerifyInstalledTree(root);
        query = Run("schtasks.exe", "/Query", "/TN", taskName, "/XML");
        if (query.ExitCode != 0 || !MatchesTask(query.Output, executable, sid)) throw new InvalidOperationException("Задача изменилась; удаление остановлено.");
        if (Run("schtasks.exe", "/Delete", "/TN", taskName, "/F").ExitCode != 0) throw new InvalidOperationException("Windows не удалила задачу автозапуска.");
        key.Close();
        Registry.LocalMachine.DeleteSubKey(registryPath, false);

        // The current executable is inside root. A system command removes the checked tree only
        // after this process exits; the parent WorkControl directory and user profiles are untouched.
        var cleanup = CreateCleanupStartInfo(root);
        using var processCleanup = Process.Start(cleanup) ?? throw new InvalidOperationException("Задача удалена, но очистка папки не запущена; требуется проверка администратором.");
        Console.WriteLine("Автозапуск отключён. Удаление файлов начнётся после выхода этой программы; проверьте, что папка установки исчезла. Очередь, учётные данные, сертификат и hosts не изменены.");
        return 0;
    }

    public static ProcessStartInfo CreateCleanupStartInfo(string root)
    {
        if (root.IndexOfAny(['"', '%', '!', '\r', '\n']) >= 0) throw new InvalidOperationException("Некорректный путь для очистки.");
        var command = $"ping.exe -n 3 127.0.0.1 >nul & rmdir /s /q \"{root}\"";
        var cleanup = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
        cleanup.Arguments = "/d /v:off /c " + command;
        return cleanup;
    }

    private static void VerifyInstalledTree(string root)
    {
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var manifestPath = Path.Combine(root, "manifest.json");
        if (!File.Exists(manifestPath)) throw new InvalidOperationException("Манифест установки отсутствует.");
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var approved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(manifestPath) };
        foreach (var entry in doc.RootElement.GetProperty("files").EnumerateArray())
        {
            var relative = entry.GetProperty("path").GetString();
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) throw new InvalidOperationException("Некорректный путь в манифесте.");
            var file = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !approved.Add(file) || !File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Состав установки изменён; автоматическое удаление остановлено.");
            using var stream = File.OpenRead(file);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(entry.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Файл установки изменён; автоматическое удаление остановлено.");
        }
        foreach (var item in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Prepend(root))
        {
            var attributes = File.GetAttributes(item);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || ((attributes & FileAttributes.Directory) == 0 && !approved.Contains(Path.GetFullPath(item))))
                throw new InvalidOperationException("В установке найдены дополнительные файлы или ссылки; удаление остановлено.");
        }
    }

    public static bool MatchesTask(string xml, string executable, string sid)
    {
        try
        {
            var doc = XDocument.Parse(xml); XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            var actions = doc.Root?.Element(ns + "Actions")?.Elements().ToArray();
            var principal = doc.Root?.Element(ns + "Principals")?.Elements(ns + "Principal").SingleOrDefault();
            return actions is { Length: 1 } && actions[0].Name == ns + "Exec" &&
                string.Equals((string?)actions[0].Element(ns + "Command"), executable, StringComparison.OrdinalIgnoreCase) &&
                string.Equals((string?)actions[0].Element(ns + "Arguments"), "--real-pilot", StringComparison.Ordinal) &&
                string.Equals((string?)principal?.Element(ns + "UserId"), sid, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or InvalidOperationException) { return false; }
    }

    private static async Task<bool> VerifyAdminAsync(string root, string email, string password)
    {
        var expected = SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(root, "pilot-public.cer")));
        using var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false };
        handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) => certificate is not null &&
            (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) == 0 &&
            DateTime.UtcNow >= certificate.NotBefore.ToUniversalTime() && DateTime.UtcNow <= certificate.NotAfter.ToUniversalTime() &&
            CryptographicOperations.FixedTimeEquals(SHA256.HashData(certificate.RawData), expected);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://workcontrol-pilot.test:27520"), Timeout = TimeSpan.FromSeconds(15) };
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new { email, password }) };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        using var response = await client.SendAsync(request);
        if (!response.IsSuccessStatusCode) return false;
        var user = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        return user.GetProperty("roles").EnumerateArray().Any(role => role.GetString() == "ADMIN");
    }

    private static string ReadPassword()
    {
        var value = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return value.ToString(); }
            if (key.Key == ConsoleKey.Backspace) { if (value.Length > 0) value.Length--; }
            else if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
        }
    }

    private static (int ExitCode, string Output) Run(string name, params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, name)) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить средство Windows: " + name);
        var output = process.StandardOutput.ReadToEnd(); var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + errors);
    }
}

using System.Text.Json;

namespace WorkControl.Agent;

public sealed record AgentSettings(string ApiUrl, string AgentId, Guid? DeviceId = null, Guid? KeyId = null)
{
    private static string SettingsPath => Path.Combine(AgentProfile.DataDirectory, "agent-settings.json");

    public static AgentSettings Load() => ProfileRegistration.Read(AgentProfile.DataDirectory, LoadWithoutRecovery);

    internal static AgentSettings LoadWithoutRecovery()
    {
        var configuredUrl = Environment.GetEnvironmentVariable("WORKCONTROL_API_URL");
        if (File.Exists(SettingsPath))
        {
            var saved = JsonSerializer.Deserialize<AgentSettings>(File.ReadAllText(SettingsPath));
            if (saved is not null) return string.IsNullOrWhiteSpace(configuredUrl) ? saved : saved with { ApiUrl = configuredUrl };
        }
        return new AgentSettings(configuredUrl ?? "http://localhost:5080", string.Empty);
    }

    public void Save()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(this, new JsonSerializerOptions { WriteIndented = true });
        ProfileRegistration.Execute(AgentProfile.DataDirectory, () => AtomicProfileFile.Write(SettingsPath, json));
    }

    public static void EnsureApiUrl(string apiUrl)
    {
        if (AgentProfile.IsRealPilot && (!Uri.TryCreate(apiUrl, UriKind.Absolute, out var pilotUri) ||
            pilotUri.Scheme != Uri.UriSchemeHttps || pilotUri.Host != "workcontrol-pilot.test" || pilotUri.Port != 27520))
            throw new InvalidOperationException("Реальный тест разрешён только для https://workcontrol-pilot.test:27520.");
        if (!Uri.TryCreate(apiUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && (uri.Scheme != Uri.UriSchemeHttp || !uri.IsLoopback)))
        {
            throw new InvalidOperationException(
                "Разрешён локальный HTTP (localhost/127.0.0.1) или доверенный HTTPS-адрес пилота. Проверка TLS не отключается.");
        }
    }
}

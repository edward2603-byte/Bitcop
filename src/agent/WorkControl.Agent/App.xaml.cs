using System.Windows;

namespace WorkControl.Agent;

public partial class App : Application
{
    private Mutex? _instance;
    private bool _ownsInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        var mode = AgentProfile.IsRealPilot ? "real" : AgentProfile.IsSyntheticPilot ? "synthetic" : "local";
        _instance = new Mutex(true, $"Local\\WorkControl-Agent-{sid}-{mode}", out _ownsInstance);
        if (!_ownsInstance) { Shutdown(); return; }
        try { ProfileRegistration.Recover(AgentProfile.DataDirectory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.Text.Json.JsonException)
        {
            MessageBox.Show("Не удалось восстановить регистрацию клиента. Данные не удалены; обратитесь к администратору WorkControl.", "WorkControl", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }
    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsInstance) _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }
}

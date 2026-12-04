using Microsoft.Win32;
using System.Security.Principal;

namespace WorkControl.Agent;

// Machine configuration must be written only by a trusted elevated installer.
// This class alone does not install or protect the executable or the task.
internal static class ManagedStartup
{
    private const string MachineKey = @"Software\WorkControl\ManagedClient";
    private const string ConsentKey = @"Software\WorkControl\ManagedClient";

    internal static bool IsConfiguredForCurrentUser()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(MachineKey);
            var configuredPath = key?.GetValue("ExecutablePath") as string;
            var configuredSid = key?.GetValue("UserSid") as string;
            var executable = Environment.ProcessPath;
            var currentSid = WindowsIdentity.GetCurrent().User?.Value;
            return executable is not null && configuredPath is not null && currentSid is not null &&
                string.Equals(Path.GetFullPath(executable), Path.GetFullPath(configuredPath), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(currentSid, configuredSid, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool HasConsent()
    {
        try { using var key = Registry.CurrentUser.OpenSubKey(ConsentKey); return key?.GetValue("RealPilotConsent") is int value && value == 1; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return false; }
    }

    internal static void RecordConsent()
    {
        using var key = Registry.CurrentUser.CreateSubKey(ConsentKey, true) ?? throw new InvalidOperationException("Не удалось сохранить согласие пользователя.");
        key.SetValue("RealPilotConsent", 1, RegistryValueKind.DWord);
    }
}

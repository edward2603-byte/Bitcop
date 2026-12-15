using System.Diagnostics;
using WorkControl.PilotClientSetup;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class InstallerPathRiskTests
{
    [Fact]
    public void Directory_creation_through_junction_can_leave_the_intended_installation_tree()
    {
        var root = Path.Combine(Path.GetTempPath(), "workcontrol-path-risk-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, "install");
        var outside = Path.Combine(root, "outside");
        var junction = Path.Combine(install, "junction");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(outside);
        try
        {
            using var command = Process.Start(new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "/c", "mklink", "/J", junction, outside }
            }) ?? throw new InvalidOperationException("Не удалось запустить создание тестовой ссылки.");
            command.WaitForExit();
            Assert.Equal(0, command.ExitCode);
            Directory.CreateDirectory(Path.Combine(junction, "created"));
            Assert.True(Directory.Exists(Path.Combine(outside, "created")));
            Assert.Throws<InvalidOperationException>(() => InstallPathGuard.EnsureDirectory(Path.Combine(junction, "guarded")));
            Assert.False(Directory.Exists(Path.Combine(outside, "guarded")));
            var safe = Path.Combine(install, "ordinary", "nested");
            InstallPathGuard.EnsureDirectory(safe);
            Assert.True(Directory.Exists(safe));
            var file = Path.Combine(install, "not-a-directory");
            File.WriteAllText(file, "synthetic");
            Assert.Throws<InvalidOperationException>(() => InstallPathGuard.EnsureDirectory(Path.Combine(file, "nested")));
        }
        finally
        {
            if (Directory.Exists(junction)) Directory.Delete(junction);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}

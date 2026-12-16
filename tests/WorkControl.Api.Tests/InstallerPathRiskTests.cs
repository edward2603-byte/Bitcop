using System.Diagnostics;
using System.Security.Cryptography;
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
            var parent = Path.GetDirectoryName(safe)!;
            var renamed = parent + "-renamed";
            using (InstallPathGuard.AcquireDirectory(safe))
                Assert.ThrowsAny<IOException>(() => Directory.Move(parent, renamed));
            Directory.Move(parent, renamed);
            Directory.Move(renamed, parent);
            var file = Path.Combine(install, "not-a-directory");
            File.WriteAllText(file, "synthetic");
            Assert.Throws<InvalidOperationException>(() => InstallPathGuard.EnsureDirectory(Path.Combine(file, "nested")));
            var expectedHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            Assert.Throws<InvalidOperationException>(() => InstallPathGuard.AcquireVerifiedFile(file, new string('0', 64)));
            using (InstallPathGuard.AcquireVerifiedFile(file, expectedHash))
            {
                Assert.ThrowsAny<IOException>(() => File.WriteAllText(file, "changed"));
                Assert.ThrowsAny<IOException>(() => File.Move(file, file + "-renamed"));
            }
            File.WriteAllText(file, "after release");
            var executable = Path.Combine(install, "launch-test.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), executable);
            var executableHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable)));
            using (InstallPathGuard.AcquireVerifiedFile(executable, executableHash))
            using (var launch = Process.Start(new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "/c", "exit", "0" }
            })!)
            {
                Assert.True(launch.WaitForExit(10000));
                Assert.Equal(0, launch.ExitCode);
            }
        }
        finally
        {
            if (Directory.Exists(junction)) Directory.Delete(junction);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}

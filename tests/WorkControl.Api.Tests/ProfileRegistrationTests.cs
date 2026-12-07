using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics;
using WorkControl.Agent;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class ProfileRegistrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interrupted_registration_recovers_both_files_without_overwriting_unexpected_data(bool changedExternally)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-registration-{Guid.NewGuid():N}");
        var settings = Path.Combine(directory, "agent-settings.json");
        var secret = Path.Combine(directory, "agent-credential.bin");
        var journal = Path.Combine(directory, "agent-registration.pending");
        var expectedSettings = Encoding.UTF8.GetBytes("synthetic-settings");
        var plainSecret = Encoding.UTF8.GetBytes("synthetic-secret-not-for-production");
        var expectedSecret = ProtectedData.Protect(plainSecret, null, DataProtectionScope.CurrentUser);
        try
        {
            Directory.CreateDirectory(settings); // Block publishing the second file after the first succeeds.
            File.WriteAllBytes(secret, expectedSecret);
            File.WriteAllBytes(journal, JsonSerializer.SerializeToUtf8Bytes(new {
                Settings = expectedSettings, ProtectedSecret = expectedSecret,
                PreviousSettings = (string?)null, PreviousSecret = (string?)null
            }));
            var failure = Record.Exception(() => ProfileRegistration.Recover(directory));
            Assert.True(failure is IOException or UnauthorizedAccessException, $"Unexpected result: {failure}");
            Assert.True(File.Exists(journal)); Assert.Equal(expectedSecret, File.ReadAllBytes(secret));
            Assert.DoesNotContain("synthetic-secret-not-for-production", File.ReadAllText(journal));
            Directory.Delete(settings);
            if (changedExternally)
            {
                AtomicProfileFile.Write(secret, Encoding.UTF8.GetBytes("other-data"));
                Assert.Throws<InvalidDataException>(() => ProfileRegistration.Recover(directory));
                Assert.True(File.Exists(journal)); Assert.Equal("other-data", File.ReadAllText(secret));
                Assert.False(File.Exists(settings));
            }
            else
            {
                ProfileRegistration.Recover(directory);
                Assert.Equal(expectedSettings, File.ReadAllBytes(settings)); Assert.Equal(expectedSecret, File.ReadAllBytes(secret));
                Assert.Equal(plainSecret, ProtectedData.Unprotect(File.ReadAllBytes(secret), null, DataProtectionScope.CurrentUser));
                Assert.False(File.Exists(journal));
                ProfileRegistration.Recover(directory); // A second recovery is harmless.
            }
        }
        finally
        {
            if (Directory.Exists(settings)) Directory.Delete(settings);
            foreach (var file in new[] { settings, secret, journal }) if (File.Exists(file)) File.Delete(file);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task Reading_profile_pair_is_not_interleaved_with_registration_write()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-registration-{Guid.NewGuid():N}");
        var settings = Path.Combine(directory, "agent-settings.json"); var secret = Path.Combine(directory, "agent-credential.bin");
        using var firstRead = new ManualResetEventSlim(); using var finishRead = new ManualResetEventSlim();
        try
        {
            ProfileRegistration.Commit(directory, [1], [2], allowOverwrite: false);
            var read = Task.Run(() => ProfileRegistration.Read(directory, () => {
                var first = File.ReadAllBytes(settings); firstRead.Set();
                if (!finishRead.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                return (first, File.ReadAllBytes(secret));
            }));
            Assert.True(firstRead.Wait(TimeSpan.FromSeconds(15)));
            var writing = Task.Run(() => ProfileRegistration.Commit(directory, [3], [4], allowOverwrite: true));
            try { Assert.NotSame(writing, await Task.WhenAny(writing, Task.Delay(200))); }
            finally { finishRead.Set(); }
            var pair = await read; await writing;
            Assert.Equal(new byte[] { 1 }, pair.Item1); Assert.Equal(new byte[] { 2 }, pair.Item2);
            Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(settings)); Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(secret));
        }
        finally
        {
            finishRead.Set();
            foreach (var file in new[] { settings, secret }) if (File.Exists(file)) File.Delete(file);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task Recovery_continues_when_another_process_dies_holding_profile_mutex()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-registration-{Guid.NewGuid():N}");
        var settings = Path.Combine(directory, "agent-settings.json"); var secret = Path.Combine(directory, "agent-credential.bin");
        var journal = Path.Combine(directory, "agent-registration.pending"); var ready = Path.Combine(directory, "ready.flag");
        Directory.CreateDirectory(directory);
        var canonical = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        var name = "Global\\WorkControl-Registration-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        using var keeper = new Mutex(false, name); // Keep the abandoned kernel object alive after the child exits.
        var expectedSettings = new byte[] { 1, 2 }; var expectedSecret = new byte[] { 3, 4 };
        File.WriteAllBytes(secret, expectedSecret);
        File.WriteAllBytes(journal, JsonSerializer.SerializeToUtf8Bytes(new {
            Settings = expectedSettings, ProtectedSecret = expectedSecret,
            PreviousSettings = (string?)null, PreviousSecret = (string?)null
        }));
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var script = "$m = [Threading.Mutex]::new($false, " + Quote(name) + "); " +
            "if (-not $m.WaitOne(15000)) { exit 3 }; [IO.File]::WriteAllText(" + Quote(ready) + ", 'ready'); Start-Sleep -Seconds 120";
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive"); start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить тестовый процесс.");
        try
        {
            var timeout = Stopwatch.StartNew();
            while (!File.Exists(ready) && !child.HasExited && timeout.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(50);
            Assert.True(File.Exists(ready), "Тестовый процесс не захватил блокировку.");
            child.Kill(); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            ProfileRegistration.Recover(directory);
            Assert.Equal(expectedSettings, File.ReadAllBytes(settings)); Assert.Equal(expectedSecret, File.ReadAllBytes(secret));
            Assert.False(File.Exists(journal));
        }
        finally
        {
            if (!child.HasExited) { child.Kill(); child.WaitForExit(5000); }
            foreach (var file in new[] { ready, settings, secret, journal }) if (File.Exists(file)) File.Delete(file);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task Another_process_holding_profile_mutex_blocks_write_without_changing_files()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-registration-{Guid.NewGuid():N}");
        var ready = Path.Combine(directory, "ready.flag"); var release = Path.Combine(directory, "release.flag");
        var settings = Path.Combine(directory, "agent-settings.json"); var secret = Path.Combine(directory, "agent-credential.bin");
        Directory.CreateDirectory(directory);
        var canonical = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        var name = "Global\\WorkControl-Registration-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var script = "$m = [Threading.Mutex]::new($false, " + Quote(name) + "); " +
            "try { if (-not $m.WaitOne(15000)) { exit 3 }; [IO.File]::WriteAllText(" + Quote(ready) + ", 'ready'); " +
            "while (-not [IO.File]::Exists(" + Quote(release) + ")) { Start-Sleep -Milliseconds 50 }; $m.ReleaseMutex() } finally { $m.Dispose() }";
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive"); start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить тестовый процесс.");
        try
        {
            var timeout = Stopwatch.StartNew();
            while (!File.Exists(ready) && !child.HasExited && timeout.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(50);
            Assert.True(File.Exists(ready), "Тестовый процесс не захватил блокировку.");
            Assert.Throws<IOException>(() => ProfileRegistration.Commit(directory, [1], [2], allowOverwrite: false));
            Assert.False(File.Exists(settings)); Assert.False(File.Exists(secret));
            Assert.False(File.Exists(Path.Combine(directory, "agent-registration.pending")));
            File.WriteAllText(release, "release");
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0, child.ExitCode);
            ProfileRegistration.Commit(directory, [1], [2], allowOverwrite: false);
            Assert.True(File.Exists(settings)); Assert.True(File.Exists(secret));
        }
        finally
        {
            if (!child.HasExited) { File.WriteAllText(release, "release"); if (!child.WaitForExit(5000)) child.Kill(); }
            foreach (var file in new[] { ready, release, settings, secret }) if (File.Exists(file)) File.Delete(file);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public void Invalid_registration_does_not_create_journal_or_profile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-registration-{Guid.NewGuid():N}");
        Assert.Throws<InvalidDataException>(() => ProfileRegistration.Commit(directory, [], [1], allowOverwrite: false));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void Fresh_registration_writes_both_files_and_removes_journal()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-registration-{Guid.NewGuid():N}");
        var settings = Path.Combine(directory, "agent-settings.json");
        var secret = Path.Combine(directory, "agent-credential.bin");
        try
        {
            ProfileRegistration.Commit(directory, [1, 2], [3, 4], allowOverwrite: false);
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(settings));
            Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(secret));
            Assert.False(File.Exists(Path.Combine(directory, "agent-registration.pending")));
        }
        finally
        {
            foreach (var file in new[] { settings, secret }) if (File.Exists(file)) File.Delete(file);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task Concurrent_recovery_of_interrupted_replacement_is_idempotent()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-registration-{Guid.NewGuid():N}");
        var settings = Path.Combine(directory, "agent-settings.json");
        var secret = Path.Combine(directory, "agent-credential.bin");
        var journal = Path.Combine(directory, "agent-registration.pending");
        var oldSettings = Encoding.UTF8.GetBytes("old-synthetic-settings");
        var oldSecret = ProtectedData.Protect(Encoding.UTF8.GetBytes("old-synthetic-secret"), null, DataProtectionScope.CurrentUser);
        var newSettings = Encoding.UTF8.GetBytes("new-synthetic-settings");
        var newSecret = ProtectedData.Protect(Encoding.UTF8.GetBytes("new-synthetic-secret"), null, DataProtectionScope.CurrentUser);
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(settings, oldSettings); File.WriteAllBytes(secret, oldSecret);
            File.WriteAllBytes(journal, JsonSerializer.SerializeToUtf8Bytes(new {
                Settings = newSettings, ProtectedSecret = newSecret,
                PreviousSettings = Convert.ToHexString(SHA256.HashData(oldSettings)),
                PreviousSecret = Convert.ToHexString(SHA256.HashData(oldSecret))
            }));
            File.WriteAllBytes(secret, newSecret); // Simulated interruption after publishing the secret.
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => ProfileRegistration.Recover(directory))));
            Assert.Equal(newSettings, File.ReadAllBytes(settings)); Assert.Equal(newSecret, File.ReadAllBytes(secret));
            Assert.False(File.Exists(journal));
        }
        finally
        {
            foreach (var file in new[] { settings, secret, journal }) if (File.Exists(file)) File.Delete(file);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public void Existing_profile_is_not_replaced_in_create_only_mode()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-registration-{Guid.NewGuid():N}");
        var settings = Path.Combine(directory, "agent-settings.json");
        try
        {
            Directory.CreateDirectory(directory); File.WriteAllText(settings, "original");
            Assert.Throws<IOException>(() => ProfileRegistration.Commit(directory, [1], [2], allowOverwrite: false));
            Assert.Equal("original", File.ReadAllText(settings));
            Assert.False(File.Exists(Path.Combine(directory, "agent-registration.pending")));
        }
        finally { if (File.Exists(settings)) File.Delete(settings); if (Directory.Exists(directory)) Directory.Delete(directory); }
    }
}

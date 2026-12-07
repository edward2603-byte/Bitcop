using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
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

using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace WorkControl.Agent;

/// <summary>Recover an interrupted local settings/DPAPI-secret update before reading either file.</summary>
public static class ProfileRegistration
{
    private const string JournalName = "agent-registration.pending";
    private static readonly object Gate = new();
    private sealed record Journal(byte[] Settings, byte[] ProtectedSecret, string? PreviousSettings, string? PreviousSecret);

    public static void Commit(string directory, byte[] settings, byte[] protectedSecret, bool allowOverwrite)
    {
        if (settings is null || settings.Length is 0 or > 1048576 || protectedSecret is null || protectedSecret.Length is 0 or > 1048576)
            throw new InvalidDataException("Некорректные данные регистрации клиента.");
        lock (Gate)
        {
            RecoverCore(directory);
            Directory.CreateDirectory(directory);
            var settingsPath = Path.Combine(directory, "agent-settings.json");
            var secretPath = Path.Combine(directory, "agent-credential.bin");
            var previousSettings = HashFile(settingsPath);
            var previousSecret = HashFile(secretPath);
            if (!allowOverwrite && (previousSettings is not null || previousSecret is not null))
                throw new IOException("Обнаружены существующие учётные данные. Они не изменены.");
            var journal = new Journal(settings, protectedSecret, previousSettings, previousSecret);
            AtomicProfileFile.Write(Path.Combine(directory, JournalName), JsonSerializer.SerializeToUtf8Bytes(journal), overwrite: false);
            RecoverCore(directory);
        }
    }

    public static void Recover(string directory) { lock (Gate) RecoverCore(directory); }

    private static void RecoverCore(string directory)
    {
        var path = Path.Combine(directory, JournalName);
        Journal? journal;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 3 * 1024 * 1024) throw new InvalidDataException("Слишком большой журнал регистрации клиента.");
            journal = JsonSerializer.Deserialize<Journal>(stream);
        }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if (journal is null) throw new InvalidDataException("Повреждён журнал регистрации клиента.");
        if (journal.Settings is null || journal.Settings.Length is 0 or > 1048576 || journal.ProtectedSecret is null || journal.ProtectedSecret.Length is 0 or > 1048576)
            throw new InvalidDataException("Повреждён журнал регистрации клиента.");
        var settings = Path.Combine(directory, "agent-settings.json");
        var secret = Path.Combine(directory, "agent-credential.bin");
        var currentSettings = HashFile(settings); var currentSecret = HashFile(secret);
        var targetSettings = Hash(journal.Settings); var targetSecret = Hash(journal.ProtectedSecret);
        if ((currentSettings != journal.PreviousSettings && currentSettings != targetSettings) ||
            (currentSecret != journal.PreviousSecret && currentSecret != targetSecret))
            throw new InvalidDataException("Файлы регистрации изменены отдельно; автоматическое восстановление остановлено.");
        if (currentSecret != targetSecret) AtomicProfileFile.Write(secret, journal.ProtectedSecret);
        if (currentSettings != targetSettings) AtomicProfileFile.Write(settings, journal.Settings);
        File.Delete(path);
    }

    private static string? HashFile(string path)
    {
        try { return Hash(File.ReadAllBytes(path)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
}

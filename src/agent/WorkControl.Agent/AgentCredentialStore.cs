using System.Security.Cryptography;
using System.Text;

namespace WorkControl.Agent;

public sealed class AgentCredentialStore
{
    private static string SecretPath => Path.Combine(AgentProfile.DataDirectory, "agent-credential.bin");

    public void Save(string secret)
    {
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser);
        ProfileRegistration.Execute(AgentProfile.DataDirectory, () => AtomicProfileFile.Write(SecretPath, encrypted));
    }

    public string? Load() => ProfileRegistration.Read(AgentProfile.DataDirectory, LoadWithoutRecovery);

    internal string? LoadWithoutRecovery()
    {
        if (!File.Exists(SecretPath)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(SecretPath), null, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void Delete()
    {
        ProfileRegistration.Execute(AgentProfile.DataDirectory, () => { if (File.Exists(SecretPath)) File.Delete(SecretPath); });
    }
}

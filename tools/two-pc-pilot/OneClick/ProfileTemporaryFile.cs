namespace WorkControl.OneClick;

internal static class ProfileTemporaryFile
{
    internal static bool IsOwned(string name)
    {
        foreach (var prefix in new[] { ".agent-settings.json.", ".agent-credential.bin.", ".agent-registration.pending." })
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                var id = name.Substring(prefix.Length, name.Length - prefix.Length - 4);
                return id.Length == 32 && Guid.TryParseExact(id, "N", out _);
            }
        return false;
    }
}

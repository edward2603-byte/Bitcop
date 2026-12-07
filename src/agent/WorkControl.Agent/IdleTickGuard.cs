using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace WorkControl.Agent;

/// <summary>Keep profile/storage failures from terminating the interactive agent.</summary>
public static class IdleTickGuard
{
    public static void Run(Action tick, Action reportFailure)
    {
        try { tick(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or
            CryptographicException or JsonException or SqliteException)
        {
            reportFailure();
        }
    }
}

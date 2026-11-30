using Microsoft.Data.Sqlite;

namespace WorkControl.Api.Infrastructure;

public static class SyntheticPilotDatabase
{
    public static string ExpectedPath => Path.GetFullPath(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WorkControl", "Pilot2PC", "data", "pilot.db"));

    public static void EnsureIsolated(string provider, string connectionString)
    {
        if (!string.Equals(provider, "Sqlite", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Синтетический пилот требует отдельную базу SQLite.");
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.DataSource) || !Path.IsPathFullyQualified(builder.DataSource) ||
            !string.Equals(Path.GetFullPath(builder.DataSource), ExpectedPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Синтетический пилот требует отдельную базу Pilot2PC/data/pilot.db в профиле пользователя.");
    }
}

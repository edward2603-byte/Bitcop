using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WorkControl.Api.Infrastructure;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class SyntheticPilotTests
{
    [Fact]
    public void Synthetic_pilot_requires_its_own_absolute_database()
    {
        var isolated = new SqliteConnectionStringBuilder { DataSource = SyntheticPilotDatabase.ExpectedPath }.ToString();
        SyntheticPilotDatabase.EnsureIsolated("Sqlite", isolated);
        Assert.Throws<InvalidOperationException>(() => SyntheticPilotDatabase.EnsureIsolated("Sqlite", "Data Source=workcontrol.db"));
        Assert.Throws<InvalidOperationException>(() => SyntheticPilotDatabase.EnsureIsolated("Postgres", isolated));
        Assert.Throws<InvalidOperationException>(() => SyntheticPilotDatabase.EnsureIsolated("Sqlite", "Data Source=:memory:"));
    }

    [Fact]
    public async Task Seed_is_idempotent_and_uses_only_synthetic_employee()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite(connection).Options;
        await using var db = new WorkControlDbContext(options);
        await db.Database.MigrateAsync();
        await DemoData.SeedSyntheticPilotAsync(db);
        await DemoData.SeedSyntheticPilotAsync(db);
        Assert.Equal("Вымышленный тестовый сотрудник", (await db.Employees.SingleAsync()).DisplayName);
        Assert.Equal(1, await db.Organizations.CountAsync());
        Assert.Equal(1, await db.WorkGroups.CountAsync());
    }
}

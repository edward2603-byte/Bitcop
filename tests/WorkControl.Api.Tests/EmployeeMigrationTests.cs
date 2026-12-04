using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Data.Sqlite;
using WorkControl.Api.Infrastructure;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class EmployeeMigrationTests
{
    [Fact]
    public async Task Upgrade_preserves_legacy_employee_device_and_events()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-employee-migration-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite($"Data Source={path}").Options;
            await using var db = new WorkControlDbContext(options);
            await db.GetService<IMigrator>().MigrateAsync("20261124125922_RestoreLegacyAgentEvents");
            var org = Guid.NewGuid(); var group = Guid.NewGuid(); var employee = Guid.NewGuid(); var device = Guid.NewGuid(); var eventId = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO Organizations (Id, Name) VALUES ({org}, {"Тест"})");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO WorkGroups (Id, OrganizationId, Name) VALUES ({group}, {org}, {"Старая группа"})");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO Employees (Id, WorkGroupId, DisplayName, IsArchived) VALUES ({employee}, {group}, {"Старое ФИО"}, {false})");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO Devices (Id, EmployeeId, AgentId, ComputerName, Status) VALUES ({device}, {employee}, {"old-agent"}, {"OLD-PC"}, {"Active"})");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO AgentEvents (Id, DeviceId, EventId, EventType, OccurredAtUtc, ReceivedAtUtc) VALUES ({Guid.NewGuid()}, {device}, {eventId}, {"agent.start"}, {DateTimeOffset.UtcNow}, {DateTimeOffset.UtcNow})");
            await db.Database.MigrateAsync();
            Assert.False(db.Database.HasPendingModelChanges());
            var existing = await db.Employees.SingleAsync(x => x.Id == employee);
            Assert.Equal("Старое ФИО", existing.DisplayName);
            Assert.Null(existing.LastName); Assert.Null(existing.FirstName); Assert.Null(existing.MiddleName);
            Assert.True(await db.Devices.AnyAsync(x => x.Id == device && x.EmployeeId == employee));
            Assert.True(await db.AgentEvents.AnyAsync(x => x.EventId == eventId && x.DeviceId == device));
            Assert.Null((await db.WorkGroups.SingleAsync(x => x.Id == group)).DepartmentId);
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }
}

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WorkControl.Api.Contracts;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using WorkControl.Api.Modules.Telemetry;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class TelemetryReceiptTests
{
    [Theory]
    [InlineData("device")]
    [InlineData("payload")]
    [InlineData("type")]
    [InlineData("time")]
    [InlineData("offset")]
    public async Task Reused_id_with_different_original_data_is_not_acknowledged(string difference)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateContext(connection);
        await db.Database.EnsureCreatedAsync();
        var first = NewDevice(); var second = NewDevice();
        db.Devices.AddRange(first, second); await db.SaveChangesAsync();
        var request = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow.AddMinutes(-1), "{\"state\":\"active\"}");
        var service = new TelemetryService(db);
        await service.AcceptAsync(first.Id, first.Credentials.Single().Id, request, default);
        var changed = difference switch
        {
            "payload" => request with { PayloadJson = "{\"state\":\"idle\"}" },
            "type" => request with { EventType = "agent.start" },
            "time" => request with { OccurredAtUtc = request.OccurredAtUtc.AddTicks(1) },
            "offset" => request with { OccurredAtUtc = request.OccurredAtUtc.ToOffset(TimeSpan.FromHours(5)) },
            _ => request
        };
        var selected = difference == "device" ? second : first;
        await Assert.ThrowsAsync<ArgumentException>(() => service.AcceptAsync(selected.Id, selected.Credentials.Single().Id, changed, default));
        var saved = Assert.Single(await db.AgentEvents.AsNoTracking().ToListAsync());
        Assert.Equal(first.Id, saved.DeviceId);
        Assert.Equal(request.PayloadJson, saved.PayloadJson);
        Assert.True(request.OccurredAtUtc.EqualsExact(saved.OccurredAtUtc));
    }

    [Fact]
    public async Task Lost_ack_replay_returns_the_original_persisted_receipt()
    {
        using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        await using var db = CreateContext(connection); await db.Database.EnsureCreatedAsync();
        var device = NewDevice(); db.Devices.Add(device); await db.SaveChangesAsync();
        var request = new AgentEventRequest(Guid.NewGuid(), "agent.start", DateTimeOffset.UtcNow.AddMinutes(-1), null);
        var first = await new TelemetryService(db).AcceptAsync(device.Id, device.Credentials.Single().Id, request, default);
        // A fresh context models a retry after the first HTTP response was lost.
        await using var retryDb = CreateContext(connection);
        var replay = await new TelemetryService(retryDb).AcceptAsync(device.Id, device.Credentials.Single().Id, request, default);
        Assert.True(replay.Duplicate);
        Assert.Equal(first.ReceivedAtUtc, replay.ReceivedAtUtc);
        Assert.Equal(1, await retryDb.AgentEvents.CountAsync());
    }

    [Fact]
    public async Task Revoked_device_does_not_receive_a_duplicate_ack()
    {
        using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        await using var db = CreateContext(connection); await db.Database.EnsureCreatedAsync();
        var device = NewDevice(); db.Devices.Add(device); await db.SaveChangesAsync();
        var request = new AgentEventRequest(Guid.NewGuid(), "agent.start", DateTimeOffset.UtcNow.AddMinutes(-1), null);
        var service = new TelemetryService(db);
        await service.AcceptAsync(device.Id, device.Credentials.Single().Id, request, default);
        device.Status = DeviceStatuses.Revoked; await db.SaveChangesAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.AcceptAsync(device.Id, device.Credentials.Single().Id, request, default));
    }

    private static WorkControlDbContext CreateContext(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite(connection).Options);
    private static Device NewDevice()
    {
        var device = new Device { Id = Guid.NewGuid(), AgentId = Guid.NewGuid().ToString("N"), ComputerName = "SYNTHETIC", Status = DeviceStatuses.Active };
        device.Credentials.Add(new AgentCredential { Id = Guid.NewGuid(), KeyId = Guid.NewGuid(), DeviceId = device.Id, SecretHash = [1], ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1) });
        return device;
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using WorkControl.Api.Contracts;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using WorkControl.Api.Modules.Telemetry;
using WorkControl.Api.Security;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class TelemetryConcurrencyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_event_ids_ack_only_one_exact_persisted_value(bool conflict)
    {
        await WithDatabase(async (path, deviceId) =>
        {
            var request = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow, "{\"state\":\"active\"}");
            async Task<AgentEventResponse?> Accept(AgentEventRequest value)
            {
                await using var db = Context(path);
                try { return await new TelemetryService(db).AcceptAsync(deviceId, value, default); }
                catch (ArgumentException) when (conflict) { return null; }
            }
            var second = conflict ? request with { PayloadJson = "{\"state\":\"idle\"}" } : request;
            var receipts = await Task.WhenAll(Task.Run(() => Accept(request)), Task.Run(() => Accept(second)));
            await using var verify = Context(path);
            var saved = Assert.Single(await verify.AgentEvents.ToListAsync());
            Assert.Equal(request.EventId, saved.EventId);
            if (conflict) Assert.Single(receipts, x => x is not null);
            else { Assert.All(receipts, x => Assert.NotNull(x)); Assert.Single(receipts, x => x!.Duplicate); }
            foreach (var receipt in receipts.Where(x => x is not null))
                Assert.Equal(saved.ReceivedAtUtc, receipt!.ReceivedAtUtc);
            Assert.Equal(receipts[0] is not null ? request.PayloadJson : second.PayloadJson, saved.PayloadJson);
        });
    }

    [Fact]
    public async Task Revocation_and_inflight_event_serialize_without_post_revoke_acceptance()
    {
        await WithDatabase(async (path, deviceId) =>
        {
            var request = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow, "{\"state\":\"active\"}");
            var accepted = false;
            await Task.WhenAll(Task.Run(async () =>
            {
                await using var db = Context(path);
                try { await new TelemetryService(db).AcceptAsync(deviceId, request, default); accepted = true; }
                catch (KeyNotFoundException) { }
            }), Task.Run(async () =>
            {
                await using var db = Context(path);
                Assert.True(await new AgentSecurityService(db, new ConfigurationBuilder().Build(), new AuditService(db))
                    .RevokeAsync(deviceId, Guid.NewGuid(), default));
            }));
            await using var verify = Context(path);
            Assert.Equal(DeviceStatuses.Revoked, (await verify.Devices.SingleAsync()).Status);
            Assert.Equal(accepted ? 1 : 0, await verify.AgentEvents.CountAsync());
            await Assert.ThrowsAsync<KeyNotFoundException>(() => new TelemetryService(verify).AcceptAsync(deviceId, request, default));
        });
    }

    private static WorkControlDbContext Context(string path) => new(new DbContextOptionsBuilder<WorkControlDbContext>()
        .UseSqlite($"Data Source={path};Pooling=False").Options);

    private static async Task WithDatabase(Func<string, Guid, Task> test)
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-telemetry-concurrency-{Guid.NewGuid():N}.db");
        try
        {
            var deviceId = Guid.NewGuid();
            await using (var setup = Context(path))
            {
                await setup.Database.EnsureCreatedAsync();
                setup.Devices.Add(new Device { Id = deviceId, AgentId = "synthetic", ComputerName = "SYNTHETIC", Status = DeviceStatuses.Active });
                await setup.SaveChangesAsync();
            }
            await test(path, deviceId);
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}

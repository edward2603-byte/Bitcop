using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
                try { return await new TelemetryService(db).AcceptAsync(deviceId, deviceId, value, default); }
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
                try { await new TelemetryService(db).AcceptAsync(deviceId, deviceId, request, default); accepted = true; }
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
            await Assert.ThrowsAsync<KeyNotFoundException>(() => new TelemetryService(verify).AcceptAsync(deviceId, deviceId, request, default));
        });
    }

    [Theory]
    [InlineData("rotated")]
    [InlineData("expired")]
    [InlineData("foreign")]
    public async Task Authenticated_earlier_but_now_invalid_credential_cannot_receive_ack(string reason)
    {
        await WithDatabase(async (path, deviceId) =>
        {
            var request = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow, "{\"state\":\"active\"}");
            await using (var update = Context(path))
            {
                var credential = await update.AgentCredentials.SingleAsync();
                if (reason == "rotated") credential.RevokedAtUtc = DateTimeOffset.UtcNow;
                if (reason == "expired") credential.ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
                await update.SaveChangesAsync();
            }
            await using var send = Context(path);
            await Assert.ThrowsAsync<KeyNotFoundException>(() => new TelemetryService(send)
                .AcceptAsync(deviceId, reason == "foreign" ? Guid.NewGuid() : deviceId, request, default));
            Assert.Empty(await send.AgentEvents.ToListAsync());
            Assert.Null((await send.Devices.AsNoTracking().SingleAsync()).LastSeenAtUtc);
        });
    }

    [Fact]
    public async Task Concurrent_rotation_and_accept_are_serialized_on_device()
    {
        await WithDatabase(async (path, deviceId) =>
        {
            var request = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow, "{\"state\":\"active\"}");
            var accepted = false;
            await Task.WhenAll(Task.Run(async () =>
            {
                await using var db = Context(path);
                try { await new TelemetryService(db).AcceptAsync(deviceId, deviceId, request, default); accepted = true; }
                catch (KeyNotFoundException) { }
            }), Task.Run(async () =>
            {
                await using var db = Context(path);
                Assert.NotNull(await new AgentSecurityService(db, new ConfigurationBuilder().Build(), new AuditService(db))
                    .RotateAsync(deviceId, deviceId, default));
            }));
            await using var verify = Context(path);
            Assert.Equal(accepted ? 1 : 0, await verify.AgentEvents.CountAsync());
            Assert.Equal(1, await verify.AgentCredentials.CountAsync(x => x.RevokedAtUtc == null));
            await Assert.ThrowsAsync<KeyNotFoundException>(() => new TelemetryService(verify).AcceptAsync(deviceId, deviceId, request, default));
        });
    }

    [Fact]
    public async Task Event_authenticated_before_rotation_waits_then_rejects_old_credential()
    {
        await WithDatabase(async (path, deviceId) =>
        {
            var request = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow, "{\"state\":\"active\"}");
            await using var rotation = Context(path);
            await using var transaction = await rotation.Database.BeginTransactionAsync();
            await rotation.Devices.Where(x => x.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, DeviceStatuses.Active));
            await rotation.AgentCredentials.Where(x => x.Id == deviceId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAtUtc, (DateTimeOffset?)DateTimeOffset.UtcNow));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempt = Task.Run(async () =>
            {
                await using var sender = Context(path);
                entered.SetResult();
                return await Assert.ThrowsAsync<KeyNotFoundException>(() => new TelemetryService(sender).AcceptAsync(deviceId, deviceId, request, default));
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try { await Task.Delay(150); Assert.False(attempt.IsCompleted); }
            finally { await transaction.CommitAsync(); }
            await attempt.WaitAsync(TimeSpan.FromSeconds(10));
            await using var verify = Context(path);
            Assert.Empty(await verify.AgentEvents.ToListAsync());
            Assert.Null((await verify.Devices.AsNoTracking().SingleAsync()).LastSeenAtUtc);
        });
    }

    [Fact]
    public async Task Rotation_waits_for_an_event_already_holding_device_lock()
    {
        await WithDatabase(async (path, deviceId) =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var request = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow, "{\"state\":\"active\"}");
            var sending = Task.Run(async () =>
            {
                await using var sender = Context(path, new HoldEventCommit(entered, release));
                return await new TelemetryService(sender).AcceptAsync(deviceId, deviceId, request, default);
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var rotationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rotating = Task.Run(async () =>
            {
                await using var db = Context(path); rotationStarted.SetResult();
                return await new AgentSecurityService(db, new ConfigurationBuilder().Build(), new AuditService(db))
                    .RotateAsync(deviceId, deviceId, default);
            });
            await rotationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try { await Task.Delay(150); Assert.False(rotating.IsCompleted); }
            finally { release.TrySetResult(); }
            Assert.False((await sending.WaitAsync(TimeSpan.FromSeconds(10))).Duplicate);
            Assert.NotNull(await rotating.WaitAsync(TimeSpan.FromSeconds(10)));
            await using var verify = Context(path);
            Assert.Single(await verify.AgentEvents.ToListAsync());
            await Assert.ThrowsAsync<KeyNotFoundException>(() => new TelemetryService(verify).AcceptAsync(deviceId, deviceId, request, default));
        });
    }

    private static WorkControlDbContext Context(string path, params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<WorkControlDbContext>()
        .UseSqlite($"Data Source={path};Pooling=False").AddInterceptors(interceptors).Options);

    private sealed class HoldEventCommit(TaskCompletionSource entered, TaskCompletionSource release) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AgentEvent>().Any(x => x.State == EntityState.Added))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }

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
                setup.AgentCredentials.Add(new AgentCredential { Id = deviceId, KeyId = Guid.NewGuid(), DeviceId = deviceId, SecretHash = [1], ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1) });
                await setup.SaveChangesAsync();
            }
            await test(path, deviceId);
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}

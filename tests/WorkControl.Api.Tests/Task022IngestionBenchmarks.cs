using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using WorkControl.Api.Contracts;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using WorkControl.Api.Modules.Telemetry;
using Xunit;
using Xunit.Abstractions;

namespace WorkControl.Api.Tests;

public sealed class Task022IngestionBenchmarks(ITestOutputHelper output)
{
    [Fact]
    public async Task Concurrent_five_agents_deliver_without_duplicate_or_lost_events()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-ingestion-parallel-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
            var agents = Enumerable.Range(0, 5).Select(_ => (Device: Guid.NewGuid(), Credential: Guid.NewGuid())).ToArray();
            await using (var setup = new WorkControlDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
                foreach (var (device, credential) in agents)
                {
                    setup.Devices.Add(new Device { Id = device, AgentId = $"SYNTHETIC-{device:N}", ComputerName = "SYNTHETIC", Status = DeviceStatuses.Active });
                    setup.AgentCredentials.Add(new AgentCredential { Id = credential, KeyId = Guid.NewGuid(), DeviceId = device, SecretHash = [1], ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1) });
                }
                await setup.SaveChangesAsync();
            }
            var total = Stopwatch.StartNew();
            async Task<double[]> Send((Guid Device, Guid Credential) agent)
            {
                var elapsed = new double[10];
                for (var i = 0; i < elapsed.Length; i++)
                {
                    await using var db = new WorkControlDbContext(options);
                    var request = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow, "{\"state\":\"active\"}");
                    var watch = Stopwatch.StartNew();
                    var receipt = await new TelemetryService(db).AcceptAsync(agent.Device, agent.Credential, request, default);
                    watch.Stop(); Assert.False(receipt.Duplicate); Assert.Equal(request.EventId, receipt.EventId);
                    elapsed[i] = watch.Elapsed.TotalMilliseconds;
                }
                return elapsed;
            }
            var results = await Task.WhenAll(agents.Select(agent => Task.Run(() => Send(agent)))); total.Stop();
            var times = results.SelectMany(x => x).Order().ToArray();
            await using var verify = new WorkControlDbContext(options);
            Assert.Equal(50, await verify.AgentEvents.CountAsync());
            Assert.Equal(50, await verify.AgentEvents.Select(x => x.EventId).Distinct().CountAsync());
            output.WriteLine($"Five concurrent synthetic agents, 10 unique events each, file SQLite: median={times[24]:F3}ms p95={times[47]:F3}ms total={total.Elapsed.TotalMilliseconds:F3}ms; all 50 persisted. Includes warmup, no HTTP/TLS or retries.");
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Fact]
    public async Task Sequential_ingestion_reports_latency_and_retains_all_events()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-ingestion-probe-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
            var deviceId = Guid.NewGuid(); var credentialId = Guid.NewGuid();
            await using (var setup = new WorkControlDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
                setup.Devices.Add(new Device { Id = deviceId, AgentId = "SYNTHETIC", ComputerName = "SYNTHETIC", Status = DeviceStatuses.Active });
                setup.AgentCredentials.Add(new AgentCredential { Id = credentialId, KeyId = Guid.NewGuid(), DeviceId = deviceId, SecretHash = [1], ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1) });
                await setup.SaveChangesAsync();
            }
            var samples = new List<double>();
            for (var i = 0; i < 105; i++)
            {
                await using var db = new WorkControlDbContext(options);
                var request = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow, "{\"state\":\"active\",\"testMode\":\"synthetic\"}");
                var watch = Stopwatch.StartNew();
                var receipt = await new TelemetryService(db).AcceptAsync(deviceId, credentialId, request, default);
                watch.Stop(); Assert.False(receipt.Duplicate); Assert.Equal(request.EventId, receipt.EventId);
                if (i >= 5) samples.Add(watch.Elapsed.TotalMilliseconds);
            }
            samples.Sort();
            await using var verify = new WorkControlDbContext(options);
            Assert.Equal(105, await verify.AgentEvents.CountAsync());
            output.WriteLine($"100 sequential warmed service writes, file SQLite, each fresh DbContext: median={samples[49]:F3}ms p95={samples[94]:F3}ms; all 105 events persisted. Not HTTP or multi-client throughput.");
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}

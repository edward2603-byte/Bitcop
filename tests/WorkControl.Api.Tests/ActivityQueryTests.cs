using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using WorkControl.Api.Modules.Telemetry;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class ActivityQueryTests
{
    [Fact]
    public async Task Migration_preserves_exact_ticks_offsets_payloads_and_row_count()
    {
        using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
        await using var db = new WorkControlDbContext(new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite(connection).Options);
        await db.GetService<IMigrator>().MigrateAsync("20261124125922_RestoreLegacyAgentEvents");
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO Devices (Id, AgentId, ComputerName, Status) VALUES ({id}, {"fake-agent"}, {"FAKE-PC"}, {"Active"})");
        var times = new[] { "2026-01-03T00:00:00.1234567+05:00", "2026-03-29T01:45:59.9999999-04:00", "2026-01-03T00:00:00+00:00", "1960-01-03T00:00:00.0000001+00:00" }.Select(DateTimeOffset.Parse).ToArray();
        const string payload = "{\"idlePeriodId\":\"test-period\",\"status\":\"answered\",\"text\":\"Вымышленный ответ\"}";
        foreach (var time in times)
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO AgentEvents (Id, DeviceId, EventId, EventType, OccurredAtUtc, ReceivedAtUtc, PayloadJson) VALUES ({Guid.NewGuid()}, {id}, {Guid.NewGuid()}, {"idle.period"}, {time}, {time}, {payload})");
        await db.Database.MigrateAsync(); await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
        var events = await db.AgentEvents.ToListAsync(); Assert.Equal(times.Length, events.Count);
        foreach (var item in events)
        {
            Assert.Equal(item.OccurredAtUtc.UtcTicks, item.OccurredAtTicks);
            Assert.Equal(item.ReceivedAtUtc.UtcTicks, item.ReceivedAtTicks);
            Assert.Contains(item.OccurredAtUtc, times); Assert.Equal(payload, item.PayloadJson);
            Assert.Equal("test-period", item.IdlePeriodKey); Assert.True(item.IdlePeriodAnswered);
        }
        using var check = connection.CreateCommand(); check.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", check.ExecuteScalar());
    }

    [Fact]
    public async Task Bounded_query_equals_full_history_with_midnight_conflicts_and_late_events()
    {
        using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
        await using var db = new WorkControlDbContext(new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite(connection).Options);
        await db.Database.MigrateAsync();
        var device = new Device { Id = Guid.NewGuid(), AgentId = "fake", ComputerName = "FAKE", Status = DeviceStatuses.Active };
        db.Devices.Add(device);
        var start = DateTimeOffset.Parse("2026-01-02T00:00:00Z"); var end = start.AddDays(1);
        var day = ActivityDay.Create(new DateOnly(2026, 1, 2), end.AddDays(1), TimeZoneInfo.Utc)!;
        var session = Guid.NewGuid();
        AgentEvent Add(DateTimeOffset at, string type, string state = "idle")
        {
            var item = new AgentEvent { Id = Guid.NewGuid(), DeviceId = device.Id, EventId = Guid.NewGuid(), EventType = type, OccurredAtUtc = at,
                ReceivedAtUtc = end, PayloadJson = JsonSerializer.Serialize(new { sessionId = session, testMode = "real", state }) };
            db.AgentEvents.Add(item); return item;
        }
        for (var n = 0; n < 180; n++) Add(start.AddDays(-n - 2), "activity.status", "active");
        Add(start.AddHours(-2), "system.lock"); Add(start.AddMinutes(-60), "activity.status", "active");
        Add(start.AddHours(1), "system.unlock");
        Add(start.AddHours(2), "activity.status", "active"); Add(start.AddHours(2).AddSeconds(30), "activity.status", "active");
        Add(end.AddHours(-1), "system.lock"); Add(end.AddHours(2), "system.unlock");
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var query = new ActivityQueryService(db);
        async Task Compare()
        {
            var all = await db.AgentEvents.AsNoTracking().ToListAsync();
            var selected = (await query.LoadAsync([device.Id], day, end.AddDays(1), 90, default))[device.Id];
            Assert.True(selected.Count < 20, $"Loaded {selected.Count} rows");
            Assert.Equal(BaselineTimeline.Build(all, start, end, 90).Segments, ActivityTimeline.Build(selected, start, end, 90).Segments);
            Assert.Equal(BaselineMetrics.GetActivitySummary(all, start, end, 90), ActivityQueryService.Calculate(selected, day, 90).Summary);
        }
        await Compare();
        Add(end.AddHours(1), "activity.status", "active"); await db.SaveChangesAsync();
        await Compare(); // Late evidence outside the selected day invalidates its edge lock.
    }

    [Fact]
    public void Optimized_timeline_matches_original_on_deterministic_random_and_fractional_events()
    {
        var random = new Random(14015); var start = DateTimeOffset.Parse("2026-02-28T00:00:00Z");
        var sessions = new[] { Guid.NewGuid(), Guid.NewGuid() };
        for (var run = 0; run < 50; run++)
        {
            var events = new List<AgentEvent>();
            for (var i = 0; i < 500; i++)
            {
                var at = start.AddSeconds(random.Next(-200, 20000)).AddTicks(random.Next(100));
                var type = random.Next(8) switch { 0 => "system.lock", 1 => "system.unlock", 2 => "agent.start", _ => "activity.status" };
                events.Add(new AgentEvent { EventType = type, OccurredAtUtc = at, PayloadJson = JsonSerializer.Serialize(new {
                    state = random.Next(3) switch { 0 => "active", 1 => "idle", _ => "unknown" }, sessionId = sessions[random.Next(2)], testMode = "real" }) });
            }
            var old = BaselineTimeline.Build(events, start, start.AddDays(1), 90);
            var current = ActivityTimeline.Build(events, start, start.AddDays(1), 90);
            Assert.Equal(old.Segments, current.Segments); Assert.Equal(old.Markers, current.Markers);
            Assert.Equal(BaselineMetrics.GetActivitySummary(events, start, start.AddDays(1), 90), ActivityMetrics.FromTimeline(events, current));
        }
    }

    [Fact]
    public async Task Bounded_query_matches_full_history_for_varied_day_boundary_sequences()
    {
        using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
        await using var db = new WorkControlDbContext(new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite(connection).Options);
        await db.Database.MigrateAsync();
        var random = new Random(15016);
        var start = DateTimeOffset.Parse("2026-03-05T00:00:00Z"); var end = start.AddDays(1);
        var day = ActivityDay.Create(new DateOnly(2026, 3, 5), end.AddDays(1), TimeZoneInfo.Utc)!;
        var session = Guid.NewGuid();
        for (var run = 0; run < 30; run++)
        {
            var device = new Device { Id = Guid.NewGuid(), AgentId = $"synthetic-{run}", ComputerName = "FAKE", Status = DeviceStatuses.Active };
            db.Devices.Add(device);
            for (var i = 0; i < 160; i++)
            {
                var type = random.Next(10) switch { 0 => "system.lock", 1 => "system.unlock", 2 => "system.suspend", 3 => "system.resume", 4 => "agent.start", _ => "activity.status" };
                var state = random.Next(3) switch { 0 => "active", 1 => "idle", _ => "unknown" };
                var at = start.AddSeconds(random.Next(-21600, 108000)).AddTicks(i);
                db.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), DeviceId = device.Id, EventId = Guid.NewGuid(), EventType = type,
                    OccurredAtUtc = at, ReceivedAtUtc = end, PayloadJson = JsonSerializer.Serialize(new { sessionId = session, testMode = "real", state }) });
            }
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var all = await db.AgentEvents.AsNoTracking().Where(e => e.DeviceId == device.Id).ToListAsync();
            var selected = (await new ActivityQueryService(db).LoadAsync([device.Id], day, end.AddDays(1), 90, default))[device.Id];
            var expected = BaselineTimeline.Build(all, start, end, 90);
            var actual = ActivityTimeline.Build(selected, start, end, 90);
            Assert.Equal(expected.Segments, actual.Segments);
            Assert.Equal(expected.Markers, actual.Markers);
            Assert.Equal(BaselineMetrics.GetActivitySummary(all, start, end, 90), ActivityQueryService.Calculate(selected, day, 90).Summary);
        }
    }
}

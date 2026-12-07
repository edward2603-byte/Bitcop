using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WorkControl.Api.Domain;
using WorkControl.Api.Modules.Telemetry;
using Xunit;
using Xunit.Abstractions;

namespace WorkControl.Api.Tests;

public sealed class Task022CacheComparisonTests(ITestOutputHelper output)
{
    [Fact]
    public void Synthetic_summary_reads_compare_recalculation_memory_and_sqlite_snapshot()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-cache-probe-{Guid.NewGuid():N}.db");
        try
        {
            using var db = new SqliteConnection($"Data Source={path};Pooling=False"); db.Open();
            using (var setup = db.CreateCommand()) { setup.CommandText = "CREATE TABLE Snapshot (Id INTEGER PRIMARY KEY, Payload TEXT NOT NULL)"; setup.ExecuteNonQuery(); }
            var start = DateTimeOffset.Parse("2026-01-02T00:00:00Z");
            var day = ActivityDay.Create(DateOnly.FromDateTime(start.UtcDateTime), start.AddDays(2), TimeZoneInfo.Utc)!;
            var session = Guid.NewGuid();
            AgentEvent Sample(DateTimeOffset time, string state) => new() {
                Id = Guid.NewGuid(), EventId = Guid.NewGuid(), EventType = "activity.status", OccurredAtUtc = time,
                PayloadJson = JsonSerializer.Serialize(new { state, sessionId = session, testMode = "synthetic", idleSeconds = 90 })
            };
            var samples = Enumerable.Range(0, 2880).Select(i => Sample(start.AddSeconds(i * 30), "idle")).ToList();
            ActivitySummary Raw() => ActivityQueryService.Calculate(samples, day, 90).Summary;
            void Save(ActivitySummary value)
            {
                using var command = db.CreateCommand(); command.CommandText = "INSERT OR REPLACE INTO Snapshot (Id, Payload) VALUES (1,$value)";
                command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(value)); command.ExecuteNonQuery();
            }
            ActivitySummary Load()
            {
                using var command = db.CreateCommand(); command.CommandText = "SELECT Payload FROM Snapshot WHERE Id=1";
                return JsonSerializer.Deserialize<ActivitySummary>((string)command.ExecuteScalar()!)!;
            }
            var expected = Raw(); var memory = expected; Save(expected);
            Assert.Equal(expected, Load()); Assert.Equal(expected, memory);
            for (var i = 0; i < 5; i++) { Raw(); Load(); _ = memory.ActiveSeconds; }
            var raw = new List<double>(); var cached = new List<double>(); var persisted = new List<double>();
            long rawBytes = 0, cachedBytes = 0, persistedBytes = 0;
            void Measure(Func<ActivitySummary> run, List<double> timings, ref long allocated)
            {
                var before = GC.GetAllocatedBytesForCurrentThread(); var watch = Stopwatch.StartNew();
                var value = run(); watch.Stop(); allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                timings.Add(watch.Elapsed.TotalMilliseconds); Assert.Equal(expected, value);
            }
            for (var i = 0; i < 50; i++)
            {
                Measure(Raw, raw, ref rawBytes); Measure(() => memory, cached, ref cachedBytes); Measure(Load, persisted, ref persistedBytes);
            }
            raw.Sort(); cached.Sort(); persisted.Sort();
            samples.Add(Sample(start.AddHours(1).AddSeconds(15), "active")); // A late sample changes the result.
            var recompute = Stopwatch.StartNew(); var updated = Raw(); recompute.Stop(); Assert.NotEqual(expected, updated);
            memory = updated; var write = Stopwatch.StartNew(); Save(updated); write.Stop();
            Assert.Equal(updated, memory); Assert.Equal(updated, Load());
            output.WriteLine($"Single synthetic day, summary only, 50 warmed reads. median/p95 ms raw={raw[24]:F4}/{raw[47]:F4}, memory={cached[24]:F4}/{cached[47]:F4}, SQLite JSON={persisted[24]:F4}/{persisted[47]:F4}; allocations/read raw={rawBytes/50}, memory={cachedBytes/50}, SQLite={persistedBytes/50}. SQLite file={new FileInfo(path).Length} bytes. One late event: recompute={recompute.Elapsed.TotalMilliseconds:F4}ms, snapshot write={write.Elapsed.TotalMilliseconds:F4}ms. Not a production cache or complete invalidation design.");
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix); }
    }
}

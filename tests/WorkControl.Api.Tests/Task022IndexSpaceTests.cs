using Microsoft.Data.Sqlite;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace WorkControl.Api.Tests;

public sealed class Task022IndexSpaceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Synthetic_activity_index_space_and_query_plan_are_measured_without_changing_rows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-index-probe-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
            await using var db = new WorkControlDbContext(options);
            await db.Database.EnsureCreatedAsync();
            await db.Database.OpenConnectionAsync();
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            var device = Guid.NewGuid();
            db.Devices.Add(new Device { Id = device, AgentId = "SYNTHETIC", ComputerName = "SYNTHETIC", Status = DeviceStatuses.Active });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            using (var transaction = connection.BeginTransaction())
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO AgentEvents(Id,DeviceId,EventId,EventType,OccurredAtUtc,ReceivedAtUtc,OccurredAtTicks,ReceivedAtTicks,IdlePeriodAnswered,PayloadJson) VALUES($id,$device,$event,'activity.status',$time,$time,$ticks,$ticks,0,$payload)";
                foreach (var name in new[] { "$id", "$device", "$event", "$time", "$ticks", "$payload" }) command.Parameters.Add(new SqliteParameter(name, ""));
                command.Parameters["$device"].Value = device;
                command.Parameters["$payload"].Value = "{\"state\":\"active\",\"testMode\":\"synthetic\"}";
                var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
                for (var i = 0; i < 8640; i++)
                {
                    var time = start.AddSeconds(i * 30);
                    command.Parameters["$id"].Value = Guid.NewGuid(); command.Parameters["$event"].Value = Guid.NewGuid();
                    command.Parameters["$time"].Value = time; command.Parameters["$ticks"].Value = time.UtcTicks;
                    command.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            long Scalar(string sql) { using var cmd = connection.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); }
            string Plan(bool filterType)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "EXPLAIN QUERY PLAN SELECT * FROM AgentEvents WHERE DeviceId=$device " +
                    (filterType ? "AND EventType='activity.status' " : "") + "AND OccurredAtTicks >= $from AND OccurredAtTicks < $to";
                cmd.Parameters.AddWithValue("$device", device); cmd.Parameters.AddWithValue("$from", DateTimeOffset.Parse("2026-01-02T00:00:00Z").UtcTicks); cmd.Parameters.AddWithValue("$to", DateTimeOffset.Parse("2026-01-03T00:00:00Z").UtcTicks);
                using var reader = cmd.ExecuteReader(); var lines = new List<string>(); while (reader.Read()) lines.Add(reader.GetString(3)); return string.Join("; ", lines);
            }
            long Size() => Scalar("PRAGMA page_count") * Scalar("PRAGMA page_size");
            (long Count, double Median, double P95) Read(bool filterType)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM AgentEvents WHERE DeviceId=$device " +
                    (filterType ? "AND EventType='activity.status' " : "") + "AND OccurredAtTicks >= $from AND OccurredAtTicks < $to";
                cmd.Parameters.AddWithValue("$device", device);
                cmd.Parameters.AddWithValue("$from", DateTimeOffset.Parse("2026-01-02T00:00:00Z").UtcTicks);
                cmd.Parameters.AddWithValue("$to", DateTimeOffset.Parse("2026-01-03T00:00:00Z").UtcTicks);
                for (var i = 0; i < 5; i++) Assert.Equal(2880L, Convert.ToInt64(cmd.ExecuteScalar()));
                var elapsed = new List<double>(); long count = 0;
                for (var i = 0; i < 40; i++)
                {
                    var watch = Stopwatch.StartNew(); count = Convert.ToInt64(cmd.ExecuteScalar());
                    watch.Stop(); elapsed.Add(watch.Elapsed.TotalMilliseconds);
                    Assert.Equal(2880, count);
                }
                elapsed.Sort(); return (count, elapsed[19], elapsed[37]);
            }
            using (var compact = connection.CreateCommand()) { compact.CommandText = "VACUUM;"; compact.ExecuteNonQuery(); }
            var before = Size(); var planBefore = Plan(true); var untypedBefore = Plan(false);
            var typedReadBefore = Read(true); var untypedReadBefore = Read(false);
            var countBefore = Scalar("SELECT COUNT(*) FROM AgentEvents");
            using (var drop = connection.CreateCommand()) { drop.CommandText = "DROP INDEX IX_AgentEvents_DeviceId_OccurredAtTicks; VACUUM;"; drop.ExecuteNonQuery(); }
            var after = Size(); var planAfter = Plan(true); var untypedAfter = Plan(false);
            var typedReadAfter = Read(true); var untypedReadAfter = Read(false);
            Assert.Equal(8640, countBefore); Assert.Equal(countBefore, Scalar("SELECT COUNT(*) FROM AgentEvents"));
            Assert.True(after < before); Assert.Contains("INDEX", planBefore); Assert.Contains("INDEX", planAfter);
            output.WriteLine($"Rows={countBefore}; before={before} bytes; after={after} bytes; difference={before - after} bytes. Typed before: {planBefore}. Typed after: {planAfter}. Untyped before: {untypedBefore}. Untyped after: {untypedAfter}");
            output.WriteLine($"40 warmed COUNT queries, 2880 matching rows. Typed before median/p95={typedReadBefore.Median:F4}/{typedReadBefore.P95:F4}ms; after={typedReadAfter.Median:F4}/{typedReadAfter.P95:F4}ms. Untyped before={untypedReadBefore.Median:F4}/{untypedReadBefore.P95:F4}ms; after={untypedReadAfter.Median:F4}/{untypedReadAfter.P95:F4}ms. Local synthetic SQLite, not HTTP or write throughput.");
            await db.Database.CloseConnectionAsync();
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}

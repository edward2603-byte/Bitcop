using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace WorkControl.Api.Tests;

public sealed class Task022DatabaseGrowthTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Synthetic_growth_preserves_event_counts_and_reports_sqlite_files()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-growth-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
            await using var db = new WorkControlDbContext(options);
            await db.Database.EnsureCreatedAsync();
            await db.Database.OpenConnectionAsync();
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            var device = Guid.NewGuid();
            db.Devices.Add(new Device { Id = device, AgentId = "SYNTHETIC-GROWTH", ComputerName = "SYNTHETIC-GROWTH", Status = DeviceStatuses.Active });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            long Size(string suffix) => File.Exists(path + suffix) ? new FileInfo(path + suffix).Length : 0;
            long Scalar(string sql) { using var command = connection.CreateCommand(); command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar()); }
            var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
            for (var batch = 0; batch < 2; batch++)
            {
                var from = batch == 0 ? 0 : 1000; var to = batch == 0 ? 1000 : 100000;
                var watch = Stopwatch.StartNew();
                using (var transaction = connection.BeginTransaction())
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = "INSERT INTO AgentEvents(Id,DeviceId,EventId,EventType,OccurredAtUtc,ReceivedAtUtc,OccurredAtTicks,ReceivedAtTicks,IdlePeriodAnswered,PayloadJson) VALUES($id,$device,$event,'activity.status',$time,$time,$ticks,$ticks,0,$payload)";
                    foreach (var name in new[] { "$id", "$device", "$event", "$time", "$ticks", "$payload" }) command.Parameters.Add(new SqliteParameter(name, ""));
                    command.Parameters["$device"].Value = device;
                    command.Parameters["$payload"].Value = "{\"state\":\"active\",\"testMode\":\"synthetic\"}";
                    for (var i = from; i < to; i++)
                    {
                        var time = start.AddSeconds(i * 30);
                        command.Parameters["$id"].Value = Guid.NewGuid(); command.Parameters["$event"].Value = Guid.NewGuid();
                        command.Parameters["$time"].Value = time; command.Parameters["$ticks"].Value = time.UtcTicks;
                        command.ExecuteNonQuery();
                    }
                    transaction.Commit();
                }
                watch.Stop();
                Assert.Equal(to, Scalar("SELECT COUNT(*) FROM AgentEvents"));
                output.WriteLine($"Synthetic rows={to}; inserted={to - from}; elapsed={watch.Elapsed.TotalMilliseconds:F1}ms; db={Size("")}; wal={Size("-wal")}; shm={Size("-shm")}; pages={Scalar("PRAGMA page_count")}; pageSize={Scalar("PRAGMA page_size")}; freePages={Scalar("PRAGMA freelist_count")}. Snapshot immediately after commit; bulk SQL, not HTTP throughput.");
            }
            using (var checkpoint = connection.CreateCommand())
            {
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                using var result = checkpoint.ExecuteReader();
                Assert.True(result.Read()); Assert.Equal(0, result.GetInt32(0));
            }
            Assert.Equal(100000, Scalar("SELECT COUNT(*) FROM AgentEvents"));
            output.WriteLine($"After controlled checkpoint: db={Size("")}; wal={Size("-wal")}; shm={Size("-shm")}; rows=100000. No VACUUM and no production data.");
            await db.Database.CloseConnectionAsync();
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix); }
    }
}

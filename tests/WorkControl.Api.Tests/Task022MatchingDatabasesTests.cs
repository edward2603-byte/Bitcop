using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace WorkControl.Api.Tests;

public sealed class Task022MatchingDatabasesTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Independently_created_databases_keep_identical_events_and_report_sizes()
    {
        var first = Path.Combine(Path.GetTempPath(), $"workcontrol-match-{Guid.NewGuid():N}.db");
        var second = Path.Combine(Path.GetTempPath(), $"workcontrol-match-{Guid.NewGuid():N}.db");
        try
        {
            var a = await CreateAndMeasure(first);
            var b = await CreateAndMeasure(second);
            Assert.Equal(10_000, a.Count);
            Assert.Equal(a.Count, b.Count);
            Assert.Equal(a.RowsHash, b.RowsHash);
            Assert.Equal(a.SchemaHash, b.SchemaHash);
            Assert.Equal(a.DbAfterCheckpoint, b.DbAfterCheckpoint);
            output.WriteLine($"Two independent synthetic databases, migrated from empty; rows={a.Count}; same schema and event hashes; db/wal/shm immediately after insert: {a.DbBeforeCheckpoint}/{a.WalBeforeCheckpoint}/{a.ShmBeforeCheckpoint} and {b.DbBeforeCheckpoint}/{b.WalBeforeCheckpoint}/{b.ShmBeforeCheckpoint} bytes; after checkpoint: {a.DbAfterCheckpoint}/{a.WalAfterCheckpoint}/{a.ShmAfterCheckpoint} and {b.DbAfterCheckpoint}/{b.WalAfterCheckpoint}/{b.ShmAfterCheckpoint} bytes. Current code/schema only, not a separately executed baseline binary.");
        }
        finally
        {
            foreach (var path in new[] { first, second })
                foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    private static async Task<Measurement> CreateAndMeasure(string path)
    {
        var options = new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        await using var db = new WorkControlDbContext(options);
        await db.Database.MigrateAsync();
        await db.Database.OpenConnectionAsync();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var device = Guid.Parse("12d43005-e25f-402d-b76a-ae82d525223b");
        db.Devices.Add(new Device { Id = device, AgentId = "SYNTHETIC-MATCH", ComputerName = "SYNTHETIC", Status = DeviceStatuses.Active });
        await db.SaveChangesAsync();
        var random = new Random(14015);
        Guid NextId() { var bytes = new byte[16]; random.NextBytes(bytes); return new Guid(bytes); }
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        using (var transaction = connection.BeginTransaction())
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO AgentEvents(Id,DeviceId,EventId,EventType,OccurredAtUtc,ReceivedAtUtc,OccurredAtTicks,ReceivedAtTicks,IdlePeriodAnswered,PayloadJson) VALUES($id,$device,$event,'activity.status',$time,$time,$ticks,$ticks,0,$payload)";
            foreach (var name in new[] { "$id", "$device", "$event", "$time", "$ticks", "$payload" }) command.Parameters.Add(new SqliteParameter(name, ""));
            command.Parameters["$device"].Value = device;
            for (var i = 0; i < 10_000; i++)
            {
                var time = start.AddSeconds(i * 180);
                command.Parameters["$id"].Value = NextId();
                command.Parameters["$event"].Value = NextId();
                command.Parameters["$time"].Value = time;
                command.Parameters["$ticks"].Value = time.UtcTicks;
                command.Parameters["$payload"].Value = i % 2 == 0 ? "{\"state\":\"active\"}" : "{\"state\":\"idle\"}";
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }

        string HashQuery(string sql)
        {
            using var command = connection.CreateCommand(); command.CommandText = sql;
            using var reader = command.ExecuteReader();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (reader.Read())
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var value = reader.IsDBNull(i) ? "<null>" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!;
                    var bytes = Encoding.UTF8.GetBytes(value);
                    hash.AppendData(BitConverter.GetBytes(bytes.Length)); hash.AppendData(bytes);
                }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        long Size(string suffix) => File.Exists(path + suffix) ? new FileInfo(path + suffix).Length : 0;
        using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", Convert.ToString(check.ExecuteScalar()));
        check.CommandText = "PRAGMA foreign_key_check";
        using (var reader = check.ExecuteReader()) Assert.False(reader.Read());
        check.CommandText = "SELECT COUNT(*) FROM AgentEvents";
        var count = Convert.ToInt32(check.ExecuteScalar());
        var rowsHash = HashQuery("SELECT Id,DeviceId,EventId,EventType,OccurredAtUtc,ReceivedAtUtc,OccurredAtTicks,ReceivedAtTicks,IdlePeriodAnswered,PayloadJson FROM AgentEvents ORDER BY EventId");
        var schemaHash = HashQuery("SELECT type,name,tbl_name,sql FROM sqlite_master WHERE sql IS NOT NULL ORDER BY type,name");
        var before = (Db: Size(""), Wal: Size("-wal"), Shm: Size("-shm"));
        check.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        using (var reader = check.ExecuteReader()) { Assert.True(reader.Read()); Assert.Equal(0, reader.GetInt32(0)); }
        var after = (Db: Size(""), Wal: Size("-wal"), Shm: Size("-shm"));
        await db.Database.CloseConnectionAsync();
        return new(count, rowsHash, schemaHash, before.Db, before.Wal, before.Shm, after.Db, after.Wal, after.Shm);
    }

    private sealed record Measurement(int Count, string RowsHash, string SchemaHash, long DbBeforeCheckpoint, long WalBeforeCheckpoint, long ShmBeforeCheckpoint, long DbAfterCheckpoint, long WalAfterCheckpoint, long ShmAfterCheckpoint);
}

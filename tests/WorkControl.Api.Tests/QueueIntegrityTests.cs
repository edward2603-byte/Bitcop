using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WorkControl.Agent;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class QueueIntegrityTests
{
    [Fact]
    public void Conflicting_id_does_not_silently_discard_new_contents()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-queue-integrity-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize();
            var item = new AgentControlEvent(Guid.NewGuid(), "SYNTHETIC", "activity.status", DateTimeOffset.UtcNow, "{}");
            store.Enqueue(item); store.Enqueue(item);
            Assert.Throws<InvalidOperationException>(() => store.Enqueue(item with { PayloadJson = "{\"state\":\"idle\"}" }));
            Assert.Equal(item, Assert.Single(store.GetPending()));
        }
        finally { Clean(path); }
    }

    [Fact]
    public async Task Busy_database_has_bounded_wait_and_preserves_old_queue_and_retry_timestamp()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-queue-busy-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize();
            var first = new AgentControlEvent(Guid.NewGuid(), "SYNTHETIC", "activity.status", DateTimeOffset.UtcNow, "{}");
            store.Enqueue(first);
            var next = first with { EventId = Guid.NewGuid(), OccurredAtUtc = first.OccurredAtUtc.AddSeconds(30) };
            using (var locked = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                locked.Open(); using var transaction = locked.BeginTransaction();
                var elapsed = Stopwatch.StartNew();
                var error = await Assert.ThrowsAsync<SqliteException>(() => Task.Run(() => store.Enqueue(next)));
                Assert.Equal(5, error.SqliteErrorCode); // SQLITE_BUSY, not a fictional successful save.
                Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"Wait: {elapsed.Elapsed}");
                transaction.Rollback();
            }
            Assert.Equal(first, Assert.Single(store.GetPending()));
            store.Enqueue(next);
            Assert.Equal(new[] { first, next }, store.GetPending());
        }
        finally { Clean(path); }
    }

    private static void Clean(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
    }
}

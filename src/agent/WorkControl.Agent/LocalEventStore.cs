using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace WorkControl.Agent;

public sealed record IdlePeriod(Guid IdlePeriodId, Guid SessionId, string AgentId, string TestMode,
    DateTimeOffset? StartUtc, DateTimeOffset? EndUtc, bool Approximate, DateTimeOffset? ShownAtUtc,
    DateTimeOffset? AnsweredAtUtc, string Status, string? Text);

public sealed class LocalEventStore(string databasePath)
{
    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = databasePath, DefaultTimeout = 2 }.ToString();

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(ConnectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA secure_delete=ON;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS PendingEvents (EventId TEXT PRIMARY KEY, AgentId TEXT NOT NULL, EventType TEXT NOT NULL, OccurredAtUtc TEXT NOT NULL, PayloadJson TEXT NOT NULL); CREATE TABLE IF NOT EXISTS IdlePeriods (Id TEXT PRIMARY KEY, Status TEXT NOT NULL, PayloadJson TEXT NOT NULL);";
        command.ExecuteNonQuery();
        using var index = connection.CreateCommand();
        index.CommandText = "CREATE INDEX IF NOT EXISTS IX_PendingEvents_Time ON PendingEvents(OccurredAtUtc);";
        index.ExecuteNonQuery();
        RemoveDeliveredAnswersIfQueueEmpty(connection);
    }

    public void SaveIdlePeriod(IdlePeriod period, DateTimeOffset occurredAt)
    {
        if (period.Status == "answered" && (!IdleQuestionPolicy.ValidAnswer(period.Text) || period.AnsweredAtUtc is null))
            throw new InvalidOperationException("Ответ должен содержать текст и время сохранения.");
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var json = JsonSerializer.Serialize(period, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using (var state = connection.CreateCommand())
        {
            state.Transaction = transaction;
            state.CommandText = "INSERT INTO IdlePeriods (Id, Status, PayloadJson) VALUES ($id, $status, $payload) ON CONFLICT(Id) DO UPDATE SET Status=excluded.Status, PayloadJson=excluded.PayloadJson;";
            state.Parameters.AddWithValue("$id", period.IdlePeriodId.ToString());
            state.Parameters.AddWithValue("$status", period.Status);
            state.Parameters.AddWithValue("$payload", json);
            state.ExecuteNonQuery();
        }
        using (var outgoing = connection.CreateCommand())
        {
            outgoing.Transaction = transaction;
            outgoing.CommandText = "INSERT INTO PendingEvents VALUES ($id, $agent, 'idle.period', $occurred, $payload);";
            outgoing.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
            outgoing.Parameters.AddWithValue("$agent", period.AgentId);
            outgoing.Parameters.AddWithValue("$occurred", occurredAt.ToString("O"));
            outgoing.Parameters.AddWithValue("$payload", json);
            outgoing.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public IdlePeriod? GetPendingIdlePeriod()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT PayloadJson FROM IdlePeriods WHERE Status='pending' ORDER BY rowid LIMIT 1;";
        var value = command.ExecuteScalar() as string;
        return value is null ? null : JsonSerializer.Deserialize<IdlePeriod>(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    public void Enqueue(AgentControlEvent item)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO PendingEvents VALUES ($id, $agent, $type, $occurred, $payload);";
        command.Parameters.AddWithValue("$id", item.EventId.ToString());
        command.Parameters.AddWithValue("$agent", item.AgentId);
        command.Parameters.AddWithValue("$type", item.EventType);
        command.Parameters.AddWithValue("$occurred", item.OccurredAtUtc.ToString("O"));
        command.Parameters.AddWithValue("$payload", item.PayloadJson);
        if (command.ExecuteNonQuery() != 0) return;
        using var existing = connection.CreateCommand();
        existing.CommandText = "SELECT AgentId, EventType, OccurredAtUtc, PayloadJson FROM PendingEvents WHERE EventId=$id;";
        existing.Parameters.AddWithValue("$id", item.EventId.ToString());
        using var reader = existing.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != item.AgentId || reader.GetString(1) != item.EventType ||
            !DateTimeOffset.Parse(reader.GetString(2)).EqualsExact(item.OccurredAtUtc) || reader.GetString(3) != item.PayloadJson)
            throw new InvalidOperationException("Конфликт EventId в локальной очереди. Исходная запись не изменена.");
    }

    public int GetPendingCount()
    {
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM PendingEvents;";
        return checked(Convert.ToInt32(command.ExecuteScalar()));
    }

    public string? GetLastDeliveryEventType()
    {
        using var connection = Open(); using var command = connection.CreateCommand();
        command.CommandText = "SELECT EventType FROM PendingEvents WHERE EventType IN ('delivery.unavailable', 'delivery.restored') ORDER BY OccurredAtUtc DESC LIMIT 1;";
        return command.ExecuteScalar() as string;
    }

    public IReadOnlyList<AgentControlEvent> GetPending(int limit = int.MaxValue)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        var items = new List<AgentControlEvent>();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EventId, AgentId, EventType, OccurredAtUtc, PayloadJson FROM PendingEvents ORDER BY OccurredAtUtc LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        while (reader.Read()) items.Add(new AgentControlEvent(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3)), reader.GetString(4)));
        return items;
    }

    public void Remove(Guid eventId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        // Remove only the locally cached answer whose exact queued version was
        // acknowledged. Other pending events and newer answers remain intact.
        using var deliveredAnswer = connection.CreateCommand();
        deliveredAnswer.Transaction = transaction;
        deliveredAnswer.CommandText = "DELETE FROM IdlePeriods WHERE Status='answered' AND PayloadJson = (SELECT PayloadJson FROM PendingEvents WHERE EventId=$id AND EventType='idle.period');";
        deliveredAnswer.Parameters.AddWithValue("$id", eventId.ToString());
        deliveredAnswer.ExecuteNonQuery();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM PendingEvents WHERE EventId = $id;";
        command.Parameters.AddWithValue("$id", eventId.ToString());
        command.ExecuteNonQuery();
        using var cleanup = connection.CreateCommand();
        cleanup.Transaction = transaction;
        cleanup.CommandText = "DELETE FROM IdlePeriods WHERE Status='answered' AND NOT EXISTS (SELECT 1 FROM PendingEvents);";
        cleanup.ExecuteNonQuery();
        transaction.Commit();
        CheckpointIfQueueEmpty(connection);
    }

    private static void RemoveDeliveredAnswersIfQueueEmpty(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM IdlePeriods WHERE Status='answered' AND NOT EXISTS (SELECT 1 FROM PendingEvents);";
        command.ExecuteNonQuery();
        CheckpointIfQueueEmpty(connection);
    }

    private static void CheckpointIfQueueEmpty(SqliteConnection connection)
    {
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT EXISTS(SELECT 1 FROM PendingEvents);";
        if (Convert.ToInt64(count.ExecuteScalar()) != 0) return;
        using var checkpoint = connection.CreateCommand();
        checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        checkpoint.ExecuteNonQuery();
    }
}

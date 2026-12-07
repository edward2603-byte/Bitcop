using System.Net;
using Microsoft.Data.Sqlite;
using WorkControl.Agent;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class AgentBehaviorTests
{
    [Theory]
    [InlineData(false, false, false)] [InlineData(true, false, true)] [InlineData(false, true, true)]
    public void Question_can_close_only_after_saving_or_when_system_ends(bool saved, bool systemEnding, bool expected) =>
        Assert.Equal(expected, IdleQuestionPolicy.CanClose(saved, systemEnding));

    [Theory]
    [InlineData("", false)] [InlineData("   ", false)] [InlineData("Тест", true)]
    public void Explanation_requires_nonempty_text(string text, bool expected) => Assert.Equal(expected, IdleQuestionPolicy.ValidAnswer(text));

    [Theory]
    [InlineData(300, false)] [InlineData(301, true)]
    public void Question_requires_strictly_more_than_threshold(long seconds, bool expected) =>
        Assert.Equal(expected, IdleQuestionPolicy.ThresholdExceeded(seconds, new ActivityOptions(60, 300)));

    [Theory]
    [InlineData(59, "active", false)] [InlineData(60, "idle", false)]
    [InlineData(299, "idle", false)] [InlineData(300, "idle", true)]
    public void Activity_thresholds_are_independent(long idleSeconds, string expectedState, bool expectedLongAbsence)
    {
        var snapshot = UserActivityProbe.Classify(idleSeconds, new ActivityOptions(60, 300));
        Assert.Equal(expectedState, snapshot.State); Assert.Equal(idleSeconds, snapshot.IdleSeconds); Assert.Equal(expectedLongAbsence, snapshot.IsLongAbsence);
    }

    [Theory]
    [InlineData("http://localhost:5080")] [InlineData("http://127.0.0.1:5080")] [InlineData("https://workcontrol.pilot.local")]
    public void Agent_accepts_loopback_http_or_https(string apiUrl) => AgentSettings.EnsureApiUrl(apiUrl);

    [Fact]
    public void Agent_rejects_cleartext_network_address() =>
        Assert.Throws<InvalidOperationException>(() => AgentSettings.EnsureApiUrl("http://192.168.1.20:5080"));

    [Fact]
    public void Real_pilot_is_isolated_and_restricts_the_server()
    {
        var oldReal = Environment.GetEnvironmentVariable("WORKCONTROL_REAL_PILOT");
        var oldSynthetic = Environment.GetEnvironmentVariable("WORKCONTROL_SYNTHETIC_PILOT");
        try
        {
            Environment.SetEnvironmentVariable("WORKCONTROL_REAL_PILOT", "1");
            Environment.SetEnvironmentVariable("WORKCONTROL_SYNTHETIC_PILOT", null);
            Assert.True(AgentProfile.IsRealPilot);
            Assert.Equal("Pilot2PC-Real", Path.GetFileName(AgentProfile.DataDirectory));
            AgentSettings.EnsureApiUrl("https://workcontrol-pilot.test:27520");
            Assert.Throws<InvalidOperationException>(() => AgentSettings.EnsureApiUrl("https://example.org"));
            Assert.Throws<InvalidOperationException>(() => AgentSettings.EnsureApiUrl("http://localhost:5080"));
            Environment.SetEnvironmentVariable("WORKCONTROL_SYNTHETIC_PILOT", "1");
            Assert.Throws<InvalidOperationException>(() => AgentProfile.DataDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WORKCONTROL_REAL_PILOT", oldReal);
            Environment.SetEnvironmentVariable("WORKCONTROL_SYNTHETIC_PILOT", oldSynthetic);
        }
    }

    [Fact]
    public async Task Synthetic_pilot_uses_separate_storage_and_synthetic_data()
    {
        var previous = Environment.GetEnvironmentVariable("WORKCONTROL_SYNTHETIC_PILOT");
        try
        {
            Environment.SetEnvironmentVariable("WORKCONTROL_SYNTHETIC_PILOT", "1");
            Assert.True(AgentProfile.IsSyntheticPilot);
            Assert.Equal("Pilot2PC", Path.GetFileName(AgentProfile.DataDirectory));
            var activity = AgentProfile.ReadActivity(new ActivityOptions(60, 300));
            Assert.Equal(new ActivitySnapshot("active", 0, false), activity);
            string? requestBody = null;
            using var client = new HttpClient(new StubHttpHandler(request =>
            {
                requestBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"deviceId\":\"00000000-0000-0000-0000-000000000001\",\"agentId\":\"test\",\"keyId\":\"00000000-0000-0000-0000-000000000002\",\"secret\":\"test\",\"status\":\"Pending\"}", System.Text.Encoding.UTF8, "application/json")
                };
            }));
            var store = new LocalEventStore(Path.Combine(Path.GetTempPath(), $"unused-{Guid.NewGuid():N}.db"));
            await new AgentEventDispatcher(client, store).EnrollAsync("https://workcontrol-pilot.test:27520", "test-code");
            Assert.Contains("TEST-CLIENT", requestBody);
        }
        finally { Environment.SetEnvironmentVariable("WORKCONTROL_SYNTHETIC_PILOT", previous); }
    }

    [Fact]
    public async Task Two_hour_offline_queue_survives_restart_and_flushes_with_credential()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"workcontrol-agent-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(databasePath); store.Initialize();
            var activityEvent = new AgentControlEvent(Guid.NewGuid(), "offline-agent", "activity.status", DateTimeOffset.UtcNow.AddHours(-2), "{\"state\":\"idle\"}");
            var credential = new AgentCredential(Guid.NewGuid(), "test-secret");
            var offline = new AgentEventDispatcher(new HttpClient(new StubHttpHandler(_ => throw new HttpRequestException("Сеть недоступна"))), store);
            await Assert.ThrowsAsync<HttpRequestException>(() => offline.QueueAndSendAsync("http://127.0.0.1:5080", credential, activityEvent));
            Assert.Equal(activityEvent.EventId, Assert.Single(store.GetPending()).EventId);

            var restored = new LocalEventStore(databasePath); restored.Initialize();
            var requests = new List<HttpRequestMessage>();
            var online = new AgentEventDispatcher(new HttpClient(new StubHttpHandler(request => { requests.Add(request); return Acknowledge(request); })), restored);
            await online.FlushAsync("http://127.0.0.1:5080", credential);
            Assert.Empty(restored.GetPending());
            var sent = Assert.Single(requests);
            Assert.Equal("/api/agent/v1/events", sent.RequestUri!.AbsolutePath);
            Assert.Equal("WorkControl", sent.Headers.Authorization!.Scheme);
            Assert.Equal($"{credential.KeyId}.{credential.Secret}", sent.Headers.Authorization.Parameter);
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(databasePath)) File.Delete(databasePath); }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(responseFactory(request));
    }

    [Fact]
    public async Task Samples_are_saved_while_an_earlier_delivery_is_waiting_for_server()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-sampling-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize();
            var coordinator = new ActivityCaptureCoordinator(store);
            var handler = new PausedFirstRequestHandler();
            using var http = new HttpClient(handler);
            var dispatcher = new AgentEventDispatcher(http, store);
            var start = DateTimeOffset.UtcNow;
            var samples = Enumerable.Range(0, 3).Select(i => new AgentControlEvent(Guid.NewGuid(), "test", "activity.status", start.AddSeconds(i * 30), "{}")).ToArray();

            Assert.True(coordinator.QueueAndTryBeginDelivery(samples[0]));
            var sending = dispatcher.FlushAsync("http://localhost:5080", new(Guid.NewGuid(), "test"));
            await handler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(coordinator.QueueAndTryBeginDelivery(samples[1]));
            Assert.False(coordinator.QueueAndTryBeginDelivery(samples[2]));
            Assert.Equal(samples.Select(s => s.EventId), store.GetPending().Select(s => s.EventId));

            handler.ReleaseRequest.TrySetResult();
            await sending.WaitAsync(TimeSpan.FromSeconds(10));
            coordinator.Complete();
            Assert.False(coordinator.IsBusy);
            Assert.Empty(store.GetPending());
            Assert.Equal(samples.Select(s => s.EventId), handler.ReceivedIds);
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }

    private sealed class PausedFirstRequestHandler : HttpMessageHandler
    {
        public TaskCompletionSource RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<Guid> ReceivedIds { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var payload = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            ReceivedIds.Add(payload.RootElement.GetProperty("eventId").GetGuid());
            if (ReceivedIds.Count == 1)
            {
                RequestStarted.TrySetResult();
                await ReleaseRequest.Task.WaitAsync(cancellationToken);
            }
            return Acknowledge(request);
        }
    }

    [Fact]
    public async Task Bounded_queue_batches_survive_interruption_and_resume_without_losing_events()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-batches-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize(); var start = DateTimeOffset.UtcNow.AddDays(-1);
            var events = Enumerable.Range(0, 600).Select(i => new AgentControlEvent(Guid.NewGuid(), "synthetic", "activity.status", start.AddSeconds(i), "{}")).ToArray();
            foreach (var item in events) store.Enqueue(item);
            Assert.Equal(600, store.GetPendingCount()); Assert.Equal(256, store.GetPending(256).Count);
            var calls = 0;
            using (var broken = new HttpClient(new StubHttpHandler(request => ++calls == 258 ? throw new HttpRequestException("synthetic outage") : Acknowledge(request))))
                await Assert.ThrowsAsync<HttpRequestException>(() => new AgentEventDispatcher(broken, store).FlushAsync("http://localhost:5080", new(Guid.NewGuid(), "synthetic")));
            Assert.Equal(343, store.GetPendingCount());
            var restarted = new LocalEventStore(path); restarted.Initialize();
            Assert.Equal(events.Skip(257).Select(e => e.EventId), restarted.GetPending().Select(e => e.EventId));
            using var online = new HttpClient(new StubHttpHandler(Acknowledge));
            await new AgentEventDispatcher(online, restarted).FlushAsync("http://localhost:5080", new(Guid.NewGuid(), "synthetic"));
            Assert.Equal(0, restarted.GetPendingCount());
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }

    private static HttpResponseMessage Acknowledge(HttpRequestMessage request)
    {
        using var payload = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        var id = payload.RootElement.GetProperty("eventId").GetGuid();
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(new { eventId = id, duplicate = false, receivedAtUtc = DateTimeOffset.UtcNow }) };
    }

    [Fact]
    public async Task WrongReceiptDoesNotDeleteQueuedEvent()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-receipt-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize();
            var item = new AgentControlEvent(Guid.NewGuid(), "test", "activity.status", DateTimeOffset.UtcNow, "{}");
            store.Enqueue(item);
            var client = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(new { eventId = Guid.NewGuid(), duplicate = false, receivedAtUtc = DateTimeOffset.UtcNow }) }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => new AgentEventDispatcher(client, store).FlushAsync("http://localhost:5080", new AgentCredential(Guid.NewGuid(), "secret")));
            Assert.Equal(item.EventId, Assert.Single(store.GetPending()).EventId);
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Confirming_older_answer_does_not_remove_newer_unsent_answer()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-answer-newer-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize();
            var now = DateTimeOffset.UtcNow;
            var answer = new IdlePeriod(Guid.NewGuid(), Guid.NewGuid(), "test", "real", now.AddMinutes(-6), now, true, now, now, "answered", "Первый ответ");
            store.SaveIdlePeriod(answer, now);
            var first = Assert.Single(store.GetPending());
            store.SaveIdlePeriod(answer with { Text = "Другой ответ" }, now.AddSeconds(1));
            store.Remove(first.EventId);
            Assert.Single(store.GetPending());
            using var check = new SqliteConnection($"Data Source={path}"); check.Open(); using var sql = check.CreateCommand();
            sql.CommandText = "SELECT COUNT(*) FROM IdlePeriods WHERE Status='answered';";
            Assert.Equal(1L, sql.ExecuteScalar());
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Confirmed_answer_is_removed_even_when_other_events_are_still_pending()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-answer-backlog-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize();
            var now = DateTimeOffset.UtcNow;
            var answered = new IdlePeriod(Guid.NewGuid(), Guid.NewGuid(), "test", "real", now.AddMinutes(-6), now, true, now, now, "answered", "Тестовое пояснение");
            var pending = new IdlePeriod(Guid.NewGuid(), Guid.NewGuid(), "test", "real", now.AddMinutes(-7), null, true, null, null, "pending", null);
            store.SaveIdlePeriod(answered, now);
            store.SaveIdlePeriod(pending, now.AddSeconds(1));
            var sent = store.GetPending().Single(e => e.PayloadJson.Contains(answered.IdlePeriodId.ToString(), StringComparison.OrdinalIgnoreCase));
            store.Remove(sent.EventId);
            Assert.Single(store.GetPending());
            Assert.Equal(pending.IdlePeriodId, store.GetPendingIdlePeriod()!.IdlePeriodId);
            using var check = new SqliteConnection($"Data Source={path}"); check.Open(); using var sql = check.CreateCommand();
            sql.CommandText = "SELECT COUNT(*) FROM IdlePeriods WHERE Status='answered';";
            Assert.Equal(0L, sql.ExecuteScalar());
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task AnswerIsRetainedOfflineAndRemovedAfterConfirmedDelivery()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-answer-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize();
            var now = DateTimeOffset.UtcNow;
            var period = new IdlePeriod(Guid.NewGuid(), Guid.NewGuid(), "test", "real", now.AddMinutes(-6), now, true, now, now, "answered", "Тестовое пояснение");
            store.SaveIdlePeriod(period, now);
            using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                connection.Open(); using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM IdlePeriods WHERE Status='answered';";
                Assert.Equal(1L, command.ExecuteScalar());
            }
            var reopened = new LocalEventStore(path); reopened.Initialize();
            Assert.Single(reopened.GetPending());
            using var client = new HttpClient(new StubHttpHandler(Acknowledge));
            await new AgentEventDispatcher(client, reopened).FlushAsync("http://localhost:5080", new AgentCredential(Guid.NewGuid(), "secret"));
            Assert.Empty(reopened.GetPending());
            using var check = new SqliteConnection($"Data Source={path}"); check.Open(); using var sql = check.CreateCommand();
            sql.CommandText = "SELECT COUNT(*) FROM IdlePeriods WHERE Status='answered';";
            Assert.Equal(0L, sql.ExecuteScalar());
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }

    [Theory]
    [InlineData("system.suspend", "{}")]
    [InlineData("idle.explanation", "{\"text\":\"Тестовый ответ\"}")]
    public async Task Events_survive_offline_queue_and_restart(string eventType, string payload)
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-markers-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize();
            var marker = new AgentControlEvent(Guid.NewGuid(), "test", eventType, DateTimeOffset.UtcNow, payload);
            var credential = new AgentCredential(Guid.NewGuid(), "secret");
            var offline = new AgentEventDispatcher(new HttpClient(new StubHttpHandler(_ => throw new HttpRequestException("offline"))), store);
            await Assert.ThrowsAsync<HttpRequestException>(() => offline.QueueAndSendAsync("http://localhost:5080", credential, marker));
            var reopened = new LocalEventStore(path); reopened.Initialize();
            var pending = Assert.Single(reopened.GetPending());
            Assert.Equal(eventType, pending.EventType);
            Assert.Equal(payload, pending.PayloadJson);
            var delivered = new AgentEventDispatcher(new HttpClient(new StubHttpHandler(Acknowledge)), reopened);
            await delivered.FlushAsync("http://localhost:5080", credential);
            Assert.Empty(reopened.GetPending());
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Idle_period_and_its_status_survive_restart_and_queue_recovery()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-period-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize();
            var start = DateTimeOffset.UtcNow.AddMinutes(-6);
            var period = new IdlePeriod(Guid.NewGuid(), Guid.NewGuid(), "test", "real", start, null, true, null, null, "pending", null);
            store.SaveIdlePeriod(period, DateTimeOffset.UtcNow);
            var reopened = new LocalEventStore(path); reopened.Initialize();
            Assert.Equal(period.IdlePeriodId, reopened.GetPendingIdlePeriod()!.IdlePeriodId);
            Assert.Throws<InvalidOperationException>(() => reopened.SaveIdlePeriod(period with { Status = "answered", Text = " ", AnsweredAtUtc = DateTimeOffset.UtcNow }, DateTimeOffset.UtcNow));
            Assert.Equal(period.IdlePeriodId, reopened.GetPendingIdlePeriod()!.IdlePeriodId);
            var answered = period with { EndUtc = DateTimeOffset.UtcNow, ShownAtUtc = DateTimeOffset.UtcNow, AnsweredAtUtc = DateTimeOffset.UtcNow, Status = "answered", Text = "Тест" };
            reopened.SaveIdlePeriod(answered, DateTimeOffset.UtcNow);
            Assert.Null(reopened.GetPendingIdlePeriod());
            Assert.Equal(2, reopened.GetPending().Count(x => x.EventType == "idle.period"));
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Failed_answer_write_rolls_back_state_and_preserves_pending_question()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-write-failure-{Guid.NewGuid():N}.db");
        try
        {
            var store = new LocalEventStore(path); store.Initialize();
            var now = DateTimeOffset.UtcNow;
            var period = new IdlePeriod(Guid.NewGuid(), Guid.NewGuid(), "test", "real", now.AddMinutes(-6), now, true, now, null, "pending", null);
            store.SaveIdlePeriod(period, now);
            using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                connection.Open(); using var command = connection.CreateCommand();
                command.CommandText = "CREATE TRIGGER fail_queue BEFORE INSERT ON PendingEvents BEGIN SELECT RAISE(ABORT, 'simulated failure'); END;";
                command.ExecuteNonQuery();
            }
            var answered = period with { Status = "answered", Text = "Тест", AnsweredAtUtc = now.AddSeconds(1) };
            Assert.Throws<SqliteException>(() => store.SaveIdlePeriod(answered, now.AddSeconds(1)));
            var reopened = new LocalEventStore(path); reopened.Initialize();
            Assert.Equal(period.IdlePeriodId, reopened.GetPendingIdlePeriod()!.IdlePeriodId);
            Assert.Single(reopened.GetPending());
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Existing_queue_is_preserved_when_idle_period_storage_is_added()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-old-queue-{Guid.NewGuid():N}.db");
        var id = Guid.NewGuid();
        try
        {
            using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                connection.Open(); using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE PendingEvents (EventId TEXT PRIMARY KEY, AgentId TEXT NOT NULL, EventType TEXT NOT NULL, OccurredAtUtc TEXT NOT NULL, PayloadJson TEXT NOT NULL); INSERT INTO PendingEvents VALUES ($id, 'test', 'activity.status', '2026-01-01T00:00:00+00:00', '{}');";
                command.Parameters.AddWithValue("$id", id.ToString()); command.ExecuteNonQuery();
            }
            var store = new LocalEventStore(path); store.Initialize();
            Assert.Equal(id, Assert.Single(store.GetPending()).EventId);
            Assert.Null(store.GetPendingIdlePeriod());
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }
}

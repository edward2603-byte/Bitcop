using System.Net;
using Microsoft.Data.Sqlite;
using WorkControl.Agent;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class AgentBehaviorTests
{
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
            var online = new AgentEventDispatcher(new HttpClient(new StubHttpHandler(request => { requests.Add(request); return new HttpResponseMessage(HttpStatusCode.OK); })), restored);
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
            var delivered = new AgentEventDispatcher(new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), reopened);
            await delivered.FlushAsync("http://localhost:5080", credential);
            Assert.Empty(reopened.GetPending());
        }
        finally { SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }
}

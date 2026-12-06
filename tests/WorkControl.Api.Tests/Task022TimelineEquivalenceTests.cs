using System.Text.Json;
using WorkControl.Api.Domain;
using WorkControl.Api.Modules.Telemetry;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class Task022TimelineEquivalenceTests
{
    [Fact]
    public void Actual_baseline_matches_with_invalid_payloads_duplicate_instants_offsets_and_lifecycle()
    {
        var random = new Random(22006);
        var session = Guid.Parse("00000000-0000-0000-0000-000000000022");
        string Payload(string state, string mode) => JsonSerializer.Serialize(new { state, testMode = mode, sessionId = session });
        string[] payloads = ["", "{", "null", "[]", "42", "{\"state\":3}", "{\"state\":\"active\"}",
            "{\"state\":\"idle\",\"sessionId\":null}", "{\"state\":\"idle\",\"sessionId\":\"00000000-0000-0000-0000-000000000000\"}",
            "{\"state\":\"active\",\"testMode\":false}", Payload("active", "real"), Payload("idle", "real"),
            Payload("active", "synthetic"), Payload("idle", "local"), Payload("unknown", "real"), Payload("active", "invalid")];
        string[] types = ["activity.status", "activity.status", "activity.status", "agent.start", "agent.stop",
            "system.lock", "system.unlock", "system.suspend", "system.resume", "delivery.unavailable", "delivery.restored"];
        foreach (var hours in new[] { 0, 8, 23, 24, 25 })
        {
            var start = DateTimeOffset.Parse("2026-03-29T00:00:00+05:00");
            var end = start.AddHours(hours);
            for (var run = 0; run < 20; run++)
            {
                var events = new List<AgentEvent>();
                for (var i = 0; i < 400; i++)
                {
                    // Repeated instants and unsorted late arrivals, including evidence outside the selected day.
                    var at = start.AddSeconds(random.Next(-20, 3020) * 30).AddTicks(i % 3 == 0 ? 1234567 : 0)
                        .ToOffset(TimeSpan.FromHours(random.Next(-5, 6)));
                    events.Add(new AgentEvent { EventType = types[random.Next(types.Length)], OccurredAtUtc = at,
                        PayloadJson = payloads[random.Next(payloads.Length)] });
                }
                var expected = Task022BaselineTimeline.Build(events, start, end, 90);
                var actual = ActivityTimeline.Build(events, start, end, 90);
                Assert.Equal(expected.StartUtc, actual.StartUtc); Assert.Equal(expected.EndUtc, actual.EndUtc);
                Assert.Equal(expected.Segments, actual.Segments); Assert.Equal(expected.Markers, actual.Markers);
                Assert.Equal(Task022BaselineMetrics.FromTimeline(events, expected), ActivityMetrics.FromTimeline(events, actual));
            }
        }
    }
}

using System.Diagnostics;
using System.Text.Json;
using WorkControl.Api.Domain;
using WorkControl.Api.Modules.Telemetry;
using Xunit;
using Xunit.Abstractions;

namespace WorkControl.Api.Tests;

public sealed class Task022TimelineBenchmarks(ITestOutputHelper output)
{
    [Fact]
    public void Dense_day_matches_actual_baseline_and_reports_100_warm_measurements()
    {
        var start = DateTimeOffset.Parse("2026-01-02T00:00:00Z"); var end = start.AddDays(1);
        var session = Guid.Parse("00000000-0000-0000-0000-000000000022");
        var samples = Enumerable.Range(0, 2880).Select(i => new AgentEvent
        {
            Id = Guid.NewGuid(), EventId = Guid.NewGuid(), EventType = "activity.status", OccurredAtUtc = start.AddSeconds(i * 30),
            PayloadJson = JsonSerializer.Serialize(new { state = i % 60 < 50 ? "active" : "idle", idleSeconds = i % 60 < 50 ? 0 : 90, sessionId = session, testMode = "real" })
        }).ToArray();
        TimelineResponse Before() => Task022BaselineTimeline.Build(samples, start, end, 90);
        TimelineResponse After() => ActivityTimeline.Build(samples, start, end, 90);
        var expected = Before(); var actual = After();
        Assert.Equal(expected.Segments, actual.Segments); Assert.Equal(expected.Markers, actual.Markers);
        Assert.Equal(Task022BaselineMetrics.FromTimeline(samples, expected), ActivityMetrics.FromTimeline(samples, actual));
        for (var i = 0; i < 5; i++) { Before(); After(); }
        var before = new double[100]; var after = new double[100];
        long allocatedBefore = 0, allocatedAfter = 0;
        for (var i = 0; i < 100; i++)
        {
            // Alternate order to reduce systematic first/second-position bias.
            if (i % 2 == 0) { Measure(Before, before, i, ref allocatedBefore); Measure(After, after, i, ref allocatedAfter); }
            else { Measure(After, after, i, ref allocatedAfter); Measure(Before, before, i, ref allocatedBefore); }
        }
        Array.Sort(before); Array.Sort(after);
        output.WriteLine($"2880 real-density synthetic samples; 100 warm runs. Before median={before[49]:F3}ms p95={before[94]:F3}ms allocation/run={allocatedBefore / 100}; After median={after[49]:F3}ms p95={after[94]:F3}ms allocation/run={allocatedAfter / 100}");
    }

    [Fact]
    public void Summary_reduction_matches_baseline_without_materializing_timestamp_array()
    {
        var start = DateTimeOffset.Parse("2026-01-02T00:00:00Z"); var end = start.AddDays(1);
        var samples = Enumerable.Range(0, 2880).Select(i => new AgentEvent
        {
            EventType = "activity.status", OccurredAtUtc = start.AddSeconds(i * 30), PayloadJson = "{\"state\":\"active\"}"
        }).Reverse().ToArray();
        var timeline = ActivityTimeline.Build(samples, start, end, 90);
        ActivitySummary Before() => Task022BaselineMetrics.FromTimeline(samples, timeline);
        ActivitySummary After() => ActivityMetrics.FromTimeline(samples, timeline);
        Assert.Equal(Before(), After());
        Assert.Equal(Task022BaselineMetrics.FromTimeline([], timeline), ActivityMetrics.FromTimeline([], timeline));
        for (var i = 0; i < 10; i++) { Before(); After(); }
        var before = new double[200]; var after = new double[200]; long allocatedBefore = 0, allocatedAfter = 0;
        for (var i = 0; i < 200; i++)
        {
            if (i % 2 == 0) { Measure(Before, before, i, ref allocatedBefore); Measure(After, after, i, ref allocatedAfter); }
            else { Measure(After, after, i, ref allocatedAfter); Measure(Before, before, i, ref allocatedBefore); }
        }
        Array.Sort(before); Array.Sort(after);
        output.WriteLine($"Summary only, 2880 samples, 200 warm runs. Before median={before[99]:F4}ms p95={before[189]:F4}ms allocation/run={allocatedBefore / 200}; After median={after[99]:F4}ms p95={after[189]:F4}ms allocation/run={allocatedAfter / 200}");
    }

    private static void Measure<T>(Func<T> calculate, double[] times, int index, ref long allocated)
    {
        var bytes = GC.GetAllocatedBytesForCurrentThread(); var watch = Stopwatch.StartNew();
        calculate(); watch.Stop();
        allocated += GC.GetAllocatedBytesForCurrentThread() - bytes; times[index] = watch.Elapsed.TotalMilliseconds;
    }
}

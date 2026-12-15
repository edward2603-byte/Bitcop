using WorkControl.Api.Domain;
using WorkControl.Api.Modules.Telemetry;
using Xunit;

namespace WorkControl.Api.Tests;

public class ActivityMetricsTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static AgentEvent Signal(int second, string payload) => new()
    {
        EventType = "activity.status", EventId = Guid.NewGuid(), OccurredAtUtc = Start.AddSeconds(second),
        ReceivedAtUtc = Start.AddSeconds(second), PayloadJson = payload
    };
    private const string Active = "{\"state\":\"active\"}";
    private const string Idle = "{\"state\":\"idle\"}";

    [Fact]
    public void Three_minute_samples_are_estimated_without_reinterpreting_legacy_history()
    {
        const string current = "{\"state\":\"active\",\"sampleIntervalSeconds\":180}";
        var old = ActivityMetrics.GetActivitySummary([Signal(0, Active), Signal(180, Active)], Start, Start.AddSeconds(180), 90);
        var updated = ActivityMetrics.GetActivitySummary([Signal(0, current), Signal(180, current)], Start, Start.AddSeconds(180), 90);
        var mixed = ActivityMetrics.GetActivitySummary([Signal(0, Active), Signal(180, current)], Start, Start.AddSeconds(180), 90);
        var idle = ActivityMetrics.GetActivitySummary([Signal(0, "{\"state\":\"idle\",\"sampleIntervalSeconds\":180}"), Signal(180, "{\"state\":\"idle\",\"sampleIntervalSeconds\":180}")], Start, Start.AddSeconds(180), 90);
        Assert.Equal(0, old.ActiveSeconds);
        Assert.Equal(180, updated.ActiveSeconds);
        Assert.Equal(180, idle.IdleSeconds);
        Assert.Equal(0, mixed.ActiveSeconds);
        var atLimit = ActivityMetrics.GetActivitySummary([Signal(0, current), Signal(270, current)], Start, Start.AddSeconds(270), 90);
        Assert.Equal(270, atLimit.ActiveSeconds);
        var tooLong = ActivityMetrics.GetActivitySummary([Signal(0, current), Signal(271, current)], Start, Start.AddSeconds(271), 90);
        Assert.Equal(0, tooLong.ActiveSeconds);
    }

    [Fact]
    public void Unrecognized_interval_does_not_extend_observation_gap()
    {
        const string invalid = "{\"state\":\"active\",\"sampleIntervalSeconds\":99999}";
        var summary = ActivityMetrics.GetActivitySummary([Signal(0, invalid), Signal(180, invalid)], Start, Start.AddSeconds(180), 90);
        Assert.Equal(0, summary.ActiveSeconds);
    }

    [Theory]
    [InlineData(13 * 3600)] [InlineData(18 * 3600 + 30 * 60)]
    public void Activity_is_not_filtered_by_lunch_or_evening(int second)
    {
        var result = ActivityMetrics.GetActivitySummary([Signal(second, Active), Signal(second + 30, Active)], Start, Start.AddDays(1), 90);
        Assert.Equal(30, result.ActiveSeconds);
        Assert.Equal(86400, result.ActiveSeconds + result.IdleSeconds + result.UnknownSeconds);
    }

    [Fact]
    public void Activity_on_weekend_is_not_filtered()
    {
        var sunday = DateTimeOffset.Parse("2026-12-06T00:00:00Z");
        var first = Signal(0, Active); first.OccurredAtUtc = sunday.AddHours(10);
        var second = Signal(0, Active); second.OccurredAtUtc = sunday.AddHours(10).AddSeconds(30);
        Assert.Equal(30, ActivityMetrics.GetActivitySummary([first, second], sunday, sunday.AddDays(1), 90).ActiveSeconds);
    }

    [Theory]
    [InlineData("system.lock", "system.unlock", 720)]
    [InlineData("system.suspend", "system.resume", 7200)]
    public void Paired_observed_boundaries_are_inactive(string begin, string finish, int seconds)
    {
        var id = Guid.NewGuid(); var payload = $"{{\"sessionId\":\"{id:D}\",\"testMode\":\"real\"}}";
        var a = Signal(0, payload); a.EventType = begin;
        var b = Signal(seconds, payload); b.EventType = finish;
        var result = ActivityMetrics.GetActivitySummary([a, b], Start, Start.AddSeconds(seconds), 90);
        Assert.Equal(seconds, result.IdleSeconds); Assert.Equal(0, result.UnknownSeconds);
    }

    [Fact]
    public void Confirmed_sleep_across_lunch_counts_two_hours_as_inactivity()
    {
        var id = Guid.NewGuid(); var payload = $"{{\"sessionId\":\"{id:D}\",\"testMode\":\"real\"}}";
        var begin = Signal(13 * 3600 + 15 * 60, payload); begin.EventType = "system.suspend";
        var end = Signal(15 * 3600 + 15 * 60, payload); end.EventType = "system.resume";
        var result = ActivityMetrics.GetActivitySummary([begin, end], Start, Start.AddDays(1), 90);
        Assert.Equal(7200, result.IdleSeconds); Assert.Equal(86400, result.IdleSeconds + result.ActiveSeconds + result.UnknownSeconds);
    }

    [Fact]
    public void Unpaired_or_contradictory_boundaries_remain_unknown()
    {
        var id = Guid.NewGuid(); var payload = $"{{\"sessionId\":\"{id:D}\",\"testMode\":\"real\"}}";
        var a = Signal(0, payload); a.EventType = "system.suspend";
        var b = Signal(7200, payload); b.EventType = "system.resume";
        Assert.Equal(7200, ActivityMetrics.GetActivitySummary([a], Start, Start.AddSeconds(7200), 90).UnknownSeconds);
        var contradictory = Signal(3600, $"{{\"state\":\"active\",\"sessionId\":\"{id:D}\",\"testMode\":\"real\"}}");
        Assert.Equal(7200, ActivityMetrics.GetActivitySummary([a, contradictory, b], Start, Start.AddSeconds(7200), 90).UnknownSeconds);
        b.PayloadJson = $"{{\"sessionId\":\"{Guid.NewGuid():D}\",\"testMode\":\"real\"}}";
        Assert.Equal(7200, ActivityMetrics.GetActivitySummary([a, b], Start, Start.AddSeconds(7200), 90).UnknownSeconds);
    }

    [Fact]
    public void Empty_and_single_signal_never_infer_time()
    {
        var empty = ActivityMetrics.GetActivitySummary([], Start, Start.AddSeconds(120), 90);
        Assert.Equal(120, empty.UnknownSeconds); Assert.Equal(0, empty.ObservedSeconds); Assert.Null(empty.FirstSignalUtc);
        var one = ActivityMetrics.GetActivitySummary([Signal(30, Active)], Start, Start.AddSeconds(120), 90);
        Assert.Equal(120, one.UnknownSeconds); Assert.Equal(0, one.ActiveSeconds); Assert.Equal(Start.AddSeconds(30), one.LastSignalUtc);
    }

    [Fact]
    public void Transitions_long_gaps_and_unbounded_tail_are_unknown()
    {
        var events = new[] { Signal(10, Active), Signal(40, Active), Signal(70, Idle), Signal(100, Idle), Signal(250, Idle) };
        var result = ActivityMetrics.GetActivitySummary(events, Start, Start.AddSeconds(300), 90);
        Assert.Equal(30, result.ActiveSeconds); Assert.Equal(30, result.IdleSeconds);
        Assert.Equal(240, result.UnknownSeconds); Assert.Equal(60, result.ObservedSeconds);
    }

    [Fact]
    public void Invalid_conflicting_and_mixed_mode_samples_are_unknown()
    {
        var events = new[] { Signal(0, Active), Signal(30, "{\"state\":42}"), Signal(60, Idle), Signal(60, Active),
            Signal(90, "{\"state\":\"active\",\"testMode\":\"real\"}"), Signal(120, "{\"state\":\"active\",\"testMode\":\"synthetic\"}") };
        var result = ActivityMetrics.GetActivitySummary(events, Start, Start.AddSeconds(150), 90);
        Assert.Equal(0, result.ObservedSeconds); Assert.Equal(150, result.UnknownSeconds);
    }

    [Fact]
    public void Clips_at_day_boundary_and_ignores_future_signals()
    {
        var result = ActivityMetrics.GetActivitySummary([Signal(-20, Active), Signal(10, Active), Signal(40, Active), Signal(200, Active)], Start, Start.AddSeconds(60), 90);
        Assert.Equal(30, result.ActiveSeconds); Assert.Equal(30, result.UnknownSeconds);
        Assert.Equal(Start.AddSeconds(10), result.FirstSignalUtc); Assert.Equal(Start.AddSeconds(40), result.LastSignalUtc);
    }

    [Fact]
    public void Delayed_or_future_samples_do_not_report_current_activity()
    {
        var old = Signal(10, Active); old.ReceivedAtUtc = Start.AddSeconds(200);
        var fresh = Signal(190, Idle); fresh.ReceivedAtUtc = Start.AddSeconds(190);
        var future = Signal(201, Active);
        Assert.Equal("Неактивен", ActivityMetrics.GetActivityState([old, fresh, future], Start.AddSeconds(200), 90));
        Assert.Equal("Нет данных", ActivityMetrics.GetActivityState([old, future], Start.AddSeconds(200), 90));
    }

    [Fact]
    public void Restart_between_close_signals_does_not_create_an_estimated_interval()
    {
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        string Payload(Guid id) => $"{{\"state\":\"active\",\"testMode\":\"real\",\"sessionId\":\"{id:D}\"}}";
        var events = new[] { Signal(0, Payload(first)), Signal(30, Payload(first)), Signal(45, Payload(second)), Signal(75, Payload(second)) };
        var result = ActivityMetrics.GetActivitySummary(events, Start, Start.AddSeconds(90), 90);
        Assert.Equal(60, result.ActiveSeconds);
        Assert.Equal(30, result.UnknownSeconds);
    }

    [Fact]
    public void Eleven_second_gap_between_sessions_is_not_activity()
    {
        string Payload(Guid id) => $"{{\"state\":\"active\",\"testMode\":\"real\",\"sessionId\":\"{id:D}\"}}";
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        var timeline = ActivityTimeline.Build([Signal(0, Payload(first)), Signal(30, Payload(first)), Signal(41, Payload(second)), Signal(71, Payload(second))], Start, Start.AddSeconds(71), 90);
        Assert.Contains(timeline.Segments, s => s.Kind == "unknown" && s.StartUtc == Start.AddSeconds(30) && s.EndUtc == Start.AddSeconds(41));
        var summary = ActivityMetrics.GetActivitySummary([Signal(0, Payload(first)), Signal(30, Payload(first)), Signal(41, Payload(second)), Signal(71, Payload(second))], Start, Start.AddSeconds(71), 90);
        Assert.Equal(60, summary.ActiveSeconds); Assert.Equal(11, summary.UnknownSeconds);
    }

    [Fact]
    public void Missing_or_invalid_session_does_not_join_new_session()
    {
        var payload = $"{{\"state\":\"idle\",\"sessionId\":\"{Guid.NewGuid():D}\"}}";
        var invalid = "{\"state\":\"idle\",\"sessionId\":\"not-a-guid\"}";
        var result = ActivityMetrics.GetActivitySummary([Signal(0, Idle), Signal(30, payload), Signal(60, invalid)], Start, Start.AddSeconds(90), 90);
        Assert.Equal(0, result.ObservedSeconds); Assert.Equal(90, result.UnknownSeconds);
    }

    [Theory]
    [InlineData("system.lock")] [InlineData("system.unlock")] [InlineData("system.suspend")]
    [InlineData("system.resume")] [InlineData("agent.stop")] [InlineData("agent.start")]
    public void Lifecycle_event_breaks_interpolation_and_is_shown_as_marker(string kind)
    {
        var marker = Signal(15, "{}"); marker.EventType = kind;
        var events = new[] { Signal(0, Active), marker, Signal(30, Active) };
        var timeline = ActivityTimeline.Build(events, Start, Start.AddSeconds(60), 90);
        var segment = Assert.Single(timeline.Segments);
        Assert.Equal("unknown", segment.Kind);
        Assert.Contains(timeline.Markers, x => x.Kind == kind && x.TimeUtc == Start.AddSeconds(15));
        var summary = ActivityMetrics.GetActivitySummary(events, Start, Start.AddSeconds(60), 90);
        Assert.Equal(60, summary.UnknownSeconds); Assert.Equal(0, summary.ActiveSeconds);
    }

    [Theory]
    [InlineData("delivery.unavailable")] [InlineData("delivery.restored")]
    public void Delivery_markers_do_not_interrupt_observations(string kind)
    {
        var marker = Signal(15, "{}"); marker.EventType = kind;
        var result = ActivityMetrics.GetActivitySummary([Signal(0, Active), marker, Signal(30, Active)], Start, Start.AddSeconds(60), 90);
        Assert.Equal(30, result.ActiveSeconds);
        Assert.Equal(30, result.UnknownSeconds);
    }

    [Fact]
    public void Lock_marker_makes_previous_activity_stale()
    {
        var marker = Signal(15, "{}"); marker.EventType = "system.lock";
        Assert.Equal("Нет данных", ActivityMetrics.GetActivityState([Signal(0, Active), marker], Start.AddSeconds(20), 90));
        Assert.Equal("Активен", ActivityMetrics.GetActivityState([Signal(0, Active), marker, Signal(30, Active)], Start.AddSeconds(40), 90));
    }

    [Fact]
    public void Marker_at_same_timestamp_as_sample_is_not_assumed_ordered()
    {
        var marker = Signal(0, "{}"); marker.EventType = "system.lock";
        var result = ActivityMetrics.GetActivitySummary([Signal(0, Active), marker, Signal(30, Active)], Start, Start.AddSeconds(30), 90);
        Assert.Equal(0, result.ActiveSeconds); Assert.Equal(30, result.UnknownSeconds);
    }
}

using System.Text.Json;
using WorkControl.Api.Domain;

namespace WorkControl.Api.Modules.Telemetry;

public sealed record TimelineSegment(DateTimeOffset StartUtc, DateTimeOffset EndUtc, string Kind);
public sealed record TimelineMarker(DateTimeOffset TimeUtc, string Kind);
public sealed record TimelineResponse(DateTimeOffset StartUtc, DateTimeOffset EndUtc, IReadOnlyList<TimelineSegment> Segments, IReadOnlyList<TimelineMarker> Markers);

public static class ActivityTimeline
{
    private static readonly HashSet<string> Lifecycle = ["agent.start", "agent.stop", "system.lock", "system.unlock", "system.suspend", "system.resume", "delivery.unavailable", "delivery.restored"];

    public static TimelineResponse Build(IEnumerable<AgentEvent> events, DateTimeOffset start, DateTimeOffset end, int maxGapSeconds)
    {
        if (end < start || maxGapSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(end));
        var day = events.Where(x => x.OccurredAtUtc >= start && x.OccurredAtUtc <= end).ToList();
        var samples = day.Where(x => x.EventType == "activity.status").GroupBy(x => x.OccurredAtUtc).OrderBy(x => x.Key)
            .Select(g => new { Time = g.Key, Values = g.Select(x => ActivityMetrics.SampleState(x.PayloadJson)).Distinct().ToArray() })
            .Select(x => new { x.Time, State = x.Values.Length == 1 ? x.Values[0] : null }).ToList();
        var barriers = day.Where(x => Lifecycle.Contains(x.EventType)).Select(x => x.OccurredAtUtc).Order().ToList();
        var segments = new List<TimelineSegment>();
        void Add(DateTimeOffset from, DateTimeOffset to, string kind)
        {
            if (to <= from) return;
            if (segments.Count > 0 && segments[^1].Kind == kind && segments[^1].EndUtc == from)
                segments[^1] = segments[^1] with { EndUtc = to };
            else segments.Add(new TimelineSegment(from, to, kind));
        }
        var cursor = start;
        for (var i = 0; i + 1 < samples.Count; i++)
        {
            var a = samples[i]; var b = samples[i + 1];
            Add(cursor, a.Time, "unknown");
            var supported = a.State is not null && a.State == b.State && (b.Time - a.Time).TotalSeconds <= maxGapSeconds &&
                !barriers.Any(time => time >= a.Time && time <= b.Time);
            var kind = supported ? a.State!.StartsWith("active|", StringComparison.Ordinal) ? "active" : "idle" : "unknown";
            Add(a.Time, b.Time, kind);
            cursor = b.Time;
        }
        Add(cursor, end, "unknown");
        var markers = day.Where(x => Lifecycle.Contains(x.EventType)).Select(x => new TimelineMarker(x.OccurredAtUtc, x.EventType)).ToList();
        foreach (var group in day.Where(x => x.EventType == "activity.status").Select(x => new { Event = x, Session = ReadSession(x.PayloadJson) }).Where(x => x.Session is not null).GroupBy(x => x.Session))
        {
            var ordered = group.OrderBy(x => x.Event.OccurredAtUtc).ToList();
            markers.Add(new TimelineMarker(ordered[0].Event.OccurredAtUtc, "session.first-signal"));
            markers.Add(new TimelineMarker(ordered[^1].Event.OccurredAtUtc, "session.last-signal"));
        }
        return new TimelineResponse(start, end, segments, markers.OrderBy(x => x.TimeUtc).ToList());
    }

    private static string? ReadSession(string? payload)
    {
        try
        {
            using var json = JsonDocument.Parse(payload ?? "null");
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("sessionId", out var value) || value.ValueKind != JsonValueKind.String || !Guid.TryParse(value.GetString(), out var id) || id == Guid.Empty) return null;
            return id.ToString("D");
        }
        catch (JsonException) { return null; }
    }
}

using System.Text.Json;
using WorkControl.Api.Domain;

namespace WorkControl.Api.Modules.Telemetry;

public sealed record TimelineSegment(DateTimeOffset StartUtc, DateTimeOffset EndUtc, string Kind);
public sealed record TimelineMarker(DateTimeOffset TimeUtc, string Kind);
public sealed record TimelineResponse(DateTimeOffset StartUtc, DateTimeOffset EndUtc, IReadOnlyList<TimelineSegment> Segments, IReadOnlyList<TimelineMarker> Markers, IReadOnlyList<TimelineMarker>? ReferenceMarkers = null, string? TimeZone = null, DateTimeOffset? FullDayEndUtc = null);

public static class ActivityTimeline
{
    private static readonly HashSet<string> Lifecycle = ["agent.start", "agent.stop", "system.lock", "system.unlock", "system.suspend", "system.resume", "delivery.unavailable", "delivery.restored"];
    private static readonly HashSet<string> ObservationBarriers = ["agent.start", "agent.stop", "system.lock", "system.unlock", "system.suspend", "system.resume"];

    public static TimelineResponse Build(IEnumerable<AgentEvent> events, DateTimeOffset start, DateTimeOffset end, int maxGapSeconds)
    {
        if (end < start || maxGapSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(end));
        var all = events.ToList();
        var day = all.Where(x => x.OccurredAtUtc >= start && x.OccurredAtUtc <= end).ToList();
        // Reuse parsed states for both adjacent samples and lock-pair witnesses.
        // This cache lives only for this calculation, so late events need no invalidation.
        var parsedSamples = all.Where(x => x.EventType == "activity.status")
            .Select(x => new { Event = x, Sample = ActivityMetrics.Sample(x.PayloadJson) }).ToArray();
        var samples = parsedSamples.Where(x => x.Event.OccurredAtUtc >= start && x.Event.OccurredAtUtc <= end)
            .GroupBy(x => x.Event.OccurredAtUtc).OrderBy(x => x.Key)
            .Select(g => new { Time = g.Key, Values = g.Select(x => x.Sample.State).Distinct().ToArray(), ThreeMinute = g.All(x => x.Sample.IntervalSeconds == 180) })
            .Select(x => new { x.Time, State = x.Values.Length == 1 ? x.Values[0] : null, x.ThreeMinute }).ToList();
        var barriers = day.Where(x => ObservationBarriers.Contains(x.EventType)).Select(x => x.OccurredAtUtc).Order().ToList();
        var barrierIndex = 0;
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
            while (barrierIndex < barriers.Count && barriers[barrierIndex] < a.Time) barrierIndex++;
            Add(cursor, a.Time, "unknown");
            var allowedGap = a.ThreeMinute && b.ThreeMinute ? Math.Max(maxGapSeconds, 270) : maxGapSeconds;
            var supported = a.State is not null && a.State == b.State && (b.Time - a.Time).TotalSeconds <= allowedGap &&
                (barrierIndex == barriers.Count || barriers[barrierIndex] > b.Time);
            var kind = supported ? a.State!.StartsWith("active|", StringComparison.Ordinal) ? "active" : "idle" : "unknown";
            Add(a.Time, b.Time, kind);
            cursor = b.Time;
        }
        Add(cursor, end, "unknown");
        // Only pair explicit endpoints from the same observation session and mode.
        // Any conflicting signal or lifecycle marker invalidates the pair. Absence of
        // a marker is not evidence that the device slept or was locked.
        var ordered = all.Where(x => ObservationBarriers.Contains(x.EventType)).OrderBy(x => x.OccurredAtUtc).ToList();
        var activeTimes = parsedSamples.Where(x => x.Sample.State?.StartsWith("active|", StringComparison.Ordinal) == true)
            .Select(x => x.Event.OccurredAtUtc).Order().ToArray();
        var confirmed = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        for (var i = 0; i + 1 < ordered.Count; i++)
        {
            var a = ordered[i]; var b = ordered[i + 1];
            if (!((a.EventType == "system.lock" && b.EventType == "system.unlock") || (a.EventType == "system.suspend" && b.EventType == "system.resume"))) continue;
            var identity = ReadIdentity(a.PayloadJson);
            if (identity is null || identity != ReadIdentity(b.PayloadJson) || b.OccurredAtUtc <= a.OccurredAtUtc) continue;
            var activeIndex = Array.BinarySearch(activeTimes, a.OccurredAtUtc);
            if (activeIndex < 0) activeIndex = ~activeIndex;
            else while (activeIndex < activeTimes.Length && activeTimes[activeIndex] <= a.OccurredAtUtc) activeIndex++;
            if (activeIndex < activeTimes.Length && activeTimes[activeIndex] < b.OccurredAtUtc) continue;
            var from = a.OccurredAtUtc > start ? a.OccurredAtUtc : start;
            var to = b.OccurredAtUtc < end ? b.OccurredAtUtc : end;
            if (to > from) confirmed.Add((from, to));
        }
        var overlaid = new List<TimelineSegment>();
        var confirmedIndex = 0;
        foreach (var segment in segments)
        {
            var position = segment.StartUtc;
            while (confirmedIndex < confirmed.Count && confirmed[confirmedIndex].End <= segment.StartUtc) confirmedIndex++;
            for (var index = confirmedIndex; index < confirmed.Count && confirmed[index].Start < segment.EndUtc; index++)
            {
                var interval = confirmed[index];
                var from = interval.Start > position ? interval.Start : position;
                var to = interval.End < segment.EndUtc ? interval.End : segment.EndUtc;
                if (from > position) overlaid.Add(new(position, from, segment.Kind));
                if (to > from) overlaid.Add(new(from, to, segment.Kind == "unknown" ? "idle" : segment.Kind));
                if (to > position) position = to;
            }
            if (position < segment.EndUtc) overlaid.Add(new(position, segment.EndUtc, segment.Kind));
        }
        var markers = day.Where(x => Lifecycle.Contains(x.EventType)).Select(x => new TimelineMarker(x.OccurredAtUtc, x.EventType)).ToList();
        foreach (var group in day.Where(x => x.EventType == "activity.status").Select(x => new { Event = x, Session = ReadSession(x.PayloadJson) }).Where(x => x.Session is not null).GroupBy(x => x.Session))
        {
            var sessionEvents = group.OrderBy(x => x.Event.OccurredAtUtc).ToList();
            markers.Add(new TimelineMarker(sessionEvents[0].Event.OccurredAtUtc, "session.first-signal"));
            markers.Add(new TimelineMarker(sessionEvents[^1].Event.OccurredAtUtc, "session.last-signal"));
        }
        return new TimelineResponse(start, end, overlaid, markers.OrderBy(x => x.TimeUtc).ToList());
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

    private static string? ReadIdentity(string? payload)
    {
        var session = ReadSession(payload);
        if (session is null) return null;
        try
        {
            using var json = JsonDocument.Parse(payload!);
            if (!json.RootElement.TryGetProperty("testMode", out var mode) || mode.ValueKind != JsonValueKind.String || mode.GetString() is not ("real" or "local" or "synthetic")) return null;
            return session + "|" + mode.GetString();
        }
        catch (JsonException) { return null; }
    }
}

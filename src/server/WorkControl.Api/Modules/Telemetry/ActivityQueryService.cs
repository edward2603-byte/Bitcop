using Microsoft.EntityFrameworkCore;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;

namespace WorkControl.Api.Modules.Telemetry;

// Device IDs must come from the already authorized device query, never directly
// from an untrusted request. No cross-request cache: late events are visible at once.
public sealed class ActivityQueryService(WorkControlDbContext db)
{
    private static readonly string[] Barriers = ["agent.start", "agent.stop", "system.lock", "system.unlock", "system.suspend", "system.resume"];
    private static readonly string[] TimelineTypes = ["activity.status", "agent.start", "agent.stop", "system.lock", "system.unlock", "system.suspend", "system.resume", "delivery.unavailable", "delivery.restored"];

    public async Task<Dictionary<Guid, List<AgentEvent>>> LoadAsync(Guid[] ids, ActivityDay day, DateTimeOffset now,
        int freshnessSeconds, CancellationToken ct)
    {
        var result = ids.ToDictionary(id => id, _ => new List<AgentEvent>());
        if (ids.Length == 0) return result;
        var start = day.Start.UtcTicks; var end = day.End.UtcTicks;
        var recentStart = now.AddSeconds(-freshnessSeconds).UtcTicks; var recentEnd = now.UtcTicks;
        var source = db.AgentEvents.AsNoTracking().Where(e => ids.Contains(e.DeviceId));
        var items = await source.Where(e => TimelineTypes.Contains(e.EventType) &&
            ((e.OccurredAtTicks >= start && e.OccurredAtTicks <= end) ||
             (e.OccurredAtTicks >= recentStart && e.OccurredAtTicks <= recentEnd))).ToListAsync(ct);
        // All markers tied at the closest time are retained: inventing a unique
        // lock/unlock pair would change the historical ambiguity rules.
        var boundaries = await source.Where(e => Barriers.Contains(e.EventType) &&
            ((e.OccurredAtTicks < start && !db.AgentEvents.Any(other => other.DeviceId == e.DeviceId &&
                Barriers.Contains(other.EventType) && other.OccurredAtTicks < start && other.OccurredAtTicks > e.OccurredAtTicks)) ||
             (e.OccurredAtTicks > end && !db.AgentEvents.Any(other => other.DeviceId == e.DeviceId &&
                Barriers.Contains(other.EventType) && other.OccurredAtTicks > end && other.OccurredAtTicks < e.OccurredAtTicks))))
            .ToListAsync(ct);
        foreach (var item in items.Concat(boundaries).DistinctBy(e => e.Id)) result[item.DeviceId].Add(item);

        // A lock spanning midnight is invalidated even by an active sample outside
        // the selected day. Stream only those rare edge ranges, stop at the first
        // valid witness; never materialize an entire multi-day collection.
        foreach (var (id, events) in result)
        {
            var before = boundaries.FirstOrDefault(e => e.DeviceId == id && e.OccurredAtTicks < start && e.EventType is "system.lock" or "system.suspend");
            var after = boundaries.FirstOrDefault(e => e.DeviceId == id && e.OccurredAtTicks > end && e.EventType is "system.unlock" or "system.resume");
            var ranges = new List<(long From, long To)>();
            if (before is not null && before.EventType is "system.lock" or "system.suspend") ranges.Add((before.OccurredAtTicks, start));
            if (after is not null && after.EventType is "system.unlock" or "system.resume") ranges.Add((end, after.OccurredAtTicks));
            foreach (var (from, to) in ranges)
            {
                await foreach (var candidate in db.AgentEvents.AsNoTracking().Where(e => e.DeviceId == id &&
                    e.EventType == "activity.status" && e.OccurredAtTicks > from && e.OccurredAtTicks < to)
                    .OrderBy(e => e.OccurredAtTicks).AsAsyncEnumerable().WithCancellation(ct))
                {
                    if (ActivityMetrics.SampleState(candidate.PayloadJson)?.StartsWith("active|", StringComparison.Ordinal) != true) continue;
                    if (!events.Any(e => e.Id == candidate.Id)) events.Add(candidate);
                    break;
                }
            }
        }
        return result;
    }

    public static (ActivitySummary Summary, TimelineResponse Timeline) Calculate(IReadOnlyCollection<AgentEvent> events, ActivityDay day, int gap)
    {
        var timeline = ActivityTimeline.Build(events, day.Start, day.End, gap) with { ReferenceMarkers = day.ReferenceMarkers, TimeZone = day.TimeZone, FullDayEndUtc = day.FullDayEndUtc };
        return (ActivityMetrics.FromTimeline(events, timeline), timeline);
    }
}

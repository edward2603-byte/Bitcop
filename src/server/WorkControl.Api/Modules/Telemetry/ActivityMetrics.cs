using System.Text.Json;
using WorkControl.Api.Domain;

namespace WorkControl.Api.Modules.Telemetry;

public sealed record ActivitySummary(long ObservedSeconds, long ActiveSeconds, long IdleSeconds, long UnknownSeconds,
    DateTimeOffset? FirstSignalUtc, DateTimeOffset? LastSignalUtc);

public static class ActivityMetrics
{
    public static string GetActivityState(IEnumerable<AgentEvent> events, DateTimeOffset now, int freshnessSeconds)
    {
        var latest = events
            .Where(x => x.EventType == "activity.status" && x.OccurredAtUtc <= now && x.OccurredAtUtc >= now.AddSeconds(-freshnessSeconds))
            .OrderByDescending(x => x.OccurredAtUtc)
            .FirstOrDefault();
        if (!TryReadPayload(latest?.PayloadJson, out var state, out var longAbsence)) return "Нет данных";
        if (events.Any(x => x.OccurredAtUtc >= latest!.OccurredAtUtc && x.OccurredAtUtc <= now &&
            x.EventType is "agent.stop" or "system.lock" or "system.suspend")) return "Нет данных";

        return state switch
        {
            "active" => "Активен",
            "idle" when longAbsence => "Длительная неактивность",
            "idle" => "Неактивен",
            _ => "Нет данных"
        };
    }

    public static ActivitySummary GetActivitySummary(
        IEnumerable<AgentEvent> events,
        DateTimeOffset startOfDay,
        DateTimeOffset now,
        int maximumSignalGapSeconds)
    {
        if (now < startOfDay || maximumSignalGapSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(now));
        // A sample is not proof of an interval. Same-state adjacent samples allow only a
        // labelled estimate; transitions, invalid samples and large gaps remain unknown.
        var all = events.ToList();
        return FromTimeline(all, ActivityTimeline.Build(all, startOfDay, now, maximumSignalGapSeconds));
    }

    public static ActivitySummary FromTimeline(IEnumerable<AgentEvent> events, TimelineResponse timeline)
    {
        DateTimeOffset? first = null, last = null;
        foreach (var sample in events)
        {
            if (sample.EventType != "activity.status" || sample.OccurredAtUtc < timeline.StartUtc || sample.OccurredAtUtc > timeline.EndUtc) continue;
            if (!first.HasValue || sample.OccurredAtUtc < first.Value) first = sample.OccurredAtUtc;
            if (!last.HasValue || sample.OccurredAtUtc > last.Value) last = sample.OccurredAtUtc;
        }
        var segments = timeline.Segments;
        var activeTicks = segments.Where(x => x.Kind == "active").Sum(x => (x.EndUtc - x.StartUtc).Ticks);
        var idleTicks = segments.Where(x => x.Kind == "idle").Sum(x => (x.EndUtc - x.StartUtc).Ticks);
        var active = activeTicks / TimeSpan.TicksPerSecond;
        var idle = idleTicks / TimeSpan.TicksPerSecond;
        var period = (timeline.EndUtc - timeline.StartUtc).Ticks / TimeSpan.TicksPerSecond;
        return new ActivitySummary(active + idle, active, idle, period - active - idle,
            first, last);
    }

    internal static string? SampleState(string? payload) => Sample(payload).State;

    internal static (string? State, int IntervalSeconds) Sample(string? payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload ?? "null");
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("state", out var stateElement) ||
                stateElement.ValueKind != JsonValueKind.String || stateElement.GetString() is not ("active" or "idle")) return (null, 0);
            var state = stateElement.GetString();
            var mode = root.TryGetProperty("testMode", out var value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString() : null : "legacy";
            if (mode is not ("real" or "synthetic" or "local" or "legacy")) return (null, 0);
            var session = "legacy";
            if (root.TryGetProperty("sessionId", out var sessionElement))
            {
                if (sessionElement.ValueKind != JsonValueKind.String || !Guid.TryParse(sessionElement.GetString(), out var id) || id == Guid.Empty) return (null, 0);
                session = id.ToString("D");
            }
            var interval = root.TryGetProperty("sampleIntervalSeconds", out var intervalElement) &&
                intervalElement.ValueKind == JsonValueKind.Number && intervalElement.TryGetInt32(out var seconds) && seconds == 180 ? 180 : 0;
            return ($"{state}|{mode}|{session}", interval);
        }
        catch (JsonException) { return (null, 0); }
    }

    private static bool TryReadPayload(string? payloadJson, out string? state, out bool longAbsence)
    {
        state = null;
        longAbsence = false;
        if (string.IsNullOrWhiteSpace(payloadJson)) return false;

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("state", out var stateElement) || stateElement.ValueKind != JsonValueKind.String) return false;
            state = stateElement.GetString();
            if (document.RootElement.TryGetProperty("longAbsence", out var longAbsenceElement) &&
                longAbsenceElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                longAbsence = longAbsenceElement.GetBoolean();
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

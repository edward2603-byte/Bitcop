namespace WorkControl.Api.Modules.Telemetry;

// Technical estimates only: a computer's state does not establish work, attendance or payroll.
public sealed record ScheduledWorkSummary(long ActiveSeconds, long IdleSeconds, long UnknownSeconds, long ElapsedScheduledSeconds);

public static class ScheduledWork
{
    public static ScheduledWorkSummary Calculate(TimelineResponse timeline, DateOnly day, TimeZoneInfo zone,
        TimeOnly shiftStart, TimeOnly breakStart, TimeOnly breakEnd, TimeOnly shiftEnd, DateTimeOffset now)
    {
        if (!(shiftStart < breakStart && breakStart < breakEnd && breakEnd < shiftEnd))
            throw new ArgumentException("Shift and break must be ordered within one calendar day.");
        var ordered = timeline.Segments.OrderBy(s => s.StartUtc).ToArray();
        for (var i = 0; i < ordered.Length; i++)
            if (ordered[i].EndUtc <= ordered[i].StartUtc || (i > 0 && ordered[i].StartUtc < ordered[i - 1].EndUtc))
                throw new ArgumentException("Timeline segments must be nonempty and nonoverlapping.");
        if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return new(0, 0, 0, 0);

        DateTimeOffset Convert(TimeOnly time)
        {
            var local = day.ToDateTime(time, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local))
                throw new ArgumentException("A schedule boundary is ambiguous or invalid in the selected time zone.");
            return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone));
        }

        var windows = new[] { (Start: Convert(shiftStart), End: Convert(breakStart)), (Start: Convert(breakEnd), End: Convert(shiftEnd)) };
        long activeTicks = 0, idleTicks = 0, elapsedTicks = 0;
        foreach (var window in windows)
        {
            var end = now < window.End ? now : window.End;
            if (end <= window.Start) continue;
            elapsedTicks += (end - window.Start).Ticks;
            foreach (var segment in ordered.Where(s => s.Kind is "active" or "idle"))
            {
                var from = segment.StartUtc > window.Start ? segment.StartUtc : window.Start;
                var to = segment.EndUtc < end ? segment.EndUtc : end;
                if (to <= from) continue;
                if (segment.Kind == "active") activeTicks += (to - from).Ticks;
                else idleTicks += (to - from).Ticks;
            }
        }
        if (activeTicks + idleTicks > elapsedTicks) throw new ArgumentException("Timeline segments overlap.");
        var elapsed = elapsedTicks / TimeSpan.TicksPerSecond;
        var active = activeTicks / TimeSpan.TicksPerSecond;
        var idle = idleTicks / TimeSpan.TicksPerSecond;
        return new(active, idle, elapsed - active - idle, elapsed);
    }
}

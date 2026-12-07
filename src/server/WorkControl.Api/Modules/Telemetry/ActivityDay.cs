namespace WorkControl.Api.Modules.Telemetry;

// One calendar projection is shared by the dashboard and the device self-view.
public sealed record ActivityDay(DateTimeOffset Start, DateTimeOffset End, IReadOnlyList<TimelineMarker> ReferenceMarkers, string TimeZone, DateTimeOffset? FullDayEndUtc = null)
{
    public static ActivityDay? Create(DateOnly? requested, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var selected = requested ?? today;
        if (selected > today || selected == DateOnly.MaxValue) return null;
        var localStart = selected.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var localEnd = selected.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(localStart) || zone.IsAmbiguousTime(localStart) || zone.IsInvalidTime(localEnd) || zone.IsAmbiguousTime(localEnd)) return null;
        var start = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localStart, zone));
        var fullDayEnd = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localEnd, zone));
        var end = selected == today ? now : fullDayEnd;
        var markers = new List<TimelineMarker>();
        foreach (var (hour, kind) in new[] { (9, "reference.start"), (13, "reference.lunch-start"), (14, "reference.lunch-end"), (18, "reference.end") })
        {
            var local = selected.ToDateTime(new TimeOnly(hour, 0), DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local)) continue;
            var point = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone));
            if (point >= start && point <= end) markers.Add(new TimelineMarker(point, kind));
        }
        return new(start, end, markers, zone.Id, fullDayEnd);
    }
}

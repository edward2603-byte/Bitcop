namespace WorkControl.Agent;

public static class TimelineScale
{
    public static double DurationSeconds(DateTimeOffset start, DateTimeOffset observedEnd, DateTimeOffset? fullDayEnd)
    {
        var full = fullDayEnd is { } end ? (end - start).TotalSeconds : double.NaN;
        if (full is > 0 and <= 48 * 3600) return full;
        var observed = (observedEnd - start).TotalSeconds;
        return observed is > 24 * 3600 and <= 48 * 3600 ? observed : 24 * 3600;
    }
}

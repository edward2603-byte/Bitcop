using WorkControl.Api.Modules.Telemetry;
using Xunit;

namespace WorkControl.Api.Tests;

public class ScheduledWorkTests
{
    private static readonly DateOnly Monday = new(2026, 12, 7);
    private static DateTimeOffset At(int hour, int minute = 0) => new(2026, 12, 7, hour, minute, 0, TimeSpan.Zero);
    private static ScheduledWorkSummary Calculate(IEnumerable<TimelineSegment> segments, DateTimeOffset now, DateOnly? day = null) =>
        ScheduledWork.Calculate(new TimelineResponse(At(0), now, segments.ToArray(), []), day ?? Monday, TimeZoneInfo.Utc,
            new(9, 0), new(13, 0), new(14, 0), new(18, 0), now);

    [Fact]
    public void ExcludesLunchAndKeepsIdleAndUnknownSeparate()
    {
        var result = Calculate([new(At(9), At(12), "active"), new(At(12), At(15), "idle")], At(18));
        Assert.Equal(3 * 3600, result.ActiveSeconds);
        Assert.Equal(2 * 3600, result.IdleSeconds);
        Assert.Equal(3 * 3600, result.UnknownSeconds);
        Assert.Equal(8 * 3600, result.ElapsedScheduledSeconds);
    }

    [Fact]
    public void FutureTimeIsNotCounted()
    {
        var result = Calculate([], At(10));
        Assert.Equal(3600, result.UnknownSeconds);
        Assert.Equal(3600, result.ElapsedScheduledSeconds);
    }

    [Fact]
    public void WeekendHasNoScheduledTime() => Assert.Equal(0, Calculate([], At(18), new DateOnly(2026, 12, 6)).ElapsedScheduledSeconds);

    [Fact]
    public void RejectsOverlappingSegments() => Assert.Throws<ArgumentException>(() => Calculate([new(At(9), At(10), "active"), new(At(9, 30), At(10, 30), "idle")], At(18)));
}

using WorkControl.Agent;
using WorkControl.Api.Modules.Telemetry;
using System.Text.Json;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class TimelineScaleTests
{
    private sealed record PreviousTimeline(DateTimeOffset StartUtc, DateTimeOffset EndUtc, IReadOnlyList<MyActivitySegment> Segments, string? TimeZone, IReadOnlyList<MyActivityMarker>? ReferenceMarkers);
    [Theory]
    [InlineData(2026, 3, 8, 23)]
    [InlineData(2026, 11, 1, 25)]
    public void Full_server_day_and_client_scale_follow_dst(int year, int month, int day, int hours)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var projection = ActivityDay.Create(new DateOnly(year, month, day), DateTimeOffset.Parse("2026-12-01T12:00:00Z"), zone)!;
        Assert.NotNull(projection.FullDayEndUtc);
        Assert.Equal(hours, (projection.FullDayEndUtc!.Value - projection.Start).TotalHours);
        var response = ActivityQueryService.Calculate([], projection, 90).Timeline;
        Assert.Equal(projection.FullDayEndUtc, response.FullDayEndUtc);
        Assert.Equal(hours * 3600, TimelineScale.DurationSeconds(response.StartUtc, response.EndUtc, response.FullDayEndUtc));
    }

    [Fact]
    public void Current_day_keeps_future_empty_and_legacy_server_keeps_day_scale()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var now = DateTimeOffset.Parse("2026-03-08T16:00:00Z");
        var projection = ActivityDay.Create(null, now, zone)!;
        Assert.Equal(now, projection.End);
        Assert.Equal(23 * 3600, TimelineScale.DurationSeconds(projection.Start, projection.End, projection.FullDayEndUtc));
        Assert.Equal(24 * 3600, TimelineScale.DurationSeconds(projection.Start, projection.End, null));
        Assert.Equal(25 * 3600, TimelineScale.DurationSeconds(projection.Start, projection.Start.AddHours(25), null));
    }

    [Fact]
    public void Client_reads_legacy_timeline_without_full_day_end()
    {
        const string json = "{\"startUtc\":\"2026-01-01T00:00:00Z\",\"endUtc\":\"2026-01-01T08:00:00Z\",\"segments\":[],\"timeZone\":\"UTC\",\"referenceMarkers\":[]}";
        var timeline = JsonSerializer.Deserialize<MyActivityTimeline>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(timeline); Assert.Null(timeline.FullDayEndUtc);
        Assert.Equal(24 * 3600, TimelineScale.DurationSeconds(timeline.StartUtc, timeline.EndUtc, timeline.FullDayEndUtc));
    }

    [Fact]
    public void Previous_client_contract_ignores_additional_server_field()
    {
        const string json = "{\"startUtc\":\"2026-01-01T00:00:00Z\",\"endUtc\":\"2026-01-01T08:00:00Z\",\"fullDayEndUtc\":\"2026-01-02T00:00:00Z\",\"segments\":[],\"timeZone\":\"UTC\",\"referenceMarkers\":[]}";
        var timeline = JsonSerializer.Deserialize<PreviousTimeline>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(timeline); Assert.Empty(timeline.Segments);
    }
}

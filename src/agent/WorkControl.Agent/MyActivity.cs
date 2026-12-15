using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace WorkControl.Agent;

public sealed record MyActivitySegment(DateTimeOffset StartUtc, DateTimeOffset EndUtc, string Kind);
public sealed record MyActivityMarker(DateTimeOffset TimeUtc, string Kind);
public sealed record MyActivityTimeline(DateTimeOffset StartUtc, DateTimeOffset EndUtc, IReadOnlyList<MyActivitySegment> Segments, string? TimeZone, IReadOnlyList<MyActivityMarker>? ReferenceMarkers, DateTimeOffset? FullDayEndUtc = null);
public sealed record MyActivityResponse(long ActiveSeconds, long IdleSeconds, long UnknownSeconds, DateTimeOffset? FirstSignalUtc,
    DateTimeOffset? LastSignalUtc, string ActivityState, MyActivityTimeline Timeline);

public static class MyActivityClient
{
    public static async Task<MyActivityResponse> LoadAsync(HttpClient client, string apiUrl, AgentCredential credential, DateOnly? date, CancellationToken ct = default)
    {
        AgentSettings.EnsureApiUrl(apiUrl);
        var path = $"{apiUrl.TrimEnd('/')}/api/agent/v1/my-activity" + (date.HasValue ? $"?date={date.Value:yyyy-MM-dd}" : "");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("WorkControl", $"{credential.KeyId}.{credential.Secret}");
        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<MyActivityResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Сервер не вернул сводку.");
        if (data.Timeline is null || data.Timeline.Segments is null || data.Timeline.Segments.Any(segment => segment is null))
            throw new InvalidOperationException("Сервер вернул неполную сводку.");
        return data;
    }
}

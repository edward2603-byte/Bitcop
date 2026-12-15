using System.Net;
using System.Text;
using WorkControl.Agent;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class MyActivityClientTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("{\"startUtc\":\"2026-01-01T00:00:00Z\",\"endUtc\":\"2026-01-01T01:00:00Z\",\"segments\":null}")]
    [InlineData("{\"startUtc\":\"2026-01-01T00:00:00Z\",\"endUtc\":\"2026-01-01T01:00:00Z\",\"segments\":[null]}")]
    public async Task Malformed_timeline_is_reported_as_unavailable(string timeline)
    {
        using var client = Client($"{{\"activityState\":\"Активен\",\"timeline\":{timeline}}}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => MyActivityClient.LoadAsync(client, "http://localhost:5080", new(Guid.NewGuid(), "test"), null));
    }

    [Fact]
    public async Task Older_response_without_full_day_end_remains_supported()
    {
        using var client = Client("{\"activityState\":\"Активен\",\"timeline\":{\"startUtc\":\"2026-01-01T00:00:00Z\",\"endUtc\":\"2026-01-01T01:00:00Z\",\"segments\":[]}}");
        var result = await MyActivityClient.LoadAsync(client, "http://localhost:5080", new(Guid.NewGuid(), "test"), null);
        Assert.Null(result.Timeline.FullDayEndUtc);
        Assert.Empty(result.Timeline.Segments);
    }

    private static HttpClient Client(string json) => new(new ResponseHandler(json));
    private sealed class ResponseHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}

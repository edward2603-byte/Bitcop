using System.Net;
using System.Text;
using WorkControl.Agent;
using Xunit;

namespace WorkControl.Api.Tests;

public class AdminAuthenticationTests
{
    [Theory]
    [InlineData("{}", "{\"roles\":[\"ADMIN\"]}")]
    [InlineData("{\"token\":null}", "{\"roles\":[\"ADMIN\"]}")]
    [InlineData("{\"token\":\"invalid\\r\\nheader\"}", "{\"roles\":[\"ADMIN\"]}")]
    [InlineData("{\"token\":\"test-token\"}", "{}")]
    [InlineData("{\"token\":\"test-token\"}", "{\"roles\":[null,12]}")]
    public async Task Malformed_auth_response_does_not_unlock_diagnostics(string csrf, string user)
    {
        using var client = new HttpClient(new MalformedAuthHandler(csrf, user));
        Assert.False(await AdminAuthentication.VerifyAsync(client, "http://localhost:5080", "admin@example.test", "not-a-real-password"));
    }

    private sealed class MalformedAuthHandler(string csrf, string user) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/auth/login") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(path == "/api/auth/csrf" ? csrf : user, Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData(true, "ADMIN", true)]
    [InlineData(true, "MAIN_USER", false)]
    [InlineData(false, "ADMIN", false)]
    public async Task Diagnostic_access_requires_login_and_admin_role(bool loginSucceeds, string role, bool expected)
    {
        using var client = new HttpClient(new FakeAuthHandler(loginSucceeds, role));
        Assert.Equal(expected, await AdminAuthentication.VerifyAsync(client, "http://localhost:5080", "admin@example.test", "not-a-real-password"));
    }

    private sealed class FakeAuthHandler(bool loginSucceeds, string role) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/auth/login")
            {
                Assert.Equal("test-token", request.Headers.GetValues("X-CSRF-TOKEN").Single());
                return Task.FromResult(new HttpResponseMessage(loginSucceeds ? HttpStatusCode.NoContent : HttpStatusCode.Unauthorized));
            }
            var json = path == "/api/auth/csrf" ? "{\"token\":\"test-token\"}" : $"{{\"roles\":[\"{role}\"]}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}

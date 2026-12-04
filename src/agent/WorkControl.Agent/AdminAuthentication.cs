using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace WorkControl.Agent;

public static class AdminAuthentication
{
    public static async Task<bool> VerifyAsync(HttpClient client, string baseUrl, string email, string password, CancellationToken ct = default)
    {
        AgentSettings.EnsureApiUrl(baseUrl);
        var url = baseUrl.TrimEnd('/');
        var csrf = await client.GetFromJsonAsync<JsonElement>($"{url}/api/auth/csrf", ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/auth/login") { Content = JsonContent.Create(new { email = email.Trim(), password }) };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return false;
        var user = await client.GetFromJsonAsync<JsonElement>($"{url}/api/auth/me", ct);
        return user.GetProperty("roles").EnumerateArray().Any(role => role.GetString() == "ADMIN");
    }
}

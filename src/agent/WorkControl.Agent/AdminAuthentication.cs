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
        if (csrf.ValueKind != JsonValueKind.Object || !csrf.TryGetProperty("token", out var token) ||
            token.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(token.GetString())) return false;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/auth/login") { Content = JsonContent.Create(new { email = email.Trim(), password }) };
        try { request.Headers.Add("X-CSRF-TOKEN", token.GetString()); }
        catch (FormatException) { return false; }
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return false;
        var user = await client.GetFromJsonAsync<JsonElement>($"{url}/api/auth/me", ct);
        return user.ValueKind == JsonValueKind.Object && user.TryGetProperty("roles", out var roles) &&
            roles.ValueKind == JsonValueKind.Array && roles.EnumerateArray().Any(role => role.ValueKind == JsonValueKind.String && role.GetString() == "ADMIN");
    }
}

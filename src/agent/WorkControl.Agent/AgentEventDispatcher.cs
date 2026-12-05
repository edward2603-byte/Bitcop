using System.Net.Http.Json;

namespace WorkControl.Agent;

public sealed record AgentControlEvent(Guid EventId, string AgentId, string EventType, DateTimeOffset OccurredAtUtc, string PayloadJson);
public sealed record AgentCredential(Guid KeyId, string Secret);
public sealed record AgentEnrollmentRequest(string Code, string ComputerName);
public sealed record AgentEnrollmentResponse(Guid DeviceId, string AgentId, Guid KeyId, string Secret, string Status);
public sealed record RotatedAgentCredential(Guid KeyId, string Secret, DateTimeOffset ExpiresAtUtc);
public sealed record AgentEventReceipt(Guid EventId, bool Duplicate, DateTimeOffset ReceivedAtUtc);

public sealed class AgentEventDispatcher(HttpClient httpClient, LocalEventStore store)
{
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    public async Task QueueAndSendAsync(
        string apiUrl,
        AgentCredential credential,
        AgentControlEvent activityEvent,
        CancellationToken cancellationToken = default)
    {
        store.Enqueue(activityEvent);
        await FlushAsync(apiUrl, credential, cancellationToken);
    }

    public async Task<AgentEnrollmentResponse> EnrollAsync(string apiUrl, string code, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"{apiUrl.TrimEnd('/')}/api/agent/v1/enroll",
            new AgentEnrollmentRequest(code, AgentProfile.IsRealPilot ? "TEST-REAL-" + Environment.MachineName : AgentProfile.IsSyntheticPilot ? "TEST-CLIENT" : Environment.MachineName), cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AgentEnrollmentResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("API не вернул учётные данные агента.");
    }

    public async Task FlushAsync(
        string apiUrl,
        AgentCredential credential,
        CancellationToken cancellationToken = default)
    {
        var normalizedApiUrl = apiUrl.TrimEnd('/');
        await _flushLock.WaitAsync(cancellationToken);
        try
        {
        // Bound memory independently of the duration of a network outage.
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = store.GetPending(256);
            if (batch.Count == 0) break;
            foreach (var pending in batch)
            {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{normalizedApiUrl}/api/agent/v1/events")
            {
                Content = JsonContent.Create(pending)
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "WorkControl", $"{credential.KeyId}.{credential.Secret}");
            using var response = await httpClient.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var receipt = await response.Content.ReadFromJsonAsync<AgentEventReceipt>(cancellationToken: cancellationToken);
            if (receipt is null || receipt.EventId != pending.EventId || receipt.ReceivedAtUtc == default)
                throw new InvalidOperationException("Сервер не подтвердил сохранение именно этого события; оно остаётся в очереди.");
            store.Remove(pending.EventId);
            }
        }
        }
        finally { _flushLock.Release(); }
    }

    public async Task<RotatedAgentCredential> RotateCredentialAsync(string apiUrl, AgentCredential credential, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{apiUrl.TrimEnd('/')}/api/agent/v1/credentials/rotate");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("WorkControl", $"{credential.KeyId}.{credential.Secret}");
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<RotatedAgentCredential>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("API не вернул новые учётные данные агента.");
    }
}

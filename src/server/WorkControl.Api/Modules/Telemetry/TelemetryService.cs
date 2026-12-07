using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Text.Json;
using WorkControl.Api.Contracts;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;

namespace WorkControl.Api.Modules.Telemetry;

public sealed class TelemetryService(WorkControlDbContext db)
{
    public async Task<AgentEventResponse> AcceptAsync(Guid deviceId, Guid credentialId, AgentEventRequest request, CancellationToken ct)
    {
        if (request.EventId == Guid.Empty) throw new ArgumentException("Не задан EventId.");
        if (string.IsNullOrWhiteSpace(request.EventType) || request.EventType.Length > 64) throw new ArgumentException("Некорректный тип события.");
        // Offline queues can legitimately be older than seven days. Preserve their
        // original timestamps; replay is controlled by EventId deduplication.
        if (request.OccurredAtUtc > DateTimeOffset.UtcNow.AddMinutes(5) || request.OccurredAtUtc == DateTimeOffset.MinValue)
            throw new ArgumentException("Время события находится вне допустимого диапазона.");
        if (request.PayloadJson is not null && Encoding.UTF8.GetByteCount(request.PayloadJson) > 64 * 1024)
            throw new ArgumentException("Payload превышает 64 КБ.");
        if (request.PayloadJson is not null)
        {
            try { using var _ = JsonDocument.Parse(request.PayloadJson); }
            catch (JsonException) { throw new ArgumentException("PayloadJson содержит некорректный JSON."); }
        }
        if (request.EventType == "idle.explanation")
        {
            using var document = JsonDocument.Parse(request.PayloadJson ?? "null");
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("text", out var explanation) ||
                explanation.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(explanation.GetString()) || explanation.GetString()!.Length > 1000)
                throw new ArgumentException("Пояснение должно содержать от 1 до 1000 символов.");
        }
        if (request.EventType == "idle.period")
        {
            using var document = JsonDocument.Parse(request.PayloadJson ?? "null");
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("idlePeriodId", out var id) || id.ValueKind != JsonValueKind.String || !Guid.TryParse(id.GetString(), out var parsed) || parsed == Guid.Empty ||
                !root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String || status.GetString() is not ("pending" or "answered" or "dismissed")) throw new ArgumentException("Некорректный период неактивности.");
            if (root.TryGetProperty("text", out var text) && text.ValueKind != JsonValueKind.Null && (text.ValueKind != JsonValueKind.String || text.GetString()!.Length > 1000)) throw new ArgumentException("Некорректное пояснение.");
            if (status.GetString() == "answered" && (!root.TryGetProperty("text", out text) || text.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(text.GetString()))) throw new ArgumentException("Пустой ответ недопустим.");
        }

        var receivedAt = DateTimeOffset.UtcNow;
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        // The conditional write holds the device row until commit. Revoke/delete
        // cannot slip between checking its status and persisting/acknowledging data.
        var active = await db.Devices.Where(x => x.Id == deviceId && x.Status == DeviceStatuses.Active)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSeenAtUtc, (DateTimeOffset?)receivedAt), ct);
        if (active != 1) throw new KeyNotFoundException("Устройство не одобрено или отключено.");

        // Rotation/revocation also locks the device first. Recheck the credential
        // under that lock: HTTP authentication may have happened before rotation.
        var credential = await db.AgentCredentials.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == credentialId && x.DeviceId == deviceId, ct);
        if (credential is null || credential.RevokedAtUtc is not null || credential.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            throw new KeyNotFoundException("Учётные данные устройства отозваны или истекли.");

        var existing = await db.AgentEvents.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == request.EventId, ct);
        if (existing is not null)
        {
            var receipt = DuplicateReceipt(existing, deviceId, request);
            await transaction.CommitAsync(ct);
            return receipt;
        }

        var item = new AgentEvent
        {
            Id = Guid.NewGuid(), DeviceId = deviceId, EventId = request.EventId, EventType = request.EventType,
            OccurredAtUtc = request.OccurredAtUtc, ReceivedAtUtc = receivedAt, PayloadJson = request.PayloadJson
        };
        db.AgentEvents.Add(item);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            // SaveChanges rolls back to its savepoint. Never ACK an unrelated
            // event merely because a concurrent writer used the same EventId.
            db.Entry(item).State = EntityState.Detached;
            existing = await db.AgentEvents.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == request.EventId, ct);
            if (existing is not null)
            {
                var receipt = DuplicateReceipt(existing, deviceId, request);
                await transaction.CommitAsync(ct);
                return receipt;
            }
            throw;
        }
        await transaction.CommitAsync(ct);
        return new AgentEventResponse(request.EventId, false, receivedAt);
    }

    private static AgentEventResponse DuplicateReceipt(AgentEvent saved, Guid deviceId, AgentEventRequest request)
    {
        if (saved.DeviceId != deviceId || saved.EventType != request.EventType ||
            !saved.OccurredAtUtc.EqualsExact(request.OccurredAtUtc) || saved.PayloadJson != request.PayloadJson)
            throw new ArgumentException("Конфликт идентификатора события. Подтверждение не выдано.");
        return new AgentEventResponse(saved.EventId, true, saved.ReceivedAtUtc);
    }
}

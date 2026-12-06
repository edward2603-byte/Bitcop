using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using WorkControl.Api.Contracts;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;

namespace WorkControl.Api.Security;

public sealed class AuditService(WorkControlDbContext db)
{
    public async Task WriteAsync(string action, bool success, Guid? actorUserId = null, string? details = null, CancellationToken ct = default)
    {
        db.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(), ActorUserId = actorUserId, Action = action, Success = success,
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Details = string.IsNullOrWhiteSpace(details) ? null : details[..Math.Min(details.Length, 1024)]
        });
        await db.SaveChangesAsync(ct);
    }
}

public sealed class AgentSecurityService(WorkControlDbContext db, IConfiguration configuration, AuditService audit)
{
    public async Task<CreateEnrollmentResponse> CreateEnrollmentAsync(Guid userId, CancellationToken ct, Guid? employeeId = null)
    {
        var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddMinutes(Math.Clamp(configuration.GetValue("Security:EnrollmentMinutes", 10), 1, 60));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.DeviceEnrollments.Add(new DeviceEnrollment
        {
            Id = Guid.NewGuid(), CodeHash = HashText(code), CreatedAtUtc = now, ExpiresAtUtc = expires,
            CreatedByUserId = userId, EmployeeId = employeeId
        });
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync("agent.enrollment.created", true, userId, ct: ct);
        await transaction.CommitAsync(ct);
        return new CreateEnrollmentResponse(code, expires);
    }

    public async Task<EnrollAgentResponse?> EnrollAsync(EnrollAgentRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Code) || request.Code.Length > 256 ||
            string.IsNullOrWhiteSpace(request.ComputerName) || request.ComputerName.Length > 128)
        {
            await audit.WriteAsync("agent.enrollment.rejected", false, details: "invalid-input", ct: ct);
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        var hash = HashText(request.Code.Trim());
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Use the unique hash index instead of loading every unused code.
        var enrollment = await db.DeviceEnrollments.AsNoTracking()
            .SingleOrDefaultAsync(x => x.CodeHash == hash && x.UsedAtUtc == null, ct);
        if (enrollment is null || enrollment.ExpiresAtUtc <= now || !CryptographicOperations.FixedTimeEquals(enrollment.CodeHash, hash) ||
            (enrollment.EmployeeId.HasValue && !await db.Employees.AnyAsync(x => x.Id == enrollment.EmployeeId && !x.IsArchived, ct)))
        {
            await audit.WriteAsync("agent.enrollment.rejected", false, details: "invalid-or-expired", ct: ct);
            await transaction.CommitAsync(ct);
            return null;
        }
        var consumed = await db.DeviceEnrollments.Where(x => x.Id == enrollment.Id && x.UsedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UsedAtUtc, (DateTimeOffset?)now), ct);
        if (consumed != 1)
        {
            await audit.WriteAsync("agent.enrollment.rejected", false, details: "already-used", ct: ct);
            await transaction.CommitAsync(ct);
            return null;
        }

        var device = new Device
        {
            Id = Guid.NewGuid(), AgentId = $"device-{Guid.NewGuid():N}", ComputerName = request.ComputerName.Trim(),
            EmployeeId = enrollment.EmployeeId, Status = DeviceStatuses.Pending
        };
        var issued = IssueCredential(device.Id, now);
        db.Devices.Add(device);
        db.AgentCredentials.Add(issued.Entity);
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync("agent.enrolled", true, details: $"device={device.Id}", ct: ct);
        await transaction.CommitAsync(ct);
        return new EnrollAgentResponse(device.Id, device.AgentId, issued.Entity.KeyId, issued.Secret, device.Status);
    }

    public async Task<bool> ApproveAsync(Guid deviceId, Guid employeeId, Guid actorId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var employeeExists = await db.Employees.AnyAsync(x => x.Id == employeeId && !x.IsArchived, ct);
        if (!employeeExists) return false;
        var changed = await db.Devices.Where(x => x.Id == deviceId && x.Status == DeviceStatuses.Pending &&
                (!x.EmployeeId.HasValue || x.EmployeeId == employeeId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.EmployeeId, (Guid?)employeeId)
                .SetProperty(x => x.Status, DeviceStatuses.Active), ct);
        if (changed != 1) return false;
        await audit.WriteAsync("agent.approved", true, actorId, $"device={deviceId}", ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<bool> RevokeAsync(Guid deviceId, Guid actorId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var changed = await db.Devices.Where(x => x.Id == deviceId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, DeviceStatuses.Revoked), ct);
        if (changed != 1) return false;
        await db.AgentCredentials.Where(x => x.DeviceId == deviceId && x.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAtUtc, (DateTimeOffset?)now), ct);
        await audit.WriteAsync("agent.revoked", true, actorId, $"device={deviceId}", ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<RotateCredentialResponse?> RotateAsync(Guid deviceId, Guid credentialId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Serialize credential changes with device revocation, including requests
        // whose HTTP authentication completed before the revoke committed.
        var active = await db.Devices.Where(x => x.Id == deviceId && x.Status == DeviceStatuses.Active)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, DeviceStatuses.Active), ct);
        if (active != 1) return null;
        var current = await db.AgentCredentials.AsNoTracking().SingleOrDefaultAsync(x => x.Id == credentialId && x.DeviceId == deviceId, ct);
        var now = DateTimeOffset.UtcNow;
        if (current is null || current.RevokedAtUtc != null || current.ExpiresAtUtc <= now) return null;
        var consumed = await db.AgentCredentials.Where(x => x.Id == credentialId && x.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAtUtc, (DateTimeOffset?)now), ct);
        if (consumed != 1) return null;
        var issued = IssueCredential(deviceId, now);
        db.AgentCredentials.Add(issued.Entity);
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync("agent.credential.rotated", true, details: $"device={deviceId}", ct: ct);
        await transaction.CommitAsync(ct);
        return new RotateCredentialResponse(issued.Entity.KeyId, issued.Secret, issued.Entity.ExpiresAtUtc);
    }

    private (AgentCredential Entity, string Secret) IssueCredential(Guid deviceId, DateTimeOffset now)
    {
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        return (new AgentCredential
        {
            Id = Guid.NewGuid(), KeyId = Guid.NewGuid(), DeviceId = deviceId, SecretHash = HashText(secret),
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddDays(Math.Clamp(configuration.GetValue("Security:AgentCredentialDays", 90), 1, 365))
        }, secret);
    }

    public static byte[] HashText(string value) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
}

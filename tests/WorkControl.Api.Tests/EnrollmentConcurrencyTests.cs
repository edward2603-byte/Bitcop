using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using WorkControl.Api.Contracts;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using WorkControl.Api.Security;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class EnrollmentConcurrencyTests
{
    [Theory]
    [InlineData("approve")]
    [InlineData("rotate")]
    public async Task Concurrent_administrative_transition_succeeds_once(string operation)
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-enroll-test-{Guid.NewGuid():N}.db");
        try
        {
            await using var setup = Context(path); await setup.Database.EnsureCreatedAsync();
            var organization = new Organization { Id = Guid.NewGuid(), Name = "SYNTHETIC" };
            var group = new WorkGroup { Id = Guid.NewGuid(), Name = "SYNTHETIC", OrganizationId = organization.Id };
            var employee = new Employee { Id = Guid.NewGuid(), WorkGroupId = group.Id, DisplayName = "SYNTHETIC" };
            setup.AddRange(organization, group, employee); await setup.SaveChangesAsync();
            var code = await Service(setup).CreateEnrollmentAsync(Guid.NewGuid(), default);
            var enrolled = (await Service(setup).EnrollAsync(new(code.Code, "SYNTHETIC-PC"), default))!;
            if (operation == "rotate") Assert.True(await Service(setup).ApproveAsync(enrolled.DeviceId, employee.Id, Guid.NewGuid(), default));
            var credentialId = (await setup.AgentCredentials.AsNoTracking().SingleAsync()).Id;
            async Task<bool> Transition()
            {
                await using var db = Context(path, new SlowEnrollmentRead());
                return operation == "approve"
                    ? await Service(db).ApproveAsync(enrolled.DeviceId, employee.Id, Guid.NewGuid(), default)
                    : await Service(db).RotateAsync(enrolled.DeviceId, credentialId, default) is not null;
            }
            var results = await Task.WhenAll(Task.Run(Transition), Task.Run(Transition));
            Assert.Single(results, x => x);
            Assert.Equal(1, await setup.AgentCredentials.CountAsync(x => x.RevokedAtUtc == null));
        }
        finally { DeleteTestDatabase(path); }
    }

    [Fact]
    public async Task Concurrent_enrollment_consumes_one_code_once()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-enroll-test-{Guid.NewGuid():N}.db");
        try
        {
            await using var setup = Context(path);
            await setup.Database.EnsureCreatedAsync();
            var code = await Service(setup).CreateEnrollmentAsync(Guid.NewGuid(), default);
            async Task<EnrollAgentResponse?> Enroll()
            {
                await using var db = Context(path, new SlowEnrollmentRead());
                return await Service(db).EnrollAsync(new(code.Code, "SYNTHETIC-PC"), default);
            }
            var results = await Task.WhenAll(Task.Run(Enroll), Task.Run(Enroll));
            Assert.Single(results, x => x is not null);
            Assert.Equal(1, await setup.Devices.CountAsync());
            Assert.Equal(1, await setup.AgentCredentials.CountAsync());
        }
        finally { DeleteTestDatabase(path); }
    }

    [Fact]
    public async Task Failure_before_enrollment_audit_commit_rolls_back_consumption_and_credentials()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-enroll-test-{Guid.NewGuid():N}.db");
        try
        {
            await using var setup = Context(path);
            await setup.Database.EnsureCreatedAsync();
            var code = await Service(setup).CreateEnrollmentAsync(Guid.NewGuid(), default);
            await using (var failing = Context(path, new FailEnrollmentAudit()))
                await Assert.ThrowsAsync<IOException>(() => Service(failing).EnrollAsync(new(code.Code, "SYNTHETIC-PC"), default));
            Assert.Equal(0, await setup.Devices.CountAsync());
            Assert.Equal(0, await setup.AgentCredentials.CountAsync());
            Assert.Null((await setup.DeviceEnrollments.AsNoTracking().SingleAsync()).UsedAtUtc);
            Assert.NotNull(await Service(setup).EnrollAsync(new(code.Code, "RETRY-PC"), default));
        }
        finally { DeleteTestDatabase(path); }
    }

    private static AgentSecurityService Service(WorkControlDbContext db) =>
        new(db, new ConfigurationBuilder().Build(), new AuditService(db));
    private static WorkControlDbContext Context(string path, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite($"Data Source={path};Pooling=False").AddInterceptors(interceptors).Options);
    private static void DeleteTestDatabase(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
    }
    private sealed class SlowEnrollmentRead : DbCommandInterceptor
    {
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            // Both old readers see an unused code before either saves it.
            // With a transaction the second reader waits for the first commit.
            if (command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) &&
                (command.CommandText.Contains("DeviceEnrollments") || command.CommandText.Contains("FROM \"Devices\"") || command.CommandText.Contains("FROM \"AgentCredentials\"")))
                await Task.Delay(150, cancellationToken);
            return result;
        }
    }
    private sealed class FailEnrollmentAudit : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<WorkControl.Api.Domain.AuditEvent>()
                .Any(x => x.State == EntityState.Added && x.Entity.Action == "agent.enrolled")) throw new IOException("Synthetic audit write failure");
            return ValueTask.FromResult(result);
        }
    }
}

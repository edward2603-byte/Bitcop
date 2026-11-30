using Microsoft.EntityFrameworkCore;
using WorkControl.Api.Domain;

namespace WorkControl.Api.Infrastructure;

public static class DemoData
{
    public static async Task SeedAsync(WorkControlDbContext db, CancellationToken cancellationToken = default)
        => await SeedAsync(db, "Тестовый сотрудник (LOCAL)", cancellationToken);

    public static async Task SeedSyntheticPilotAsync(WorkControlDbContext db, CancellationToken cancellationToken = default)
        => await SeedAsync(db, "Вымышленный тестовый сотрудник", cancellationToken);

    private static async Task SeedAsync(WorkControlDbContext db, string employeeName, CancellationToken cancellationToken)
    {
        if (await db.Organizations.AnyAsync(cancellationToken)) return;

        var organization = new Organization { Id = Guid.NewGuid(), Name = "ООО «Проектный контур»" };
        var group = new WorkGroup { Id = Guid.NewGuid(), OrganizationId = organization.Id, Name = "Проектный отдел", Organization = organization };
        var employee = new Employee { Id = Guid.NewGuid(), WorkGroupId = group.Id, DisplayName = employeeName, WorkGroup = group };
        db.AddRange(organization, group, employee);
        await db.SaveChangesAsync(cancellationToken);
    }
}

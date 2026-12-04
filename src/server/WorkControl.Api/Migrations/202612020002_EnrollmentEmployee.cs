using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using WorkControl.Api.Infrastructure;

namespace WorkControl.Api.Migrations;

[DbContext(typeof(WorkControlDbContext))]
[Migration("202612020002_EnrollmentEmployee")]
public sealed class EnrollmentEmployee : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.AddColumn<Guid>("EmployeeId", "DeviceEnrollments", nullable: true);
    protected override void Down(MigrationBuilder migrationBuilder) => throw new NotSupportedException("Восстановите резервную копию базы.");
}

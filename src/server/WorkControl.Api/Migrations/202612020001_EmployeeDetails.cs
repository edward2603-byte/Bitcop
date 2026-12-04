using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using WorkControl.Api.Infrastructure;

#nullable disable
namespace WorkControl.Api.Migrations;

[DbContext(typeof(WorkControlDbContext))]
[Migration("202612020001_EmployeeDetails")]
public sealed class EmployeeDetails : Migration
{
    protected override void Up(MigrationBuilder m)
    {
        m.CreateTable("Departments", table => new {
            Id = table.Column<Guid>(nullable: false), OrganizationId = table.Column<Guid>(nullable: false),
            Name = table.Column<string>(maxLength: 256, nullable: false)
        }, constraints: table => { table.PrimaryKey("PK_Departments", x => x.Id); table.ForeignKey("FK_Departments_Organizations_OrganizationId", x => x.OrganizationId, "Organizations", "Id", onDelete: ReferentialAction.Restrict); });
        m.CreateIndex("IX_Departments_OrganizationId", "Departments", "OrganizationId");
        if (ActiveProvider.Contains("Sqlite", StringComparison.Ordinal))
            m.Sql("ALTER TABLE \"WorkGroups\" ADD COLUMN \"DepartmentId\" TEXT NULL REFERENCES \"Departments\" (\"Id\") ON DELETE RESTRICT;");
        else
        {
            m.AddColumn<Guid>("DepartmentId", "WorkGroups", nullable: true);
            m.AddForeignKey("FK_WorkGroups_Departments_DepartmentId", "WorkGroups", "DepartmentId", "Departments", principalColumn: "Id", onDelete: ReferentialAction.Restrict);
        }
        m.CreateIndex("IX_WorkGroups_DepartmentId", "WorkGroups", "DepartmentId");
        foreach (var (name, length) in new[] { ("LastName", 80), ("FirstName", 80), ("MiddleName", 80), ("JobTitle", 256), ("Phone", 64), ("Email", 256) })
            m.AddColumn<string>(name, "Employees", maxLength: length, nullable: true);
    }
    protected override void Down(MigrationBuilder m)
    {
        throw new NotSupportedException("Откат миграции удалит данные сотрудников; восстановите проверенную резервную копию.");
    }
}

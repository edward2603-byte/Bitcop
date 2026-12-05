using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using WorkControl.Api.Infrastructure;

namespace WorkControl.Api.Migrations;

[DbContext(typeof(WorkControlDbContext))]
[Migration("20261205000100_EventQueryIndexes")]
public sealed class EventQueryIndexes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>("OccurredAtTicks", "AgentEvents", nullable: false, defaultValue: 0L);
        migrationBuilder.AddColumn<long>("ReceivedAtTicks", "AgentEvents", nullable: false, defaultValue: 0L);
        migrationBuilder.AddColumn<string>("IdlePeriodKey", "AgentEvents", nullable: true);
        migrationBuilder.AddColumn<bool>("IdlePeriodAnswered", "AgentEvents", nullable: false, defaultValue: false);
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            // SQLite stores DateTimeOffset as TEXT with seven optional fractional
            // digits and an offset. Do NOT use floating-point julianday: it loses ticks.
            foreach (var column in new[] { "OccurredAtUtc", "ReceivedAtUtc" })
            {
                var target = column == "OccurredAtUtc" ? "OccurredAtTicks" : "ReceivedAtTicks";
                migrationBuilder.Sql($"""
                    UPDATE "AgentEvents" SET "{target}" =
                    621355968000000000 + CAST(strftime('%s', substr("{column}", 1, 19) ||
                       CASE WHEN substr("{column}", -1) = 'Z' THEN '+00:00' ELSE substr("{column}", -6) END) AS INTEGER) * 10000000 +
                    CASE WHEN substr("{column}", 20, 1) = '.' THEN
                       CAST(substr(substr("{column}", 21,
                          length("{column}") - 20 - CASE WHEN substr("{column}", -1) = 'Z' THEN 1 ELSE 6 END) || '0000000', 1, 7) AS INTEGER)
                    ELSE 0 END;
                    """);
            }
            migrationBuilder.Sql("""
                UPDATE "AgentEvents" SET
                "IdlePeriodKey" = CASE WHEN json_type("PayloadJson", '$.idlePeriodId') = 'text'
                    THEN json_extract("PayloadJson", '$.idlePeriodId') ELSE lower("EventId") END,
                "IdlePeriodAnswered" = CASE WHEN json_type("PayloadJson", '$.status') = 'text'
                    THEN json_extract("PayloadJson", '$.status') = 'answered' ELSE 1 END
                WHERE "EventType" IN ('idle.period', 'idle.explanation')
                  AND CASE WHEN json_valid("PayloadJson") THEN json_type("PayloadJson") = 'object' ELSE 0 END;
                """);
        }
        else if (ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
        {
            migrationBuilder.Sql("""
                UPDATE "AgentEvents" SET
                "OccurredAtTicks" = 621355968000000000 + (extract(epoch from "OccurredAtUtc") * 10000000)::bigint,
                "ReceivedAtTicks" = 621355968000000000 + (extract(epoch from "ReceivedAtUtc") * 10000000)::bigint;
                UPDATE "AgentEvents" SET
                "IdlePeriodKey" = CASE WHEN jsonb_typeof("PayloadJson"::jsonb -> 'idlePeriodId') = 'string'
                    THEN "PayloadJson"::jsonb ->> 'idlePeriodId' ELSE "EventId"::text END,
                "IdlePeriodAnswered" = CASE WHEN jsonb_typeof("PayloadJson"::jsonb -> 'status') = 'string'
                    THEN "PayloadJson"::jsonb ->> 'status' = 'answered' ELSE true END
                WHERE "EventType" IN ('idle.period', 'idle.explanation') AND jsonb_typeof("PayloadJson"::jsonb) = 'object';
                """);
        }
        else throw new NotSupportedException("Провайдер миграции не поддерживается.");
        migrationBuilder.CreateIndex("IX_AgentEvents_DeviceId_OccurredAtTicks", "AgentEvents", new[] { "DeviceId", "OccurredAtTicks" });
        migrationBuilder.CreateIndex("IX_AgentEvents_DeviceId_EventType_OccurredAtTicks", "AgentEvents", new[] { "DeviceId", "EventType", "OccurredAtTicks" });
        migrationBuilder.CreateIndex("IX_AgentEvents_IdlePeriodLatest", "AgentEvents", new[] { "DeviceId", "IdlePeriodKey", "IdlePeriodAnswered", "OccurredAtTicks", "ReceivedAtTicks" });
    }

    protected override void Down(MigrationBuilder migrationBuilder) => throw new NotSupportedException("Для отката используйте проверенную резервную копию; исходные события миграция не удаляет.");
}

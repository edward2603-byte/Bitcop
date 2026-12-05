using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using WorkControl.Api.Modules.Telemetry;

// Deliberately accepts NO input database/path: this prototype cannot export or
// delete production data. Everything is created under a new synthetic directory.
if (args.Length != 0 || !File.Exists("AGENTS.md")) throw new InvalidOperationException("Запустите из корня без аргументов. Только синтетическая демонстрация.");
var root = Path.GetFullPath("release/optimization/archive-demo");
if (Directory.Exists(root)) throw new IOException("Каталог демонстрации уже существует и не изменён.");
Directory.CreateDirectory(root);
var source = Path.Combine(root, "synthetic-source.sqlite"); var snapshot = Path.Combine(root, "archive.sqlite");
var zip = Path.Combine(root, "events.jsonl.gz");
var options = new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite($"Data Source={source};Pooling=False").Options;
var start = DateTimeOffset.Parse("2026-01-02T00:00:00Z"); var end = start.AddDays(1);
await using (var db = new WorkControlDbContext(options))
{
    await db.Database.MigrateAsync(); var device = new Device { Id = Guid.NewGuid(), AgentId = "archive-synthetic", ComputerName = "SYNTHETIC", Status = DeviceStatuses.Active };
    db.Devices.Add(device);
    for (var n = 0; n < 600; n++) db.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), DeviceId = device.Id, EventId = Guid.NewGuid(),
        EventType = n % 50 == 0 ? "idle.explanation" : "activity.status", OccurredAtUtc = start.AddSeconds(n * 30), ReceivedAtUtc = end,
        PayloadJson = n % 50 == 0 ? "{\"text\":\"Синтетическое пояснение\"}" : JsonSerializer.Serialize(new { state = n % 10 < 7 ? "active" : "idle" }) });
    await db.SaveChangesAsync(); await db.Database.CloseConnectionAsync();
}
using (var input = new SqliteConnection($"Data Source={source};Pooling=False"))
using (var output = new SqliteConnection($"Data Source={snapshot};Pooling=False"))
{ input.Open(); output.Open(); input.BackupDatabase(output); }
await using var readerDb = new WorkControlDbContext(new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite($"Data Source={snapshot};Mode=ReadOnly;Pooling=False").Options);
await readerDb.Database.OpenConnectionAsync();
using (var check = readerDb.Database.GetDbConnection().CreateCommand())
{ check.CommandText = "PRAGMA integrity_check"; if ((string?)check.ExecuteScalar() != "ok") throw new InvalidDataException("Повреждён снимок."); }
var events = await readerDb.AgentEvents.AsNoTracking().OrderBy(e => e.OccurredAtTicks).ToListAsync();
using (var file = File.Create(zip))
using (var gzip = new GZipStream(file, CompressionLevel.SmallestSize))
using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
    foreach (var item in events) writer.WriteLine(JsonSerializer.Serialize(new ArchiveEvent(item.Id, item.DeviceId, item.EventId, item.EventType, item.OccurredAtUtc, item.ReceivedAtUtc, item.PayloadJson)));
string Hash(string path) { using var data = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(data)); }
var manifest = new { version = 1, synthetic = true, readOnly = true, calculationVersion = "de0970e-compatible-v1", timeZone = "UTC",
    rowCount = events.Count, uniqueEventIds = events.Select(e => e.EventId).Distinct().Count(), snapshotSha256 = Hash(snapshot), exportSha256 = Hash(zip) };
File.WriteAllText(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
var restored = new List<AgentEvent>();
using (var file = File.OpenRead(zip))
using (var gzip = new GZipStream(file, CompressionMode.Decompress))
using (var reader = new StreamReader(gzip))
    while (reader.ReadLine() is { } line)
    {
        var item = JsonSerializer.Deserialize<ArchiveEvent>(line) ?? throw new InvalidDataException();
        restored.Add(new AgentEvent { Id = item.Id, DeviceId = item.DeviceId, EventId = item.EventId, EventType = item.EventType, OccurredAtUtc = item.OccurredAtUtc, ReceivedAtUtc = item.ReceivedAtUtc, PayloadJson = item.PayloadJson });
    }
if (!events.Select(e => e.EventId).SequenceEqual(restored.Select(e => e.EventId)) ||
    !events.Select(e => e.PayloadJson).SequenceEqual(restored.Select(e => e.PayloadJson)) ||
    ActivityMetrics.GetActivitySummary(events, start, end, 90) != ActivityMetrics.GetActivitySummary(restored, start, end, 90) ||
    !ActivityTimeline.Build(events, start, end, 90).Segments.SequenceEqual(ActivityTimeline.Build(restored, start, end, 90).Segments))
    throw new InvalidDataException("Синтетический экспорт изменил события или расчёты.");
// Verify the archive connection really cannot write.
var denied = false;
try { await readerDb.Database.ExecuteSqlRawAsync("CREATE TABLE should_not_exist (Id INTEGER)"); }
catch (SqliteException error) when (error.SqliteErrorCode == 8) { denied = true; }
if (!denied) throw new InvalidOperationException("Снимок не открыт только для чтения.");
var report = new { rows = events.Count, originalBytes = new FileInfo(source).Length, snapshotBytes = new FileInfo(snapshot).Length,
    gzipBytes = new FileInfo(zip).Length, eventIdsAndAnswersPreserved = true, intervalsAndTotalsEqual = true, readOnlyWriteRejected = true,
    productionTouched = false, originalsDeleted = false, note = "Демонстрация без удаления. Размер малой фикстуры не прогноз для рабочих данных." };
File.WriteAllText(Path.Combine(root, "result.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(report));

sealed record ArchiveEvent(Guid Id, Guid DeviceId, Guid EventId, string EventType, DateTimeOffset OccurredAtUtc, DateTimeOffset ReceivedAtUtc, string? PayloadJson);

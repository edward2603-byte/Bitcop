using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using WorkControl.Api.Modules.Telemetry;
using WorkControl.Api.Tests;

var days = args.Length > 0 ? int.Parse(args[0]) : 30;
var computers = args.Length > 1 ? int.Parse(args[1]) : 1;
if (days < 1 || computers < 1 || days * (long)computers * 2880 > 1600000) throw new ArgumentOutOfRangeException("Размер синтетического стенда ограничен 1,6 млн событий.");
var root = Path.GetFullPath(Path.Combine("release", "optimization", "benchmarks"));
if (!File.Exists("AGENTS.md")) throw new InvalidOperationException("Запустите из корня проекта.");
Directory.CreateDirectory(root);
var name = $"{computers}pc-{days}days"; var file = Path.Combine(root, name + ".db");
if (File.Exists(file) || File.Exists(Path.Combine(root, name + ".json"))) throw new IOException("Результат уже существует.");
if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < days * (long)computers * 2880 * 800 + 400L * 1024 * 1024)
    throw new IOException("Недостаточно места для стенда с безопасным запасом.");
var probe = new QueryProbe();
var options = new DbContextOptionsBuilder<WorkControlDbContext>().UseSqlite($"Data Source={file};Pooling=False").AddInterceptors(probe).Options;
await using var db = new WorkControlDbContext(options);
await db.Database.MigrateAsync(); await db.Database.OpenConnectionAsync();
var connection = (SqliteConnection)db.Database.GetDbConnection();
var random = new Random(14015); Guid Id() { var b = new byte[16]; random.NextBytes(b); return new Guid(b); }
var deviceIds = new List<Guid>();
for (var index = 0; index < computers; index++) { var id = Id(); deviceIds.Add(id); db.Devices.Add(new Device { Id = id, AgentId = "synthetic-" + index, ComputerName = "SYNTHETIC-" + index, Status = DeviceStatuses.Active }); }
await db.SaveChangesAsync(); db.ChangeTracker.Clear();
var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z"); var session = Id();
var seedTime = Stopwatch.StartNew();
Console.WriteLine($"Synthetic seed: {days * computers * 2880} events");
using (var transaction = connection.BeginTransaction())
using (var command = connection.CreateCommand())
{
    command.Transaction = transaction;
    command.CommandText = "INSERT INTO AgentEvents(Id,DeviceId,EventId,EventType,OccurredAtUtc,ReceivedAtUtc,OccurredAtTicks,ReceivedAtTicks,IdlePeriodAnswered,PayloadJson) VALUES($id,$device,$event,'activity.status',$time,$time,$ticks,$ticks,0,$payload)";
    foreach (var key in new[] { "$id", "$device", "$event", "$time", "$ticks", "$payload" }) command.Parameters.Add(new SqliteParameter(key, ""));
    foreach (var device in deviceIds)
    for (var index = 0; index < days * 2880; index++)
    {
        var time = start.AddSeconds(index * 30); var state = index % 20 < 12 ? "active" : index % 20 < 18 ? "idle" : "unknown";
        command.Parameters["$id"].Value = Id(); command.Parameters["$device"].Value = device; command.Parameters["$event"].Value = Id();
        command.Parameters["$time"].Value = time; command.Parameters["$ticks"].Value = time.UtcTicks;
        command.Parameters["$payload"].Value = JsonSerializer.Serialize(new { state, sessionId = session, testMode = "synthetic", idleSeconds = state == "active" ? 0 : 90 });
        command.ExecuteNonQuery();
    }
    transaction.Commit();
}
seedTime.Stop();
Console.WriteLine($"Seed complete: {seedTime.Elapsed.TotalSeconds:F1}s");
var selected = start.AddDays(days - 1); var now = selected.AddDays(1).AddHours(1);
var day = ActivityDay.Create(DateOnly.FromDateTime(selected.UtcDateTime), now, TimeZoneInfo.Utc)!;
var queries = new ActivityQueryService(db);
async Task<(ActivitySummary[] Results, int Loaded)> Old()
{
    var devices = await db.Devices.AsNoTracking().Include(d => d.Events).ToListAsync();
    var results = devices.OrderBy(d => d.Id).Select(d => {
        var summary = BaselineMetrics.GetActivitySummary(d.Events, day.Start, day.End, 90);
        _ = BaselineTimeline.Build(d.Events, day.Start, day.End, 90); return summary;
    }).ToArray();
    return (results, devices.Sum(d => d.Events.Count));
}
async Task<(ActivitySummary[] Results, int Loaded)> Current()
{
    var events = await queries.LoadAsync(deviceIds.ToArray(), day, now, 90, default);
    return (events.OrderBy(e => e.Key).Select(e => ActivityQueryService.Calculate(e.Value, day, 90).Summary).ToArray(), events.Sum(e => e.Value.Count));
}
async Task<object> Measure(Func<Task<(ActivitySummary[] Results, int Loaded)>> action, ActivitySummary[] expected)
{
    var timings = new List<double>(); var allocations = new List<long>(); var counts = new List<int>(); var loaded = 0;
    var cpuTimes = new List<double>(); var workingSet = new List<long>(); var privateBytes = new List<long>();
    using var process = Process.GetCurrentProcess();
    for (var n = 0; n < 3; n++)
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        process.Refresh(); var cpuBefore = process.TotalProcessorTime;
        probe.Count = 0; var bytes = GC.GetTotalAllocatedBytes(); var watch = Stopwatch.StartNew();
        var result = await action(); watch.Stop();
        process.Refresh(); cpuTimes.Add((process.TotalProcessorTime - cpuBefore).TotalMilliseconds);
        workingSet.Add(process.WorkingSet64); privateBytes.Add(process.PrivateMemorySize64);
        if (!result.Results.SequenceEqual(expected)) throw new InvalidDataException("Показатели изменились.");
        timings.Add(watch.Elapsed.TotalMilliseconds); allocations.Add(GC.GetTotalAllocatedBytes() - bytes); counts.Add(probe.Count); loaded = result.Loaded;
    }
    return new { milliseconds = timings, cpuMilliseconds = cpuTimes, workingSetBytesAfter = workingSet, privateBytesAfter = privateBytes,
        allocatedBytes = allocations, sqlCommands = counts, materializedRows = loaded };
}
Console.WriteLine("Warm-up baseline (full-history Include)");
var reference = (await Old()).Results; await Current(); // Warm-up excluded.
Console.WriteLine("Measure baseline x3");
var baseline = await Measure(Old, reference);
Console.WriteLine("Measure bounded query x3");
var optimized = await Measure(Current, reference);
probe.Capture = true; await Current(); probe.Capture = false;
var plans = new List<object>();
foreach (var (sql, parameters) in probe.Queries)
{
    using var command = connection.CreateCommand(); command.CommandText = "EXPLAIN QUERY PLAN " + sql;
    foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
    using var reader = command.ExecuteReader(); var detail = new List<string>(); while (reader.Read()) detail.Add(reader.GetString(3));
    plans.Add(new { sql, detail });
}
long Scalar(string sql) { using var command = connection.CreateCommand(); command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar()); }
using (var check = connection.CreateCommand()) { check.CommandText = "PRAGMA integrity_check"; if ((string?)check.ExecuteScalar() != "ok") throw new InvalidDataException("Повреждён тестовый стенд."); }
var report = new { days, computers, seed = 14015, events = days * computers * 2880, seedMilliseconds = seedTime.Elapsed.TotalMilliseconds,
    baseline, optimized, plans, pages = Scalar("PRAGMA page_count"), freePages = Scalar("PRAGMA freelist_count"), pageSize = Scalar("PRAGMA page_size"),
    rowCount = Scalar("SELECT COUNT(*) FROM AgentEvents"), uniqueEventIds = Scalar("SELECT COUNT(DISTINCT EventId) FROM AgentEvents"),
    environment = new { os = Environment.OSVersion.VersionString, runtime = Environment.Version.ToString(), cpus = Environment.ProcessorCount },
    note = "Three warmed synthetic service/query runs, not HTTP percentiles or production measurements. No real data used." };
await db.Database.CloseConnectionAsync();
File.WriteAllText(Path.Combine(root, name + ".json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(report));
// Only this invocation's new synthetic database. Its measurements remain as JSON.
await db.DisposeAsync(); SqliteConnection.ClearAllPools(); File.Delete(file);
foreach (var suffix in new[] { "-wal", "-shm" }) if (File.Exists(file + suffix)) File.Delete(file + suffix);

sealed class QueryProbe : DbCommandInterceptor
{
    public int Count; public bool Capture;
    public List<(string, Dictionary<string, object?>)> Queries { get; } = [];
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Count++;
        if (Capture) Queries.Add((command.CommandText, command.Parameters.Cast<DbParameter>().ToDictionary(p => p.ParameterName, p => p.Value)));
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WorkControl.Api.Contracts;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class ApiFlowTests : IAsyncLifetime
{
    private readonly Xunit.Abstractions.ITestOutputHelper _output;
    public ApiFlowTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;
    private const string Password = "Test-password-123!";
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"workcontrol-api-{Guid.NewGuid():N}.db");
    private WebApplicationFactory<Program>? _factory;
    private HttpClient? _client;
    private Guid _employeeId;
    private readonly DeletionRaceGate _deletionGate = new();
    private readonly string _keysPath = Path.Combine(Path.GetTempPath(), $"workcontrol-keys-{Guid.NewGuid():N}");

    public async Task InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureServices(services => services.AddDbContext<WorkControlDbContext>(options => options.AddInterceptors(_deletionGate)));
            builder.UseEnvironment("Testing")
                .UseSetting("ConnectionStrings:WorkControl", $"Data Source={_databasePath}")
                .UseSetting("Database:Provider", "Sqlite")
                .UseSetting("Database:AutoMigrate", "true")
                .UseSetting("WorkControl:Mode", "Local")
                .UseSetting("Security:DataProtectionKeyPath", _keysPath);
        });
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
        var group = await db.WorkGroups.FirstAsync();
        var employee = new Employee { Id = Guid.NewGuid(), WorkGroupId = group.Id, DisplayName = "Интеграционный тест" };
        db.Employees.Add(employee); await db.SaveChangesAsync(); _employeeId = employee.Id;
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var admin = await users.FindByEmailAsync("admin@test.local");
        if (admin is null)
        {
            admin = new AppUser { Id = Guid.NewGuid(), UserName = "admin@test.local", Email = "admin@test.local", EmailConfirmed = true };
            Assert.True((await users.CreateAsync(admin, Password)).Succeeded);
            Assert.True((await users.AddToRoleAsync(admin, AppRoles.Admin)).Succeeded);
        }
    }

    [Fact]
    public async Task Removing_admin_role_invalidates_existing_cookie_permissions_immediately()
    {
        await LoginAsync("admin@test.local", Password);
        using (var scope = _factory!.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = (await users.FindByEmailAsync("admin@test.local"))!;
            Assert.True((await users.RemoveFromRoleAsync(user, AppRoles.Admin)).Succeeded);
        }
        using var response = await _client!.GetAsync("/api/admin/devices/pending");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var dashboard = await _client.GetAsync("/api/dashboard");
        Assert.Equal(HttpStatusCode.Forbidden, dashboard.StatusCode);
    }

    [Fact]
    public async Task Changed_security_stamp_invalidates_existing_browser_cookie()
    {
        await LoginAsync("admin@test.local", Password);
        using (var scope = _factory!.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = (await users.FindByEmailAsync("admin@test.local"))!;
            Assert.True((await users.UpdateSecurityStampAsync(user)).Succeeded);
        }
        using var response = await _client!.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Three_minute_signal_does_not_make_device_appear_offline_after_90_seconds()
    {
        var id = Guid.NewGuid();
        var timestamp = DateTimeOffset.UtcNow.AddSeconds(-120);
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            db.Devices.Add(new Device { Id = id, EmployeeId = _employeeId, AgentId = "synthetic-three-minute", ComputerName = "SYNTHETIC-THREE-MINUTE", Status = DeviceStatuses.Active, LastSeenAtUtc = timestamp });
            db.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), DeviceId = id, EventId = Guid.NewGuid(), EventType = "activity.status", OccurredAtUtc = timestamp, ReceivedAtUtc = timestamp, PayloadJson = "{\"state\":\"active\",\"sampleIntervalSeconds\":180}" });
            await db.SaveChangesAsync();
        }
        await LoginAsync("admin@test.local", Password);
        var rows = await _client!.GetFromJsonAsync<List<DashboardRow>>("/api/dashboard?includeDetails=false");
        var row = Assert.Single(rows!, item => item.DeviceId == id);
        Assert.Equal("На связи", row.Status);
        Assert.Equal("Активен", row.ActivityState);
    }

    [Fact]
    public async Task Synthetic_dashboard_100_devices_full_day_reports_http_latency()
    {
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.Local).DateTime.AddDays(-2));
        var start = WorkControl.Api.Modules.Telemetry.ActivityDay.Create(date, DateTimeOffset.UtcNow, TimeZoneInfo.Local)!.Start;
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            var groupId = await db.WorkGroups.Select(x => x.Id).FirstAsync();
            var ids = new List<Guid>();
            for (var n = 0; n < 100; n++)
            {
                var employee = new Employee { Id = Guid.NewGuid(), WorkGroupId = groupId, DisplayName = $"SYNTHETIC-FULL-{n:000}" };
                var device = new Device { Id = Guid.NewGuid(), EmployeeId = employee.Id, AgentId = $"synthetic-full-{n}", ComputerName = $"SYNTHETIC-FULL-{n:000}", Status = DeviceStatuses.Active };
                ids.Add(device.Id); db.Employees.Add(employee); db.Devices.Add(device);
            }
            await db.SaveChangesAsync(); db.ChangeTracker.Clear(); await db.Database.OpenConnectionAsync();
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            using (var transaction = connection.BeginTransaction())
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO AgentEvents(Id,DeviceId,EventId,EventType,OccurredAtUtc,ReceivedAtUtc,OccurredAtTicks,ReceivedAtTicks,IdlePeriodAnswered,PayloadJson) VALUES($id,$device,$event,'activity.status',$time,$time,$ticks,$ticks,0,$payload)";
                foreach (var name in new[] { "$id", "$device", "$event", "$time", "$ticks", "$payload" }) command.Parameters.Add(new SqliteParameter(name, ""));
                command.Parameters["$payload"].Value = "{\"state\":\"active\",\"sessionId\":\"00000000-0000-0000-0000-000000000022\",\"testMode\":\"synthetic\",\"idleSeconds\":0}";
                foreach (var device in ids)
                {
                    command.Parameters["$device"].Value = device;
                    for (var i = 0; i < 2880; i++)
                    {
                        var time = start.AddSeconds(i * 30);
                        command.Parameters["$id"].Value = Guid.NewGuid(); command.Parameters["$event"].Value = Guid.NewGuid();
                        command.Parameters["$time"].Value = time; command.Parameters["$ticks"].Value = time.UtcTicks;
                        command.ExecuteNonQuery();
                    }
                }
                transaction.Commit();
            }
            await db.Database.CloseConnectionAsync();
        }
        await LoginAsync("admin@test.local", Password);
        var elapsed = new List<double>(); var sizes = new List<int>();
        for (var i = 0; i < 13; i++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var response = await _client!.GetAsync($"/api/dashboard?includeDetails=false&date={date:yyyy-MM-dd}");
            var content = await response.Content.ReadAsByteArrayAsync(); watch.Stop(); response.EnsureSuccessStatusCode();
            if (i == 0)
            {
                using var json = System.Text.Json.JsonDocument.Parse(content);
                Assert.Equal(100, json.RootElement.EnumerateArray().Count(row => row.GetProperty("hasDevice").GetBoolean()));
            }
            if (i >= 3) { elapsed.Add(watch.Elapsed.TotalMilliseconds); sizes.Add(content.Length); }
        }
        elapsed.Sort(); Assert.All(sizes, size => Assert.True(size > 0));
        _output.WriteLine($"100 synthetic devices, 2880 events/device; 3 warmups and 10 sequential in-process HTTP responses: median={elapsed[4]:F1}ms empirical p95={elapsed[9]:F1}ms, response={sizes[0]} bytes. Small sample; no real network/TLS or production data.");
    }

    [Fact]
    public async Task Synthetic_dashboard_100_devices_reports_http_latency_and_response_size()
    {
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            var groupId = await db.WorkGroups.Select(x => x.Id).FirstAsync();
            var now = DateTimeOffset.UtcNow;
            for (var n = 0; n < 100; n++)
            {
                var employee = new Employee { Id = Guid.NewGuid(), WorkGroupId = groupId, DisplayName = $"SYNTHETIC-{n:000}" };
                var device = new Device { Id = Guid.NewGuid(), EmployeeId = employee.Id, AgentId = $"synthetic-load-{n}", ComputerName = $"SYNTHETIC-{n:000}", Status = DeviceStatuses.Active };
                db.Employees.Add(employee); db.Devices.Add(device);
                for (var i = 0; i < 30; i++)
                {
                    var time = now.AddSeconds(-30 * i);
                    db.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), DeviceId = device.Id, EventId = Guid.NewGuid(), EventType = "activity.status", OccurredAtUtc = time,
                        ReceivedAtUtc = time, PayloadJson = "{\"state\":\"active\",\"testMode\":\"synthetic\"}" });
                }
            }
            await db.SaveChangesAsync();
        }
        await LoginAsync("admin@test.local", Password);
        var times = new List<double>(); var sizes = new List<int>();
        for (var i = 0; i < 25; i++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var response = await _client!.GetAsync("/api/dashboard?includeDetails=false");
            var content = await response.Content.ReadAsByteArrayAsync(); watch.Stop();
            response.EnsureSuccessStatusCode();
            if (i == 0)
            {
                using var json = System.Text.Json.JsonDocument.Parse(content);
                Assert.Equal(100, json.RootElement.EnumerateArray().Count(row => row.GetProperty("hasDevice").GetBoolean()));
            }
            if (i >= 5) { times.Add(watch.Elapsed.TotalMilliseconds); sizes.Add(content.Length); }
        }
        times.Sort(); Assert.All(sizes, x => Assert.True(x > 0));
        _output.WriteLine($"100 devices, 30 events each; 20 warmed sequential in-process HTTP dashboard requests: median={times[9]:F3}ms p95={times[18]:F3}ms; response={sizes[0]} bytes. No network/TLS or concurrent clients.");
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        process.Refresh(); var cpuBefore = process.TotalProcessorTime;
        async Task<double> ConcurrentRequest()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var response = await _client!.GetAsync("/api/dashboard?includeDetails=false");
            var content = await response.Content.ReadAsByteArrayAsync(); watch.Stop();
            response.EnsureSuccessStatusCode(); Assert.True(content.Length > 0);
            return watch.Elapsed.TotalMilliseconds;
        }
        var parallel = new List<double>(); var total = System.Diagnostics.Stopwatch.StartNew();
        for (var wave = 0; wave < 4; wave++)
            parallel.AddRange(await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ConcurrentRequest())));
        total.Stop(); parallel.Sort();
        process.Refresh(); var cpuUsed = process.TotalProcessorTime - cpuBefore;
        long FileBytes(string suffix) { var path = _databasePath + suffix; return File.Exists(path) ? new FileInfo(path).Length : 0; }
        _output.WriteLine($"Same fixture, 4 waves of 5 concurrent requests: median={parallel[9]:F3}ms p95={parallel[18]:F3}ms; total={total.Elapsed.TotalMilliseconds:F3}ms. No network/TLS.");
        _output.WriteLine($"Entire test process during waves: cpu={cpuUsed.TotalMilliseconds:F3}ms, workingSetAfter={process.WorkingSet64} bytes, privateAfter={process.PrivateMemorySize64} bytes; synthetic db={FileBytes("")} wal={FileBytes("-wal")} shm={FileBytes("-shm")} bytes. End snapshots, not peaks or production service metrics.");
    }

    [Fact]
    public async Task Protected_enrollment_approval_event_duplicate_dashboard_logout_form_one_chain()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client!.GetAsync("/api/dashboard")).StatusCode);
        await LoginAsync("admin@test.local", Password);

        var enrollmentResponse = await PostCsrfAsync("/api/admin/enrollments");
        enrollmentResponse.EnsureSuccessStatusCode();
        var enrollment = await enrollmentResponse.Content.ReadFromJsonAsync<CreateEnrollmentResponse>();
        Assert.NotNull(enrollment);

        var enrolledResponse = await _client.PostAsJsonAsync("/api/agent/v1/enroll", new EnrollAgentRequest(enrollment.Code, "INTEGRATION-PC"));
        enrolledResponse.EnsureSuccessStatusCode();
        var enrolled = await enrolledResponse.Content.ReadFromJsonAsync<EnrollAgentResponse>();
        Assert.NotNull(enrolled); Assert.Equal(DeviceStatuses.Pending, enrolled.Status);
        async Task<HttpResponseMessage> MyActivity(Guid key, string secret, string query = "")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/agent/v1/my-activity" + query);
            request.Headers.Authorization = new AuthenticationHeaderValue("WorkControl", $"{key}.{secret}");
            return await _client.SendAsync(request);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await MyActivity(enrolled.KeyId, enrolled.Secret)).StatusCode);
        var pending = await _client.GetFromJsonAsync<List<PendingDeviceResponse>>("/api/admin/devices/pending");
        Assert.Contains(pending!, device => device.DeviceId == enrolled.DeviceId && device.ComputerName == "INTEGRATION-PC");
        var employees = await _client.GetFromJsonAsync<List<EmployeeOptionResponse>>("/api/admin/employees");
        Assert.Contains(employees!, employee => employee.Id == _employeeId);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("/api/agent/v1/enroll", new EnrollAgentRequest(enrollment.Code, "REPLAY-PC"))).StatusCode);
        var expired = await (await PostCsrfAsync("/api/admin/enrollments")).Content.ReadFromJsonAsync<CreateEnrollmentResponse>(); Assert.NotNull(expired);
        using (var expireScope = _factory!.Services.CreateScope())
        {
            var db = expireScope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            var record = await db.DeviceEnrollments.SingleAsync(x => x.UsedAtUtc == null); record.ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1); await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("/api/agent/v1/enroll", new EnrollAgentRequest(expired!.Code, "EXPIRED-PC"))).StatusCode);

        var activityEvent = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow,
            "{\"state\":\"idle\",\"idleSeconds\":65,\"longAbsence\":false}");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAgentEventAsync(enrolled, activityEvent)).StatusCode);
        var approval = await PostCsrfAsync($"/api/admin/devices/{enrolled.DeviceId}/approve", new ApproveDeviceRequest(_employeeId));
        Assert.Equal(HttpStatusCode.NoContent, approval.StatusCode);

        var first = await SendAgentEventAsync(enrolled, activityEvent); first.EnsureSuccessStatusCode();
        var firstReceipt = await first.Content.ReadFromJsonAsync<AgentEventResponse>(); Assert.NotNull(firstReceipt);
        Assert.False(firstReceipt.Duplicate);
        var duplicate = await SendAgentEventAsync(enrolled, activityEvent); duplicate.EnsureSuccessStatusCode();
        var duplicateReceipt = await duplicate.Content.ReadFromJsonAsync<AgentEventResponse>(); Assert.NotNull(duplicateReceipt);
        Assert.True(duplicateReceipt.Duplicate);
        Assert.Equal(firstReceipt.ReceivedAtUtc, duplicateReceipt.ReceivedAtUtc);
        using var conflict = await SendAgentEventAsync(enrolled, activityEvent with { PayloadJson = "{\"state\":\"active\"}" });
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.DoesNotContain("receivedAtUtc", await conflict.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAgentEventAsync(enrolled, activityEvent with { EventId = Guid.NewGuid(), PayloadJson = "not-json" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAgentEventAsync(enrolled, activityEvent with { EventId = Guid.NewGuid(), OccurredAtUtc = DateTimeOffset.UtcNow.AddHours(1) })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAgentEventAsync(enrolled, activityEvent with { EventId = Guid.NewGuid(), OccurredAtUtc = DateTimeOffset.UtcNow.AddDays(-8) })).StatusCode);
        var oversizedUtf8Payload = $"\"{new string('я', 33_000)}\"";
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAgentEventAsync(enrolled,
            activityEvent with { EventId = Guid.NewGuid(), PayloadJson = oversizedUtf8Payload })).StatusCode);

        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            Assert.Equal(1, await db.AgentEvents.CountAsync(x => x.EventId == activityEvent.EventId));
            Assert.DoesNotContain(await db.AuditEvents.Select(x => x.Details).ToListAsync(), x => x?.Contains(enrolled.Secret) == true);
        }
        var rows = await _client.GetFromJsonAsync<List<DashboardRow>>("/api/dashboard");
        Assert.Equal("INTEGRATION-PC", Assert.Single(rows!, row => row.HasDevice).Computer);
        Assert.NotNull(Assert.Single(rows!, row => row.HasDevice).Timeline);
        var summaries = await _client.GetFromJsonAsync<List<DashboardRow>>("/api/dashboard?includeDetails=false");
        Assert.All(summaries!, row => Assert.Null(row.Timeline));
        var summaryRow = Assert.Single(summaries!, row => row.HasDevice);
        Assert.Equal(enrolled.DeviceId, summaryRow.DeviceId);
        Assert.Equal(Assert.Single(rows!, row => row.HasDevice).ActiveSeconds, summaryRow.ActiveSeconds);
        var detailRows = await _client.GetFromJsonAsync<List<DashboardRow>>($"/api/dashboard?includeDetails=true&deviceId={enrolled.DeviceId}");
        Assert.NotNull(Assert.Single(detailRows!).Timeline);
        Assert.Empty((await _client.GetFromJsonAsync<List<DashboardRow>>($"/api/dashboard?deviceId={Guid.NewGuid()}"))!);
        var rowTimeline = Assert.Single(rows!, row => row.HasDevice).Timeline; Assert.NotNull(rowTimeline);
        Assert.All(rowTimeline.Segments, segment => Assert.Equal("unknown", segment.Kind));
        var foreignDeviceId = Guid.NewGuid();
        using (var foreignScope = _factory!.Services.CreateScope())
        {
            var db = foreignScope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            db.Devices.Add(new Device { Id = foreignDeviceId, AgentId = "other-test-agent", ComputerName = "OTHER-PC", Status = DeviceStatuses.Active });
            var foreignTime = DateTimeOffset.UtcNow.AddDays(-1);
            foreach (var time in new[] { foreignTime, foreignTime.AddSeconds(30) })
                db.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), DeviceId = foreignDeviceId, EventId = Guid.NewGuid(), EventType = "activity.status", OccurredAtUtc = time, ReceivedAtUtc = time, PayloadJson = "{\"state\":\"active\",\"idleSeconds\":0}" });
            await db.SaveChangesAsync();
        }
        var selfResponse = await MyActivity(enrolled.KeyId, enrolled.Secret, $"?date={DateOnly.FromDateTime(DateTime.Now.AddDays(-1)):yyyy-MM-dd}&deviceId={foreignDeviceId}");
        selfResponse.EnsureSuccessStatusCode();
        var self = await selfResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.False(self.TryGetProperty("employee", out _));
        Assert.False(self.TryGetProperty("group", out _));
        var historicalDate = DateOnly.FromDateTime(DateTime.Now.AddDays(-1));
        var history = await _client.GetFromJsonAsync<List<DashboardRow>>($"/api/dashboard?date={historicalDate:yyyy-MM-dd}");
        var historyTimeline = Assert.Single(history!, row => row.HasDevice).Timeline; Assert.NotNull(historyTimeline);
        Assert.NotNull(historyTimeline.FullDayEndUtc);
        Assert.Equal(historyTimeline.FullDayEndUtc, self.GetProperty("timeline").GetProperty("fullDayEndUtc").GetDateTimeOffset());
        Assert.Equal(Assert.Single(history!, row => row.HasDevice).ActiveSeconds, self.GetProperty("activeSeconds").GetInt64());
        Assert.Equal(Assert.Single(history!, row => row.HasDevice).IdleSeconds, self.GetProperty("idleSeconds").GetInt64());
        Assert.Equal(Assert.Single(history!, row => row.HasDevice).UnknownSeconds, self.GetProperty("unknownSeconds").GetInt64());
        Assert.Equal(historyTimeline.Segments.Count, self.GetProperty("timeline").GetProperty("segments").GetArrayLength());
        var ownSegments = self.GetProperty("timeline").GetProperty("segments").EnumerateArray().ToArray();
        for (var i = 0; i < ownSegments.Length; i++)
        {
            var expected = historyTimeline.Segments[i];
            Assert.Equal(expected.StartUtc, ownSegments[i].GetProperty("startUtc").GetDateTimeOffset());
            Assert.Equal(expected.EndUtc, ownSegments[i].GetProperty("endUtc").GetDateTimeOffset());
            Assert.Equal(expected.Kind, ownSegments[i].GetProperty("kind").GetString());
        }
        using (var suspendedScope = _factory!.Services.CreateScope())
        {
            var db = suspendedScope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            var device = await db.Devices.SingleAsync(x => x.Id == enrolled.DeviceId);
            device.Status = DeviceStatuses.Suspended;
            await db.SaveChangesAsync();
            Assert.Equal(HttpStatusCode.Unauthorized, (await MyActivity(enrolled.KeyId, enrolled.Secret)).StatusCode);
            device.Status = DeviceStatuses.Active;
            await db.SaveChangesAsync();
        }
        var futureDate = DateOnly.FromDateTime(DateTime.Now.AddDays(1));
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync($"/api/dashboard?date={futureDate:yyyy-MM-dd}")).StatusCode);
        var explanation = new AgentEventRequest(Guid.NewGuid(), "idle.explanation", DateTimeOffset.UtcNow, "{\"text\":\"Тестовый ответ\"}");
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAgentEventAsync(enrolled, explanation with { EventId = Guid.NewGuid(), PayloadJson = "{\"text\":\"\"}" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAgentEventAsync(enrolled, explanation with { EventId = Guid.NewGuid(), PayloadJson = "{\"text\":\"" + new string('x', 1001) + "\"}" })).StatusCode);
        (await SendAgentEventAsync(enrolled, explanation)).EnsureSuccessStatusCode();
        (await SendAgentEventAsync(enrolled, explanation)).EnsureSuccessStatusCode();
        var explanations = await _client.GetFromJsonAsync<System.Text.Json.JsonElement[]>("/api/admin/idle-explanations");
        Assert.Equal("Тестовый ответ", Assert.Single(explanations!).GetProperty("text").GetString());
        var periodId = Guid.NewGuid();
        var pendingPeriod = new AgentEventRequest(Guid.NewGuid(), "idle.period", DateTimeOffset.UtcNow, $"{{\"idlePeriodId\":\"{periodId}\",\"status\":\"pending\",\"text\":null}}");
        (await SendAgentEventAsync(enrolled, pendingPeriod)).EnsureSuccessStatusCode();
        var dismissed = pendingPeriod with { EventId = Guid.NewGuid(), OccurredAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(10), PayloadJson = $"{{\"idlePeriodId\":\"{periodId}\",\"status\":\"dismissed\",\"text\":null}}" };
        (await SendAgentEventAsync(enrolled, dismissed)).EnsureSuccessStatusCode();
        (await SendAgentEventAsync(enrolled, dismissed)).EnsureSuccessStatusCode();
        explanations = await _client.GetFromJsonAsync<System.Text.Json.JsonElement[]>("/api/admin/idle-explanations");
        Assert.Equal(2, explanations!.Length);
        Assert.Single(explanations, x => x.GetProperty("status").GetString() == "dismissed");

        var answered = pendingPeriod with { EventId = Guid.NewGuid(), PayloadJson = $"{{\"idlePeriodId\":\"{periodId}\",\"status\":\"answered\",\"text\":\"Синтетический ответ\"}}" };
        (await SendAgentEventAsync(enrolled, answered)).EnsureSuccessStatusCode();
        (await SendAgentEventAsync(enrolled, pendingPeriod with { EventId = Guid.NewGuid(), OccurredAtUtc = DateTimeOffset.UtcNow })).EnsureSuccessStatusCode();
        explanations = await _client.GetFromJsonAsync<System.Text.Json.JsonElement[]>($"/api/admin/idle-explanations?employeeId={_employeeId}");
        Assert.Equal("answered", Assert.Single(explanations!, x => x.GetProperty("text").GetString() == "Синтетический ответ").GetProperty("status").GetString());
        var firstPage = await _client.GetFromJsonAsync<System.Text.Json.JsonElement[]>("/api/admin/idle-explanations?limit=1&offset=0");
        var secondPage = await _client.GetFromJsonAsync<System.Text.Json.JsonElement[]>("/api/admin/idle-explanations?limit=1&offset=1");
        Assert.NotEqual(Assert.Single(firstPage!).GetProperty("eventId").GetGuid(), Assert.Single(secondPage!).GetProperty("eventId").GetGuid());
        Assert.Empty((await _client.GetFromJsonAsync<System.Text.Json.JsonElement[]>($"/api/admin/idle-explanations?employeeId={Guid.NewGuid()}"))!);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/admin/idle-explanations?limit=501")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/admin/idle-explanations?offset=-1")).StatusCode);

        using var rotateRequest = new HttpRequestMessage(HttpMethod.Post, "/api/agent/v1/credentials/rotate");
        rotateRequest.Headers.Authorization = new AuthenticationHeaderValue("WorkControl", $"{enrolled.KeyId}.{enrolled.Secret}");
        var rotateResponse = await _client.SendAsync(rotateRequest); rotateResponse.EnsureSuccessStatusCode();
        var rotated = await rotateResponse.Content.ReadFromJsonAsync<RotateCredentialResponse>(); Assert.NotNull(rotated);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAgentEventAsync(enrolled, activityEvent with { EventId = Guid.NewGuid() })).StatusCode);
        var rotatedEvent = activityEvent with { EventId = Guid.NewGuid() };
        Assert.True((await SendAgentEventAsync(rotated!.KeyId, rotated.Secret, rotatedEvent)).IsSuccessStatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await PostCsrfAsync($"/api/admin/devices/{enrolled.DeviceId}/revoke")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await MyActivity(rotated.KeyId, rotated.Secret)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAgentEventAsync(rotated.KeyId, rotated.Secret, activityEvent with { EventId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync("/api/telemetry/events", activityEvent)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync("/api/devices/register", new { })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await PostCsrfAsync("/api/auth/logout")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/admin/idle-explanations")).StatusCode);
    }

    [Fact]
    public async Task Invalid_login_is_audited_and_csrf_is_required()
    {
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client!.PostAsJsonAsync("/api/agent/v1/enroll", new EnrollAgentRequest("", ""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client!.PostAsJsonAsync("/api/auth/login", new LoginRequest("admin@test.local", Password))).StatusCode);
        var token = await GetCsrfAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new LoginRequest("admin@test.local", "Wrong-password-123!")) };
        request.Headers.Add("X-CSRF-TOKEN", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client!.SendAsync(request)).StatusCode);
        for (var attempt = 0; attempt < 4; attempt++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostCsrfAsync("/api/auth/login", new LoginRequest("admin@test.local", "Wrong-password-123!"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostCsrfAsync("/api/auth/login", new LoginRequest("admin@test.local", Password))).StatusCode);
        using var scope = _factory!.Services.CreateScope();
        Assert.Contains(await scope.ServiceProvider.GetRequiredService<WorkControlDbContext>().AuditEvents.ToListAsync(), x => x.Action == "user.login" && !x.Success);
    }

    [Fact]
    public async Task Admin_can_create_employee_in_existing_group_with_csrf()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client!.GetAsync("/api/admin/work-groups")).StatusCode);
        await LoginAsync("admin@test.local", Password);
        var groups = await _client.GetFromJsonAsync<List<WorkGroupOptionResponse>>("/api/admin/work-groups");
        var group = Assert.Single(groups!);
        var input = new CreateEmployeeRequest("Тестов", "Тест", "Тестович", "Тестовое подразделение", "Тестовая группа", "Специалист", "+70000000000", "test@example.test");
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync("/api/admin/employees", input)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostCsrfAsync("/api/admin/employees", input with { LastName = "   " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostCsrfAsync("/api/admin/employees", input with { MiddleName = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostCsrfAsync("/api/admin/employees", input with { Department = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostCsrfAsync("/api/admin/employees", input with { Group = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostCsrfAsync("/api/admin/employees", input with { JobTitle = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostCsrfAsync("/api/admin/employees", input with { FirstName = new string('x', 81) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostCsrfAsync("/api/admin/employees", input with { Email = "не-почта" })).StatusCode);
        var response = await PostCsrfAsync("/api/admin/employees", input);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<EmployeeOptionResponse>();
        Assert.NotNull(created); Assert.Equal("Тестов Тест Тестович", created.DisplayName); Assert.Equal("Тестовая группа", created.Group);
        var employees = await _client.GetFromJsonAsync<List<EmployeeOptionResponse>>("/api/admin/employees");
        Assert.Contains(employees!, item => item.Id == created.Id);
        var second = await PostCsrfAsync("/api/admin/employees", input with { LastName = "Другой", Department = "ТЕСТОВОЕ ПОДРАЗДЕЛЕНИЕ", Group = "ТЕСТОВАЯ ГРУППА", Phone = null, Email = null });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var beforeApproval = await _client.GetFromJsonAsync<List<DashboardRow>>("/api/dashboard");
        var unassigned = Assert.Single(beforeApproval!, row => row.Employee == created.DisplayName);
        Assert.False(unassigned.HasDevice);
        Assert.Null(unassigned.ActiveSeconds);
        Assert.Null(unassigned.UnknownSeconds);
        Assert.Null(unassigned.Timeline);
        var structure = await _client.GetFromJsonAsync<System.Text.Json.JsonElement[]>("/api/admin/organization-structure");
        var department = Assert.Single(structure!);
        Assert.Equal(input.Department, department.GetProperty("name").GetString());
        Assert.Equal(input.Group, Assert.Single(department.GetProperty("groups").EnumerateArray()).GetString());
        var enrollment = await (await PostCsrfAsync("/api/admin/enrollments")).Content.ReadFromJsonAsync<CreateEnrollmentResponse>();
        Assert.NotNull(enrollment);
        var enrolled = await (await _client.PostAsJsonAsync("/api/agent/v1/enroll", new EnrollAgentRequest(enrollment.Code, "NEW-EMPLOYEE-PC"))).Content.ReadFromJsonAsync<EnrollAgentResponse>();
        Assert.NotNull(enrolled);
        Assert.Equal(HttpStatusCode.NoContent, (await PostCsrfAsync($"/api/admin/devices/{enrolled.DeviceId}/approve", new ApproveDeviceRequest(created.Id))).StatusCode);
        var afterApproval = await _client.GetFromJsonAsync<List<DashboardRow>>("/api/dashboard");
        Assert.Single(afterApproval!, row => row.Employee == created.DisplayName && row.HasDevice && row.Computer == "NEW-EMPLOYEE-PC");
        Assert.DoesNotContain(afterApproval!, row => row.Employee == created.DisplayName && !row.HasDevice);
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
        Assert.True(await db.Employees.AnyAsync(item => item.Id == created.Id && item.LastName == input.LastName && item.FirstName == input.FirstName && item.MiddleName == input.MiddleName && item.JobTitle == input.JobTitle && item.Phone == input.Phone && item.Email == input.Email && item.WorkGroup!.Name == input.Group && item.WorkGroup.Department!.Name == input.Department));
        Assert.Equal(1, await db.Departments.CountAsync(item => item.Name == input.Department));
        Assert.Equal(1, await db.WorkGroups.CountAsync(item => item.Name == input.Group));
        Assert.True(await db.Devices.AnyAsync(item => item.Id == enrolled.DeviceId && item.EmployeeId == created.Id));
        Assert.True(await db.AuditEvents.AnyAsync(item => item.Action == "employee.created" && item.Details == null));
    }

    [Fact]
    public async Task Employee_edit_enrollment_binding_and_archival_preserve_history_and_revoke_access()
    {
        await LoginAsync("admin@test.local", Password);
        Assert.NotNull(_client);
        var input = new CreateEmployeeRequest("Тестов", "Тест", "Тестович", "Отдел", "Группа", "Специалист", null, null);
        var employee = await (await PostCsrfAsync("/api/admin/employees", input)).Content.ReadFromJsonAsync<EmployeeOptionResponse>();
        Assert.NotNull(employee);
        var other = await (await PostCsrfAsync("/api/admin/employees", input with { LastName = "Другой" })).Content.ReadFromJsonAsync<EmployeeOptionResponse>();
        Assert.NotNull(other);
        Assert.Equal(HttpStatusCode.Conflict, (await PostCsrfAsync($"/api/admin/employees/{employee.Id}", input with { Group = "Другая группа" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostCsrfAsync($"/api/admin/employees/{employee.Id}", input with { Department = "Другой отдел" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostCsrfAsync($"/api/admin/employees/{employee.Id}", input with { JobTitle = "Новая должность" })).StatusCode);
        var details = await _client!.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/admin/employees/{employee.Id}");
        Assert.Equal("Новая должность", details.GetProperty("jobTitle").GetString());
        var enrollment = await (await PostCsrfAsync($"/api/admin/employees/{employee.Id}/enrollment")).Content.ReadFromJsonAsync<CreateEnrollmentResponse>();
        Assert.NotNull(enrollment);
        var device = await (await _client.PostAsJsonAsync("/api/agent/v1/enroll", new EnrollAgentRequest(enrollment.Code, "BOUND-PC"))).Content.ReadFromJsonAsync<EnrollAgentResponse>();
        Assert.NotNull(device);
        Assert.Equal(HttpStatusCode.NotFound, (await PostCsrfAsync($"/api/admin/devices/{device.DeviceId}/approve", new ApproveDeviceRequest(other.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostCsrfAsync($"/api/admin/devices/{device.DeviceId}/approve", new ApproveDeviceRequest(employee.Id))).StatusCode);
        using (var historyScope = _factory!.Services.CreateScope())
        {
            var historyDb = historyScope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            historyDb.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), DeviceId = device.DeviceId, EventId = Guid.NewGuid(), EventType = "activity.status", OccurredAtUtc = DateTimeOffset.UtcNow, ReceivedAtUtc = DateTimeOffset.UtcNow, PayloadJson = "{\"state\":\"active\",\"idleSeconds\":0}" });
            await historyDb.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Conflict, (await PostCsrfAsync($"/api/admin/employees/{employee.Id}", input with { Group = "Другая группа" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostCsrfAsync($"/api/admin/employees/{employee.Id}/archive")).StatusCode);
        var archive = await _client.GetFromJsonAsync<List<DashboardRow>>("/api/dashboard?archived=true");
        Assert.Contains(archive!, row => row.EmployeeId == employee.Id && row.Computer == "BOUND-PC" && row.Timeline!.Segments.Count > 0);
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
        Assert.True(await db.Employees.AnyAsync(x => x.Id == employee.Id && x.IsArchived));
        Assert.True(await db.Devices.AnyAsync(x => x.Id == device.DeviceId && x.EmployeeId == employee.Id && x.Status == DeviceStatuses.Revoked));
        Assert.False(await db.AgentCredentials.AnyAsync(x => x.DeviceId == device.DeviceId && x.RevokedAtUtc == null));
        Assert.True(await db.AgentEvents.AnyAsync(x => x.DeviceId == device.DeviceId));
    }

    [Fact]
    public async Task Employee_deletion_requires_confirmation_and_removes_only_their_data()
    {
        var deviceId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            var groupId = await db.Employees.Where(x => x.Id == _employeeId).Select(x => x.WorkGroupId).SingleAsync();
            db.Employees.Add(new Employee { Id = otherId, WorkGroupId = groupId, DisplayName = "Другой сотрудник" });
            db.Devices.Add(new Device { Id = deviceId, EmployeeId = _employeeId, AgentId = "delete-test", ComputerName = "DELETE-PC", Status = DeviceStatuses.Active });
            db.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), DeviceId = deviceId, EventId = Guid.NewGuid(), EventType = "idle.explanation", OccurredAtUtc = DateTimeOffset.UtcNow, ReceivedAtUtc = DateTimeOffset.UtcNow, PayloadJson = "{\"text\":\"ответ\"}" });
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client!.GetAsync($"/api/admin/employees/{_employeeId}/devices")).StatusCode);
        await LoginAsync("admin@test.local", Password);
        var devices = await _client.GetFromJsonAsync<List<EmployeeDeviceResponse>>($"/api/admin/employees/{_employeeId}/devices");
        Assert.Contains(devices!, item => item.DeviceId == deviceId);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostCsrfAsync($"/api/admin/employees/{_employeeId}/delete", new DeleteEmployeeRequest("no"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostCsrfAsync($"/api/admin/employees/{_employeeId}/delete", new DeleteEmployeeRequest("DELETE"))).StatusCode);
        using var check = _factory!.Services.CreateScope();
        var result = check.ServiceProvider.GetRequiredService<WorkControlDbContext>();
        Assert.False(await result.Employees.AnyAsync(x => x.Id == _employeeId));
        Assert.False(await result.Devices.AnyAsync(x => x.Id == deviceId));
        Assert.False(await result.AgentEvents.AnyAsync(x => x.DeviceId == deviceId));
        Assert.True(await result.Employees.AnyAsync(x => x.Id == otherId));
        Assert.True(await result.AuditEvents.AnyAsync(x => x.Action == "employee.deleted"));
    }

    [Fact]
    public async Task Concurrent_employee_deletion_and_event_leaves_no_employee_data_or_access()
    {
        await LoginAsync("admin@test.local", Password);
        var enrollment = await (await PostCsrfAsync($"/api/admin/employees/{_employeeId}/enrollment")).Content.ReadFromJsonAsync<CreateEnrollmentResponse>();
        Assert.NotNull(enrollment);
        var enrolled = await (await _client!.PostAsJsonAsync("/api/agent/v1/enroll", new EnrollAgentRequest(enrollment.Code, "SYNTHETIC-RACE-PC"))).Content.ReadFromJsonAsync<EnrollAgentResponse>();
        Assert.NotNull(enrolled);
        Assert.Equal(HttpStatusCode.NoContent, (await PostCsrfAsync($"/api/admin/devices/{enrolled.DeviceId}/approve", new ApproveDeviceRequest(_employeeId))).StatusCode);
        var item = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow, "{\"state\":\"active\"}");
        var deletion = PostCsrfAsync($"/api/admin/employees/{_employeeId}/delete", new DeleteEmployeeRequest("DELETE"));
        var eventRequest = SendAgentEventAsync(enrolled, item);
        await Task.WhenAll(deletion, eventRequest);
        Assert.Equal(HttpStatusCode.NoContent, (await deletion).StatusCode);
        Assert.Contains((await eventRequest).StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAgentEventAsync(enrolled, item)).StatusCode);
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
        Assert.False(await db.Employees.AnyAsync(x => x.Id == _employeeId));
        Assert.False(await db.Devices.AnyAsync(x => x.Id == enrolled.DeviceId));
        Assert.False(await db.AgentEvents.AnyAsync(x => x.DeviceId == enrolled.DeviceId));
        Assert.False(await db.AgentCredentials.AnyAsync(x => x.DeviceId == enrolled.DeviceId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Employee_deletion_and_event_obey_both_transaction_orders(bool eventFirst)
    {
        await LoginAsync("admin@test.local", Password);
        var enrollment = await (await PostCsrfAsync($"/api/admin/employees/{_employeeId}/enrollment")).Content.ReadFromJsonAsync<CreateEnrollmentResponse>();
        var enrolled = await (await _client!.PostAsJsonAsync("/api/agent/v1/enroll", new EnrollAgentRequest(enrollment!.Code, "SYNTHETIC-GATED-PC"))).Content.ReadFromJsonAsync<EnrollAgentResponse>();
        Assert.NotNull(enrolled);
        Assert.Equal(HttpStatusCode.NoContent, (await PostCsrfAsync($"/api/admin/devices/{enrolled.DeviceId}/approve", new ApproveDeviceRequest(_employeeId))).StatusCode);
        var csrf = await GetCsrfAsync();
        var item = new AgentEventRequest(Guid.NewGuid(), "activity.status", DateTimeOffset.UtcNow, "{\"state\":\"active\"}");
        _deletionGate.EventFirst = eventFirst;
        async Task<HttpResponseMessage> Delete()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/employees/{_employeeId}/delete") { Content = JsonContent.Create(new DeleteEmployeeRequest("DELETE")) };
            request.Headers.Add("X-CSRF-TOKEN", csrf);
            return await _client!.SendAsync(request);
        }
        var first = Task.Run(() => eventFirst ? SendAgentEventAsync(enrolled, item) : Delete());
        Task<HttpResponseMessage>? second = null;
        try
        {
            await _deletionGate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            second = Task.Run(() => { started.SetResult(); return eventFirst ? Delete() : SendAgentEventAsync(enrolled, item); });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(150);
            Assert.False(second.IsCompleted);
        }
        finally { _deletionGate.Release.TrySetResult(); }
        using var firstResponse = await first.WaitAsync(TimeSpan.FromSeconds(15));
        using var secondResponse = await second!.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(eventFirst ? HttpStatusCode.OK : HttpStatusCode.NoContent, firstResponse.StatusCode);
        if (eventFirst) Assert.Equal(HttpStatusCode.NoContent, secondResponse.StatusCode);
        else Assert.Contains(secondResponse.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        using var after = await SendAgentEventAsync(enrolled, item);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
        Assert.False(await db.Employees.AnyAsync(x => x.Id == _employeeId));
        Assert.False(await db.Devices.AnyAsync(x => x.Id == enrolled.DeviceId));
        Assert.False(await db.AgentEvents.AnyAsync(x => x.DeviceId == enrolled.DeviceId));
        Assert.False(await db.AgentCredentials.AnyAsync(x => x.DeviceId == enrolled.DeviceId));
        Assert.False(await db.DeviceEnrollments.AnyAsync(x => x.EmployeeId == _employeeId));
        Assert.Equal(1, await db.AuditEvents.CountAsync(x => x.Action == "employee.deleted"));
    }

    private sealed class DeletionRaceGate : SaveChangesInterceptor
    {
        public bool? EventFirst { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var entries = eventData.Context!.ChangeTracker;
            var hold = EventFirst == true ? entries.Entries<AgentEvent>().Any(e => e.State == EntityState.Added) :
                EventFirst == false && entries.Entries<AuditEvent>().Any(e => e.State == EntityState.Added && e.Entity.Action == "employee.deleted");
            if (hold) { Entered.TrySetResult(); await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken); }
            return result;
        }
    }

    [Fact]
    public async Task Idle_explanations_are_filtered_by_employee_before_the_limit()
    {
        Assert.NotNull(_client);
        Guid otherId;
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            var groupId = await db.Employees.Where(x => x.Id == _employeeId).Select(x => x.WorkGroupId).SingleAsync();
            otherId = Guid.NewGuid();
            db.Employees.Add(new Employee { Id = otherId, WorkGroupId = groupId, DisplayName = "Другой сотрудник" });
            var own = new Device { Id = Guid.NewGuid(), EmployeeId = _employeeId, AgentId = "explanation-own", ComputerName = "OWN-PC", Status = DeviceStatuses.Active };
            var other = new Device { Id = Guid.NewGuid(), EmployeeId = otherId, AgentId = "explanation-other", ComputerName = "OTHER-PC", Status = DeviceStatuses.Active };
            db.Devices.AddRange(own, other);
            foreach (var device in new[] { own, other }) db.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), EventId = Guid.NewGuid(), DeviceId = device.Id, EventType = "idle.explanation", OccurredAtUtc = DateTimeOffset.UtcNow, ReceivedAtUtc = DateTimeOffset.UtcNow, PayloadJson = "{\"text\":\"ответ\"}" });
            await db.SaveChangesAsync();
        }
        await LoginAsync("admin@test.local", Password);
        var rows = await _client!.GetFromJsonAsync<System.Text.Json.JsonElement[]>($"/api/admin/idle-explanations?employeeId={_employeeId}");
        Assert.Equal("OWN-PC", Assert.Single(rows!).GetProperty("computer").GetString());
        var otherRows = await _client.GetFromJsonAsync<System.Text.Json.JsonElement[]>($"/api/admin/idle-explanations?employeeId={otherId}");
        Assert.Equal("OTHER-PC", Assert.Single(otherRows!).GetProperty("computer").GetString());
    }

    [Fact]
    public async Task Group_manager_is_scoped_in_the_database_query()
    {
        Guid allowedGroupId; Guid deniedGroupId;
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            var organization = await db.Organizations.FirstAsync();
            var allowed = new WorkGroup { Id = Guid.NewGuid(), OrganizationId = organization.Id, Name = "Разрешённая группа" };
            var denied = new WorkGroup { Id = Guid.NewGuid(), OrganizationId = organization.Id, Name = "Чужая группа" };
            var allowedEmployee = new Employee { Id = Guid.NewGuid(), WorkGroupId = allowed.Id, DisplayName = "Разрешённый" };
            var deniedEmployee = new Employee { Id = Guid.NewGuid(), WorkGroupId = denied.Id, DisplayName = "Скрытый" };
            db.AddRange(allowed, denied, allowedEmployee, deniedEmployee,
                new Device { Id = Guid.NewGuid(), EmployeeId = allowedEmployee.Id, AgentId = "allowed", ComputerName = "ALLOWED-PC", Status = DeviceStatuses.Active },
                new Device { Id = Guid.NewGuid(), EmployeeId = deniedEmployee.Id, AgentId = "denied", ComputerName = "DENIED-PC", Status = DeviceStatuses.Active });
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var manager = new AppUser { Id = Guid.NewGuid(), UserName = "manager@test.local", Email = "manager@test.local", EmailConfirmed = true };
            Assert.True((await users.CreateAsync(manager, Password)).Succeeded); Assert.True((await users.AddToRoleAsync(manager, AppRoles.GroupManager)).Succeeded);
            db.UserGroupAccess.Add(new UserGroupAccess { Id = Guid.NewGuid(), UserId = manager.Id, WorkGroupId = allowed.Id });
            await db.SaveChangesAsync(); allowedGroupId = allowed.Id; deniedGroupId = denied.Id;
        }
        await LoginAsync("manager@test.local", Password);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client!.GetAsync("/api/admin/work-groups")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client!.GetAsync("/api/admin/organization-structure")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostCsrfAsync("/api/admin/employees", new CreateEmployeeRequest("Тестов", "Тест", "Тестович", "Отдел", "Группа", "Специалист", null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client!.GetAsync("/api/admin/idle-explanations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client!.GetAsync("/api/dashboard?archived=true")).StatusCode);
        var rows = await _client!.GetFromJsonAsync<List<DashboardRow>>("/api/dashboard");
        Assert.Contains(rows!, x => x.Computer == "ALLOWED-PC"); Assert.DoesNotContain(rows!, x => x.Computer == "DENIED-PC");
        Assert.Equal(HttpStatusCode.Forbidden, (await _client!.GetAsync($"/api/dashboard?groupId={deniedGroupId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/dashboard?groupId={allowedGroupId}")).StatusCode);
        using (var scope = _factory!.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var manager = await users.FindByEmailAsync("manager@test.local");
            manager!.IsActive = false; Assert.True((await users.UpdateAsync(manager)).Succeeded);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/dashboard")).StatusCode);
    }

    private async Task LoginAsync(string email, string password)
    {
        var response = await PostCsrfAsync("/api/auth/login", new LoginRequest(email, password));
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Sparse_100_device_31_day_http_reports_preserve_totals_and_details_are_smaller_when_omitted()
    {
        var start = DateTimeOffset.UtcNow.Date.AddDays(-31).AddHours(12);
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
            for (var index = 0; index < 100; index++)
            {
                var device = new Device { Id = Guid.NewGuid(), EmployeeId = _employeeId, AgentId = $"sparse-{index}", ComputerName = $"SYNTHETIC-{index}", Status = DeviceStatuses.Active };
                db.Devices.Add(device);
                for (var day = 0; day < 31; day++) for (var sample = 0; sample < 4; sample++)
                {
                    var at = new DateTimeOffset(start.AddDays(day).AddSeconds(sample * 30), TimeSpan.Zero);
                    db.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), DeviceId = device.Id, EventId = Guid.NewGuid(), EventType = "activity.status", OccurredAtUtc = at, ReceivedAtUtc = at,
                        PayloadJson = sample < 2 ? "{\"state\":\"active\"}" : "{\"state\":\"idle\"}" });
                }
            }
            await db.SaveChangesAsync();
        }
        await LoginAsync("admin@test.local", Password);
        var durations = new List<double>(); long summaryBytes = 0;
        for (var day = 0; day < 31; day++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var response = await _client!.GetAsync($"/api/dashboard?includeDetails=false&date={start.AddDays(day):yyyy-MM-dd}"); response.EnsureSuccessStatusCode();
            var payload = await response.Content.ReadAsByteArrayAsync(); watch.Stop(); summaryBytes += payload.Length; durations.Add(watch.Elapsed.TotalMilliseconds);
            var rows = System.Text.Json.JsonSerializer.Deserialize<DashboardRow[]>(payload, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
            Assert.Equal(100, rows.Count(r => r.HasDevice));
            Assert.All(rows.Where(r => r.HasDevice), r => { Assert.Null(r.Timeline); Assert.Equal(30, r.ActiveSeconds); Assert.Equal(30, r.IdleSeconds); });
        }
        var selected = start.ToString("yyyy-MM-dd");
        var shortBody = await _client!.GetByteArrayAsync($"/api/dashboard?date={selected}&includeDetails=false");
        var fullBody = await _client.GetByteArrayAsync($"/api/dashboard?date={selected}&includeDetails=true");
        Assert.True(shortBody.Length < fullBody.Length);
        _output.WriteLine($"SPARSE TestServer only: 100 devices, 31 days, 12400 events; HTTP queries=31; sumMs={durations.Sum():F1}; empiricalP95Ms={durations.Order().ElementAt(29):F1}; summaryBytes={summaryBytes}; oneDaySummaryBytes={shortBody.Length}; oneDayDetailBytes={fullBody.Length}. Not a full-density or network benchmark.");
    }
    private async Task<string> GetCsrfAsync() => (await (await _client!.GetAsync("/api/auth/csrf")).Content.ReadFromJsonAsync<CsrfResponse>())!.Token;
    private async Task<HttpResponseMessage> PostCsrfAsync(string path, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("X-CSRF-TOKEN", await GetCsrfAsync());
        return await _client!.SendAsync(request);
    }
    private async Task<HttpResponseMessage> SendAgentEventAsync(EnrollAgentResponse credential, AgentEventRequest activityEvent)
        => await SendAgentEventAsync(credential.KeyId, credential.Secret, activityEvent);
    private async Task<HttpResponseMessage> SendAgentEventAsync(Guid keyId, string secret, AgentEventRequest activityEvent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/agent/v1/events") { Content = JsonContent.Create(activityEvent) };
        request.Headers.Authorization = new AuthenticationHeaderValue("WorkControl", $"{keyId}.{secret}");
        return await _client!.SendAsync(request);
    }
    private sealed record CsrfResponse(string Token);

    public Task DisposeAsync()
    {
        _client?.Dispose(); _factory?.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_databasePath)) File.Delete(_databasePath);
        if (Directory.Exists(_keysPath)) Directory.Delete(_keysPath, true);
        return Task.CompletedTask;
    }
}

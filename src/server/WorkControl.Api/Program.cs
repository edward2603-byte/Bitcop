using System.Security.Claims;
using System.Threading.RateLimiting;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using WorkControl.Api.Contracts;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using WorkControl.Api.Modules.Telemetry;
using WorkControl.Api.Security;

var builder = WebApplication.CreateBuilder(args);
var mode = builder.Configuration["WorkControl:Mode"] ?? "Local";
var isPilot = string.Equals(mode, "Pilot", StringComparison.OrdinalIgnoreCase);
if (isPilot && builder.Configuration.GetValue<bool>("WorkControl:LauncherShutdown") && Console.IsInputRedirected)
    builder.Services.AddHostedService<PilotShutdownService>();
var configuredKeyPath = builder.Configuration["Security:DataProtectionKeyPath"];
var keyPath = configuredKeyPath
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "keys");
System.Net.IPAddress? pilotBindAddress = null;
var pilotBindPort = 0;
string? pilotCertificatePath = null;
string? pilotCertificatePassword = null;

if (isPilot)
{
    var urls = builder.Configuration["ASPNETCORE_URLS"] ?? builder.Configuration["Urls"] ?? string.Empty;
    var pilotHost = builder.Configuration["Security:PilotHost"];
    var certificatePath = builder.Configuration["Kestrel:Certificates:Default:Path"]
        ?? builder.Configuration["ASPNETCORE_Kestrel__Certificates__Default__Path"];
    var certificatePassword = builder.Configuration["Kestrel:Certificates:Default:Password"]
        ?? builder.Configuration["ASPNETCORE_Kestrel__Certificates__Default__Password"];
    var parsedUrls = urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null).ToArray();
    var validDns = !string.IsNullOrWhiteSpace(pilotHost) &&
        !System.Net.IPAddress.TryParse(pilotHost, out _) && Uri.CheckHostName(pilotHost) == UriHostNameType.Dns;
    var validUrls = parsedUrls.Length > 0 && parsedUrls.All(uri => uri is not null &&
        uri.Scheme == Uri.UriSchemeHttps && string.Equals(uri.Host, pilotHost, StringComparison.OrdinalIgnoreCase));
    var contentRootPath = Path.GetFullPath(builder.Environment.ContentRootPath).TrimEnd(Path.DirectorySeparatorChar);
    var contentRoot = contentRootPath + Path.DirectorySeparatorChar;
    var validKeyPath = !string.IsNullOrWhiteSpace(configuredKeyPath) && Path.IsPathRooted(configuredKeyPath);
    var fullKeyPath = validKeyPath ? Path.GetFullPath(configuredKeyPath!) : string.Empty;
    validKeyPath = validKeyPath && !string.Equals(fullKeyPath.TrimEnd(Path.DirectorySeparatorChar), contentRootPath, StringComparison.OrdinalIgnoreCase) &&
        !fullKeyPath.StartsWith(contentRoot, StringComparison.OrdinalIgnoreCase);
    var certificateExtension = Path.GetExtension(certificatePath ?? string.Empty);
    var validCertificate = !string.IsNullOrWhiteSpace(certificatePath) && Path.IsPathRooted(certificatePath) &&
        File.Exists(certificatePath) && (certificateExtension.Equals(".pfx", StringComparison.OrdinalIgnoreCase) ||
        certificateExtension.Equals(".p12", StringComparison.OrdinalIgnoreCase)) &&
        !Path.GetFullPath(certificatePath).StartsWith(contentRoot, StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(certificatePassword);
    if (!validDns || !validUrls || !validKeyPath || !validCertificate)
        throw new InvalidOperationException("PILOT запускается только с совпадающими HTTPS/DNS, внешним постоянным key ring и защищённым PFX/P12.");
    var requestedBindAddress = builder.Configuration["Security:PilotBindAddress"];
    if (!string.IsNullOrWhiteSpace(requestedBindAddress))
    {
        if (parsedUrls.Length != 1 || !System.Net.IPAddress.TryParse(requestedBindAddress, out pilotBindAddress) ||
            pilotBindAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            pilotBindAddress.Equals(System.Net.IPAddress.Any) || pilotBindAddress.Equals(System.Net.IPAddress.Broadcast))
            throw new InvalidOperationException("Для PILOT требуется один конкретный IPv4-адрес прослушивания и один HTTPS URL.");
        pilotBindPort = parsedUrls[0]!.Port;
        pilotCertificatePath = certificatePath;
        pilotCertificatePassword = certificatePassword;
    }
    keyPath = fullKeyPath;
}
Directory.CreateDirectory(keyPath);

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 128 * 1024;
    if (pilotBindAddress is not null)
        options.Listen(pilotBindAddress, pilotBindPort, listen => listen.UseHttps(pilotCertificatePath!, pilotCertificatePassword));
});
var databaseProvider = builder.Configuration["Database:Provider"] ?? "Sqlite";
var connectionString = builder.Configuration.GetConnectionString("WorkControl")
    ?? throw new InvalidOperationException("Не задана строка подключения WorkControl.");
var seedSyntheticPilot = builder.Configuration.GetValue<bool>("WorkControl:SeedSyntheticPilot");
if (seedSyntheticPilot)
{
    if (!isPilot) throw new InvalidOperationException("Синтетическая база разрешена только в режиме PILOT.");
    SyntheticPilotDatabase.EnsureIsolated(databaseProvider, connectionString);
}
builder.Services.AddDbContext<WorkControlDbContext>(options =>
{
    if (string.Equals(databaseProvider, "Postgres", StringComparison.OrdinalIgnoreCase)) options.UseNpgsql(connectionString);
    else options.UseSqlite(connectionString);
});
var dataProtection = builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keyPath)).SetApplicationName("WorkControl");
if (OperatingSystem.IsWindows()) dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);
builder.Services.AddIdentityCore<AppUser>(options =>
{
    options.Password.RequiredLength = 12;
    options.Password.RequireDigit = true;
    options.Password.RequireUppercase = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireNonAlphanumeric = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
})
    .AddRoles<IdentityRole<Guid>>()
    .AddEntityFrameworkStores<WorkControlDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();
var authentication = builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = IdentityConstants.ApplicationScheme;
    options.DefaultChallengeScheme = IdentityConstants.ApplicationScheme;
});
authentication.AddIdentityCookies();
authentication.AddScheme<AuthenticationSchemeOptions, AgentAuthenticationHandler>(AgentAuthenticationDefaults.Scheme, _ => { });
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = "WorkControl.Auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = isPilot ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
    options.Events.OnValidatePrincipal = async context =>
    {
        var users = context.HttpContext.RequestServices.GetRequiredService<UserManager<AppUser>>();
        var user = await users.GetUserAsync(context.Principal!);
        var claimsOptions = context.HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<IdentityOptions>>().Value.ClaimsIdentity;
        if (user is null || !user.IsActive ||
            context.Principal!.FindFirstValue(claimsOptions.SecurityStampClaimType) != user.SecurityStamp)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
            return;
        }
        var roles = await users.GetRolesAsync(user);
        var cookieRoles = context.Principal!.FindAll(claimsOptions.RoleClaimType).Select(x => x.Value).ToHashSet(StringComparer.Ordinal);
        if (!cookieRoles.SetEquals(roles))
        {
            var factory = context.HttpContext.RequestServices.GetRequiredService<IUserClaimsPrincipalFactory<AppUser>>();
            context.ReplacePrincipal(await factory.CreateAsync(user));
            context.ShouldRenew = true;
        }
    };
});
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Admin", policy => policy.RequireRole(AppRoles.Admin));
    options.AddPolicy("ActiveAgent", policy =>
    {
        policy.AddAuthenticationSchemes(AgentAuthenticationDefaults.Scheme);
        policy.RequireAuthenticatedUser();
        policy.RequireClaim("device_status", DeviceStatuses.Active);
    });
});
builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name = "WorkControl.Csrf";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = isPilot ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.HeaderName = "X-CSRF-TOKEN";
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("login", limiter => { limiter.PermitLimit = 10; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; });
    options.AddFixedWindowLimiter("enroll", limiter => { limiter.PermitLimit = 5; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; });
});
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddScoped<TelemetryService>();
builder.Services.AddScoped<ActivityQueryService>();
builder.Services.AddScoped<AgentSecurityService>();
builder.Services.AddScoped<AuditService>();
if (!isPilot)
    builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
        .WithOrigins("http://localhost:5173", "http://127.0.0.1:5173")
        .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

var app = builder.Build();
app.UseExceptionHandler();
app.UseRateLimiter();
if (!isPilot) app.UseCors();
if (isPilot) { app.UseHsts(); app.UseHttpsRedirection(); app.UseDefaultFiles(); app.UseStaticFiles(); }
app.UseAuthentication();
app.UseAuthorization();

if (args.Contains("--migrate-database", StringComparer.OrdinalIgnoreCase))
{
    if (isPilot || !string.Equals(databaseProvider, "Sqlite", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Отдельная миграция поддерживается только для явно выбранной локальной SQLite-базы.");
    var file = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString).DataSource;
    if (string.IsNullOrWhiteSpace(file) || !Path.IsPathFullyQualified(file) || !File.Exists(file))
        throw new InvalidOperationException("Для миграции укажите абсолютный путь к существующей SQLite-базе.");
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<WorkControlDbContext>();
    await db.Database.MigrateAsync();
    Console.WriteLine("Миграции базы выполнены; сервер не запускался.");
    return;
}

if (app.Configuration.GetValue<bool>("Database:AutoMigrate"))
{
    await DatabaseBootstrap.InitializeAsync(app.Services, seedLocalDemo: !isPilot);
    if (seedSyntheticPilot)
    {
        await using var seedScope = app.Services.CreateAsyncScope();
        await DemoData.SeedSyntheticPilotAsync(seedScope.ServiceProvider.GetRequiredService<WorkControlDbContext>());
    }
}

if (args.Contains("--bootstrap-admin", StringComparer.OrdinalIgnoreCase))
{
    var email = Environment.GetEnvironmentVariable("WORKCONTROL_BOOTSTRAP_EMAIL") ?? "admin@workcontrol.local";
    var password = Environment.GetEnvironmentVariable("WORKCONTROL_BOOTSTRAP_PASSWORD");
    if (string.IsNullOrWhiteSpace(password))
    {
        Console.Error.WriteLine("Задайте пароль только через WORKCONTROL_BOOTSTRAP_PASSWORD.");
        Environment.ExitCode = 1;
        return;
    }
    Environment.ExitCode = await DatabaseBootstrap.BootstrapAdminAsync(app.Services, email, password);
    return;
}

app.MapGet("/health", () => Results.Ok(new { status = "ok", mode }));
app.MapGet("/api/auth/csrf", (IAntiforgery antiforgery, HttpContext context) =>
{
    var tokens = antiforgery.GetAndStoreTokens(context);
    return Results.Ok(new { token = tokens.RequestToken });
});
app.MapPost("/api/auth/login", async (LoginRequest request, HttpContext context, IAntiforgery antiforgery,
    SignInManager<AppUser> signInManager, UserManager<AppUser> userManager, AuditService audit, CancellationToken ct) =>
{
    await antiforgery.ValidateRequestAsync(context);
    if (string.IsNullOrWhiteSpace(request.Email) || request.Email.Length > 256 ||
        string.IsNullOrWhiteSpace(request.Password) || request.Password.Length > 256)
    {
        await audit.WriteAsync("user.login", false, details: "invalid-input", ct: ct);
        return Results.BadRequest(new { message = "Некорректные данные входа." });
    }
    var user = await userManager.FindByEmailAsync(request.Email);
    if (user is null || !user.IsActive)
    {
        await audit.WriteAsync("user.login", false, details: "unknown-or-disabled", ct: ct);
        return Results.Unauthorized();
    }
    var result = await signInManager.PasswordSignInAsync(user, request.Password, false, lockoutOnFailure: true);
    await audit.WriteAsync("user.login", result.Succeeded, user.Id, result.IsLockedOut ? "locked" : null, ct);
    return result.Succeeded ? Results.NoContent() : Results.Unauthorized();
}).RequireRateLimiting("login");
app.MapPost("/api/auth/logout", async (HttpContext context, IAntiforgery antiforgery, SignInManager<AppUser> signInManager,
    AuditService audit, CancellationToken ct) =>
{
    await antiforgery.ValidateRequestAsync(context);
    var actor = GetUserId(context.User);
    await signInManager.SignOutAsync();
    await audit.WriteAsync("user.logout", true, actor, ct: ct);
    return Results.NoContent();
}).RequireAuthorization();
app.MapGet("/api/auth/me", async (ClaimsPrincipal principal, UserManager<AppUser> userManager) =>
{
    var user = await userManager.GetUserAsync(principal);
    if (user is null || !user.IsActive) return Results.Unauthorized();
    return Results.Ok(new CurrentUserResponse(user.Id, user.Email ?? user.UserName ?? string.Empty, (await userManager.GetRolesAsync(user)).ToArray()));
}).RequireAuthorization();

app.MapGet("/api/dashboard", async (Guid? groupId, DateOnly? date, bool? archived, bool? includeDetails, Guid? deviceId, ClaimsPrincipal principal, UserManager<AppUser> userManager,
    WorkControlDbContext db, ActivityQueryService activityQuery, IConfiguration configuration, CancellationToken ct) =>
{
    var user = await userManager.GetUserAsync(principal);
    if (user is null || !user.IsActive) return Results.Unauthorized();
    var roles = await userManager.GetRolesAsync(user);
    if (archived == true && !roles.Contains(AppRoles.Admin)) return Results.Forbid();
    var query = db.Devices.AsNoTracking().Where(x => x.EmployeeId != null && (archived == true ? x.Employee!.IsArchived : x.Status == DeviceStatuses.Active && !x.Employee!.IsArchived));
    var people = db.Employees.AsNoTracking().Where(e => e.IsArchived == (archived == true) && !db.Devices.Any(d => d.EmployeeId == e.Id && (archived == true || d.Status == DeviceStatuses.Active)));
    if (roles.Contains(AppRoles.GroupManager))
    {
        var allowed = db.UserGroupAccess.Where(x => x.UserId == user.Id).Select(x => x.WorkGroupId);
        if (groupId.HasValue && !await allowed.ContainsAsync(groupId.Value, ct)) return Results.Forbid();
        query = query.Where(x => allowed.Contains(x.Employee!.WorkGroupId));
        people = people.Where(x => allowed.Contains(x.WorkGroupId));
    }
    if (groupId.HasValue) { query = query.Where(x => x.Employee!.WorkGroupId == groupId.Value); people = people.Where(x => x.WorkGroupId == groupId.Value); }
    if (deviceId.HasValue) { query = query.Where(x => x.Id == deviceId.Value); people = people.Where(_ => false); }
    var devices = await query.Include(x => x.Employee)!.ThenInclude(x => x!.WorkGroup)
        .OrderBy(x => x.Employee!.DisplayName).ToListAsync(ct);
    var now = DateTimeOffset.UtcNow;
    var day = ActivityDay.Create(date, now, TimeZoneInfo.Local);
    if (day is null) return Results.BadRequest("Дата недоступна или её граница неоднозначна в часовом поясе сервера.");
    var onlineSeconds = Math.Max(1, configuration.GetValue("Presence:OnlineThresholdSeconds", 270));
    var gapSeconds = Math.Max(1, configuration.GetValue("Telemetry:MaximumSignalGapSeconds", 90));
    var events = await activityQuery.LoadAsync(devices.Select(d => d.Id).ToArray(), day, now, onlineSeconds, ct);
    var rows = devices.Select(device =>
    {
        var (summary, timeline) = ActivityQueryService.Calculate(events[device.Id], day, gapSeconds);
        var online = archived != true && device.LastSeenAtUtc > now.AddSeconds(-onlineSeconds);
        return new DashboardRow(device.Employee!.DisplayName, device.Employee.WorkGroup!.Name, device.ComputerName,
            device.LastSeenAtUtc, archived == true ? "Архив" : online ? "На связи" : "Нет связи",
            summary.ObservedSeconds, summary.ActiveSeconds, online ? ActivityMetrics.GetActivityState(events[device.Id], now, onlineSeconds) : "Нет данных",
            summary.IdleSeconds, summary.UnknownSeconds, summary.FirstSignalUtc, summary.LastSignalUtc,
            includeDetails == false ? null : timeline, null, true, device.EmployeeId, device.Employee.WorkGroupId, device.Id);
    });
    var unassigned = await people.Include(x => x.WorkGroup).OrderBy(x => x.DisplayName).ToListAsync(ct);
    return Results.Ok(rows.Concat(unassigned.Select(employee => new DashboardRow(employee.DisplayName, employee.WorkGroup!.Name,
        "Компьютер не подключён", null, "Компьютер не подключён", null, null, "Нет данных", null, null,
        null, null, null, null, false, employee.Id, employee.WorkGroupId))));
}).RequireAuthorization(policy => policy.RequireRole(AppRoles.Admin, AppRoles.MainUser, AppRoles.GroupManager));

app.MapGet("/api/agent/v1/my-activity", async (DateOnly? date, ClaimsPrincipal principal,
    WorkControlDbContext db, ActivityQueryService activityQuery, IConfiguration configuration, CancellationToken ct) =>
{
    if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var deviceId)) return Results.Unauthorized();
    var device = await db.Devices.AsNoTracking()
        .SingleOrDefaultAsync(x => x.Id == deviceId && x.Status == DeviceStatuses.Active, ct);
    if (device is null) return Results.Forbid();
    var now = DateTimeOffset.UtcNow;
    var day = ActivityDay.Create(date, now, TimeZoneInfo.Local);
    if (day is null) return Results.BadRequest("Дата недоступна или её граница неоднозначна в часовом поясе сервера.");
    var gap = Math.Max(1, configuration.GetValue("Telemetry:MaximumSignalGapSeconds", 90));
    var freshness = Math.Max(1, configuration.GetValue("Presence:OnlineThresholdSeconds", 270));
    var events = (await activityQuery.LoadAsync([device.Id], day, now, freshness, ct))[device.Id];
    var (summary, timeline) = ActivityQueryService.Calculate(events, day, gap);
    var online = device.LastSeenAtUtc > now.AddSeconds(-freshness);
    return Results.Ok(new { summary.ActiveSeconds, summary.IdleSeconds, summary.UnknownSeconds, summary.FirstSignalUtc, summary.LastSignalUtc,
        ActivityState = online ? ActivityMetrics.GetActivityState(events, now, freshness) : "Нет данных", Timeline = timeline });
}).RequireAuthorization("ActiveAgent");

app.MapGet("/api/admin/idle-explanations", async (Guid? employeeId, int? limit, int? offset, HttpContext context, WorkControlDbContext db, CancellationToken ct) =>
{
    var pageSize = limit ?? 500; var skip = offset ?? 0;
    if (pageSize is < 1 or > 500 || skip is < 0 or > 100000) return Results.BadRequest("Недопустимый размер страницы.");
    // Rank metadata in SQL before loading text/navigation. Answered is terminal:
    // a delayed pending event must not hide an already saved answer.
    var allEmployees = !employeeId.HasValue; var person = employeeId ?? Guid.Empty;
    var events = await db.AgentEvents.FromSqlInterpolated($"""
        SELECT e.* FROM "AgentEvents" AS e
        INNER JOIN (
            SELECT a."Id", ROW_NUMBER() OVER (
                PARTITION BY a."DeviceId", a."IdlePeriodKey"
                ORDER BY a."IdlePeriodAnswered" DESC, a."OccurredAtTicks" DESC, a."ReceivedAtTicks" DESC, a."Id") AS rn
            FROM "AgentEvents" AS a
            INNER JOIN "Devices" AS d ON a."DeviceId" = d."Id"
            WHERE a."IdlePeriodKey" IS NOT NULL AND ({allEmployees} OR d."EmployeeId" = {person})
        ) AS ranked ON e."Id" = ranked."Id"
        WHERE ranked.rn = 1
        ORDER BY e."OccurredAtTicks" DESC, e."ReceivedAtTicks" DESC, e."Id"
        LIMIT {pageSize} OFFSET {skip}
        """).AsNoTracking().Include(e => e.Device)!.ThenInclude(d => d!.Employee).ToListAsync(ct);
    // Count raw ranked rows, not parsed answers: malformed historical payloads
    // must not make the browser mistake a partial page for the end of history.
    if (events.Count == pageSize && skip + pageSize <= 100000)
        context.Response.Headers["X-Next-Offset"] = (skip + pageSize).ToString(System.Globalization.CultureInfo.InvariantCulture);
    var result = new List<object>();
    var seen = new HashSet<string>();
    foreach (var item in events.OrderByDescending(e => e.OccurredAtUtc).ThenByDescending(e => e.ReceivedAtUtc))
    {
        try
        {
            using var json = JsonDocument.Parse(item.PayloadJson ?? "null");
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;
            string? Read(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var id = Read("idlePeriodId");
            var key = item.DeviceId.ToString("D") + ":" + (id ?? item.EventId.ToString("D"));
            if (!seen.Add(key)) continue;
            result.Add(new { item.EventId, item.OccurredAtUtc, idlePeriodId = id, employee = item.Device?.Employee?.DisplayName ?? "Не назначен", computer = item.Device?.ComputerName ?? "Неизвестен", text = Read("text"), status = Read("status") ?? "answered", startUtc = Read("startUtc"), endUtc = Read("endUtc"), shownAtUtc = Read("shownAtUtc"), answeredAtUtc = Read("answeredAtUtc"), approximate = !root.TryGetProperty("approximate", out var estimate) || estimate.ValueKind != JsonValueKind.False });
            if (result.Count >= 500) break;
        }
        catch (JsonException) { }
    }
    return Results.Ok(result);
}).RequireAuthorization("Admin");

app.MapPost("/api/admin/enrollments", async (HttpContext context, IAntiforgery antiforgery, AgentSecurityService service, CancellationToken ct) =>
{
    await antiforgery.ValidateRequestAsync(context);
    return Results.Ok(await service.CreateEnrollmentAsync(GetUserId(context.User)!.Value, ct));
}).RequireAuthorization("Admin");
app.MapPost("/api/admin/employees/{employeeId:guid}/enrollment", async (Guid employeeId, HttpContext context, IAntiforgery antiforgery, WorkControlDbContext db, AgentSecurityService service, CancellationToken ct) =>
{
    await antiforgery.ValidateRequestAsync(context);
    if (!await db.Employees.AnyAsync(x => x.Id == employeeId && !x.IsArchived, ct)) return Results.NotFound();
    return Results.Ok(await service.CreateEnrollmentAsync(GetUserId(context.User)!.Value, ct, employeeId));
}).RequireAuthorization("Admin");
app.MapGet("/api/admin/devices/pending", async (WorkControlDbContext db, CancellationToken ct) =>
{
    // SQLite cannot translate MIN(DateTimeOffset) consistently. Pending devices are an
    // intentionally small admin queue, so calculate the credential issuance time after
    // the filtered query without changing the persisted schema.
    var devices = await db.Devices.AsNoTracking()
        .Where(x => x.Status == DeviceStatuses.Pending)
        .Include(x => x.Credentials)
        .OrderBy(x => x.ComputerName)
        .ToListAsync(ct);
    return Results.Ok(devices.Select(x => new PendingDeviceResponse(
        x.Id,
        x.ComputerName,
        x.Status,
        x.Credentials.OrderBy(c => c.CreatedAtUtc).Select(c => c.CreatedAtUtc).FirstOrDefault(), x.EmployeeId)));
}).RequireAuthorization("Admin");
app.MapGet("/api/admin/employees", async (WorkControlDbContext db, CancellationToken ct) =>
    Results.Ok(await db.Employees.AsNoTracking().Where(x => !x.IsArchived)
        .OrderBy(x => x.DisplayName)
        .Select(x => new EmployeeOptionResponse(x.Id, x.DisplayName, x.WorkGroup!.Name)).ToListAsync(ct)))
    .RequireAuthorization("Admin");
app.MapGet("/api/admin/employees/{employeeId:guid}", async (Guid employeeId, WorkControlDbContext db, CancellationToken ct) =>
{
    var employee = await db.Employees.AsNoTracking().Include(x => x.WorkGroup)!.ThenInclude(x => x!.Department).SingleOrDefaultAsync(x => x.Id == employeeId && !x.IsArchived, ct);
    return employee is null ? Results.NotFound() : Results.Ok(new { lastName = employee.LastName ?? "", firstName = employee.FirstName ?? "", middleName = employee.MiddleName ?? "", department = employee.WorkGroup?.Department?.Name ?? "", group = employee.WorkGroup?.Name ?? "", jobTitle = employee.JobTitle ?? "", phone = employee.Phone ?? "", email = employee.Email ?? "" });
}).RequireAuthorization("Admin");
app.MapGet("/api/admin/employees/{employeeId:guid}/devices", async (Guid employeeId, WorkControlDbContext db, CancellationToken ct) =>
{
    if (!await db.Employees.AnyAsync(x => x.Id == employeeId, ct)) return Results.NotFound();
    return Results.Ok(await db.Devices.AsNoTracking().Where(x => x.EmployeeId == employeeId)
        .OrderBy(x => x.ComputerName).Select(x => new EmployeeDeviceResponse(x.Id, x.ComputerName, x.Status, x.LastSeenAtUtc)).ToListAsync(ct));
}).RequireAuthorization("Admin");
app.MapPost("/api/admin/employees/{employeeId:guid}/delete", async (Guid employeeId, DeleteEmployeeRequest request, HttpContext context, IAntiforgery antiforgery, WorkControlDbContext db, CancellationToken ct) =>
{
    await antiforgery.ValidateRequestAsync(context);
    if (request.Confirmation != "DELETE") return Results.BadRequest(new { message = "Требуется подтверждение удаления." });
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    if (!await db.Employees.AnyAsync(x => x.Id == employeeId, ct)) return Results.NotFound();
    var deviceIds = await db.Devices.Where(x => x.EmployeeId == employeeId).Select(x => x.Id).ToListAsync(ct);
    await db.AgentEvents.Where(x => deviceIds.Contains(x.DeviceId)).ExecuteDeleteAsync(ct);
    await db.AgentCredentials.Where(x => deviceIds.Contains(x.DeviceId)).ExecuteDeleteAsync(ct);
    await db.DeviceEnrollments.Where(x => x.EmployeeId == employeeId).ExecuteDeleteAsync(ct);
    await db.Devices.Where(x => x.EmployeeId == employeeId).ExecuteDeleteAsync(ct);
    await db.Employees.Where(x => x.Id == employeeId).ExecuteDeleteAsync(ct);
    db.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), ActorUserId = GetUserId(context.User), Action = "employee.deleted", Success = true, OccurredAtUtc = DateTimeOffset.UtcNow });
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);
    return Results.NoContent();
}).RequireAuthorization("Admin");
app.MapPost("/api/admin/employees/{employeeId:guid}/archive", async (Guid employeeId, HttpContext context, IAntiforgery antiforgery, WorkControlDbContext db, CancellationToken ct) =>
{
    await antiforgery.ValidateRequestAsync(context);
    var employee = await db.Employees.SingleOrDefaultAsync(x => x.Id == employeeId && !x.IsArchived, ct);
    if (employee is null) return Results.NotFound();
    var devices = await db.Devices.Include(x => x.Credentials).Where(x => x.EmployeeId == employeeId).ToListAsync(ct);
    var now = DateTimeOffset.UtcNow;
    employee.IsArchived = true;
    foreach (var device in devices) { device.Status = DeviceStatuses.Revoked; foreach (var credential in device.Credentials.Where(x => x.RevokedAtUtc == null)) credential.RevokedAtUtc = now; }
    db.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), ActorUserId = GetUserId(context.User), Action = "employee.archived", Success = true, OccurredAtUtc = now });
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
}).RequireAuthorization("Admin");
app.MapGet("/api/admin/work-groups", async (WorkControlDbContext db, CancellationToken ct) =>
    Results.Ok(await db.WorkGroups.AsNoTracking().OrderBy(x => x.Name)
        .Select(x => new WorkGroupOptionResponse(x.Id, x.Name)).ToListAsync(ct)))
    .RequireAuthorization("Admin");
app.MapGet("/api/admin/organization-structure", async (WorkControlDbContext db, CancellationToken ct) =>
    Results.Ok(await db.Departments.AsNoTracking().OrderBy(x => x.Name)
        .Select(x => new { x.Name, Groups = db.WorkGroups.Where(g => g.DepartmentId == x.Id).OrderBy(g => g.Name).Select(g => g.Name).ToList() }).ToListAsync(ct)))
    .RequireAuthorization("Admin");
app.MapPost("/api/admin/employees/{employeeId:guid?}", async (Guid? employeeId, CreateEmployeeRequest request, HttpContext context,
    IAntiforgery antiforgery, WorkControlDbContext db, CancellationToken ct) =>
{
    await antiforgery.ValidateRequestAsync(context);
    static bool Valid(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= max && !value.Any(char.IsControl);
    static bool Optional(string? value, int max) => string.IsNullOrWhiteSpace(value) || (value.Trim().Length <= max && !value.Any(char.IsControl));
    if (!Valid(request.LastName, 80) || !Valid(request.FirstName, 80) || !Valid(request.MiddleName, 80) || (!employeeId.HasValue && !Valid(request.Department, 256)) || !Optional(request.Department, 256) || !Valid(request.Group, 256) || !Valid(request.JobTitle, 256) || !Optional(request.Phone, 64) || !Optional(request.Email, 256) || (!string.IsNullOrWhiteSpace(request.Email) && !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(request.Email.Trim())))
        return Results.BadRequest(new { message = "Проверьте обязательные поля, длину и формат почты." });
    if (employeeId.HasValue)
    {
        var existing = await db.Employees.Include(x => x.WorkGroup)!.ThenInclude(x => x!.Department).SingleOrDefaultAsync(x => x.Id == employeeId && !x.IsArchived, ct);
        if (existing is null) return Results.NotFound();
        if (!string.Equals(existing.WorkGroup!.Name, request.Group!.Trim(), StringComparison.OrdinalIgnoreCase) || !string.Equals(existing.WorkGroup.Department?.Name ?? "", request.Department?.Trim() ?? "", StringComparison.OrdinalIgnoreCase))
            return Results.Conflict(new { message = "Изменение подразделения и группы для существующего сотрудника не предусмотрено." });
        existing.LastName = request.LastName!.Trim(); existing.FirstName = request.FirstName!.Trim(); existing.MiddleName = request.MiddleName!.Trim();
        existing.DisplayName = $"{existing.LastName} {existing.FirstName} {existing.MiddleName}"; existing.JobTitle = request.JobTitle!.Trim();
        existing.Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim(); existing.Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();
        db.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), ActorUserId = GetUserId(context.User), Action = "employee.updated", Success = true, OccurredAtUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(ct);
        return Results.Ok(new EmployeeOptionResponse(existing.Id, existing.DisplayName, existing.WorkGroup.Name));
    }
    var organizations = await db.Organizations.AsNoTracking().Select(x => x.Id).Take(2).ToListAsync(ct);
    if (organizations.Count != 1) return Results.Conflict(new { message = "Для добавления необходимо настроить одну организацию." });
    var organizationId = organizations[0];
    var departmentName = request.Department!.Trim(); var groupName = request.Group!.Trim();
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    var departments = await db.Departments.Where(x => x.OrganizationId == organizationId).ToListAsync(ct);
    var department = departments.FirstOrDefault(x => string.Equals(x.Name, departmentName, StringComparison.OrdinalIgnoreCase));
    if (department is null) { department = new Department { Id = Guid.NewGuid(), OrganizationId = organizationId, Name = departmentName }; db.Departments.Add(department); }
    var groups = await db.WorkGroups.Where(x => x.DepartmentId == department.Id).ToListAsync(ct);
    var group = groups.FirstOrDefault(x => string.Equals(x.Name, groupName, StringComparison.OrdinalIgnoreCase));
    if (group is null) { group = new WorkGroup { Id = Guid.NewGuid(), OrganizationId = organizationId, DepartmentId = department.Id, Name = groupName }; db.WorkGroups.Add(group); }
    var lastName = request.LastName!.Trim(); var firstName = request.FirstName!.Trim(); var middleName = request.MiddleName!.Trim();
    var employee = new Employee { Id = Guid.NewGuid(), DisplayName = "" }; db.Employees.Add(employee);
    employee.WorkGroupId = group.Id; employee.DisplayName = $"{lastName} {firstName} {middleName}"; employee.LastName = lastName; employee.FirstName = firstName; employee.MiddleName = middleName; employee.JobTitle = request.JobTitle!.Trim(); employee.Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim(); employee.Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();
    db.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), ActorUserId = GetUserId(context.User), Action = employeeId.HasValue ? "employee.updated" : "employee.created", Success = true, OccurredAtUtc = DateTimeOffset.UtcNow });
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);
    return Results.Ok(new EmployeeOptionResponse(employee.Id, employee.DisplayName, group.Name));
}).RequireAuthorization("Admin");
app.MapPost("/api/admin/devices/{deviceId:guid}/approve", async (Guid deviceId, ApproveDeviceRequest request, HttpContext context,
    IAntiforgery antiforgery, AgentSecurityService service, CancellationToken ct) =>
{
    await antiforgery.ValidateRequestAsync(context);
    return await service.ApproveAsync(deviceId, request.EmployeeId, GetUserId(context.User)!.Value, ct) ? Results.NoContent() : Results.NotFound();
}).RequireAuthorization("Admin");
app.MapPost("/api/admin/devices/{deviceId:guid}/revoke", async (Guid deviceId, HttpContext context, IAntiforgery antiforgery,
    AgentSecurityService service, CancellationToken ct) =>
{
    await antiforgery.ValidateRequestAsync(context);
    return await service.RevokeAsync(deviceId, GetUserId(context.User)!.Value, ct) ? Results.NoContent() : Results.NotFound();
}).RequireAuthorization("Admin");

app.MapPost("/api/agent/v1/enroll", async (EnrollAgentRequest request, AgentSecurityService service, CancellationToken ct) =>
{
    var result = await service.EnrollAsync(request, ct);
    return result is null ? Results.Unauthorized() : Results.Ok(result);
}).RequireRateLimiting("enroll");
app.MapPost("/api/agent/v1/events", async (AgentEventRequest request, ClaimsPrincipal principal, TelemetryService service, CancellationToken ct) =>
{
    if (!Guid.TryParse(principal.FindFirstValue("credential_id"), out var credentialId)) return Results.Forbid();
    try { return Results.Ok(await service.AcceptAsync(GetUserId(principal)!.Value, credentialId, request, ct)); }
    catch (ArgumentException error) { return Results.BadRequest(new { message = error.Message }); }
    catch (KeyNotFoundException) { return Results.Forbid(); }
}).RequireAuthorization("ActiveAgent");
app.MapPost("/api/agent/v1/credentials/rotate", async (ClaimsPrincipal principal, AgentSecurityService service, CancellationToken ct) =>
{
    var deviceId = GetUserId(principal)!.Value;
    var credentialId = Guid.Parse(principal.FindFirstValue("credential_id")!);
    var result = await service.RotateAsync(deviceId, credentialId, ct);
    return result is null ? Results.Unauthorized() : Results.Ok(result);
}).RequireAuthorization("ActiveAgent");

if (isPilot) app.MapFallbackToFile("index.html");
app.Run();

static Guid? GetUserId(ClaimsPrincipal principal) =>
    Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

public partial class Program { }

using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using DauThau;
using MimeKit;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Postgres");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("Cần cấu hình ConnectionStrings__Postgres.");
var sourceMode = builder.Configuration["Source:Mode"];
var localDemo = sourceMode == "Demo";
var password = builder.Configuration["Admin:Password"];
if (string.IsNullOrWhiteSpace(password) || (!localDemo && password.Length < 12))
    throw new InvalidOperationException("Cần cấu hình Admin__Password (ít nhất 12 ký tự ngoài chế độ demo).");
var username = builder.Configuration["Admin:Username"] ?? "admin";
if (username == DepartmentAccount.Username)
    throw new InvalidOperationException("Tên tài khoản quản trị phải khác phongdauthau.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<SourceClient>();
builder.Services.AddSingleton<PdfExtractor>();
builder.Services.AddSingleton<ConfigStore>();
builder.Services.AddSingleton<DepartmentAccount>();
builder.Services.AddSingleton<SmtpSettingsStore>();
builder.Services.AddSingleton<SmtpTransport>();
builder.Services.AddSingleton<DigestSender>();
builder.Services.AddSingleton<PollWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PollWorker>());
builder.Services.AddSingleton<DashboardStore>();
builder.Services.AddHttpClient("smtp-oauth")
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RemoveAllLoggers();
builder.Services.AddHttpClient("egp-mail", client => client.Timeout = TimeSpan.FromSeconds(25))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    .RemoveAllLoggers();
builder.Services.AddHttpClient("source", client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("DauThauMonitor/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
}).RemoveAllLoggers();

var protection = builder.Services.AddDataProtection().SetApplicationName("DauThau");
if (builder.Configuration["Admin:KeyDirectory"] is { Length: > 0 } keys)
    protection.PersistKeysToFileSystem(Directory.CreateDirectory(keys));

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "DauThau.Session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = localDemo ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
    options.Events.OnValidatePrincipal = async context =>
    {
        if (context.Principal?.Identity?.Name != DepartmentAccount.Username) return;
        var account = context.HttpContext.RequestServices.GetRequiredService<DepartmentAccount>();
        if (!Guid.TryParse(context.Principal.FindFirstValue(DepartmentAccount.SessionClaim), out var version) ||
            !await account.IsCurrent(version, context.HttpContext.RequestAborted))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync();
        }
    };
});
builder.Services.AddAuthorizationBuilder().AddPolicy("admin", policy =>
    policy.RequireAuthenticatedUser().RequireAssertion(context => IsAdmin(context.User)));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1)
        }));
});
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 2 * 1024 * 1024);

var app = builder.Build();
using (var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
{
    await using var connection = await app.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(startup.Token);
    await using var tx = await connection.BeginTransactionAsync(startup.Token);
    await connection.Exec("SELECT pg_advisory_xact_lock(49203000)", startup.Token);
    var schema = await File.ReadAllTextAsync(Path.Combine(app.Environment.ContentRootPath, "Database", "schema.sql"), startup.Token);
    await connection.Exec(schema, startup.Token);
    if (localDemo)
    {
        var seed = await File.ReadAllTextAsync(Path.Combine(app.Environment.ContentRootPath, "Database", "demo.sql"), startup.Token);
        await connection.Exec(seed, startup.Token);
    }
    await tx.CommitAsync(startup.Token);
}

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
            context.Request.Headers["X-DauThau-Request"] != "1")
        {
            context.Response.StatusCode = 403;
            return;
        }
    }
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "up" }));
app.MapPost("/api/login", async (Login request, HttpContext context, DepartmentAccount department, CancellationToken ct) =>
{
    var admin = FixedEquals(request.Username, username) & FixedEquals(request.Password, password);
    var version = request.Username == DepartmentAccount.Username ? await department.Authenticate(request.Password, ct) : null;
    if (!admin && version is null)
        return Results.Json(new { message = "Tên đăng nhập hoặc mật khẩu chưa đúng." }, statusCode: 401);
    var name = admin ? username : DepartmentAccount.Username;
    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], CookieAuthenticationDefaults.AuthenticationScheme);
    if (version is { } departmentVersion)
        identity.AddClaim(new Claim(DepartmentAccount.SessionClaim, departmentVersion.ToString()));
    await context.SignInAsync(new ClaimsPrincipal(identity));
    return Results.Ok(new { username = name, isAdmin = admin });
}).RequireRateLimiting("login");

var api = app.MapGroup("/api").RequireAuthorization();
api.MapGet("/session", (HttpContext context) => Results.Ok(new { username = context.User.Identity?.Name, isAdmin = IsAdmin(context.User) }));
api.MapPost("/logout", async (HttpContext context) =>
{
    await context.SignOutAsync();
    return Results.NoContent();
});
api.MapGet("/dashboard", (DashboardStore store, HttpContext context, CancellationToken ct) => store.Summary(IsAdmin(context.User), ct));
api.MapGet("/matches", (DashboardStore store, string? q, int? page, int? pageSize, CancellationToken ct) => store.Matches(q, page, pageSize, ct));
var adminApi = api.MapGroup("").RequireAuthorization("admin");
adminApi.MapGet("/email-settings", async (SmtpSettingsStore store, CancellationToken ct) =>
{
    var (settings, saved) = await store.Read(ct);
    return Results.Ok(settings.Public(saved));
});
adminApi.MapPut("/email-settings", async (SmtpSettings request, SmtpSettingsStore store, CancellationToken ct) =>
{
    try { return Results.Ok((await store.Save(request, ct)).Public(true)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
});
adminApi.MapPost("/email-settings/check", async (SmtpSettingsStore store, SmtpTransport transport, CancellationToken ct) =>
{
    var (settings, _) = await store.Read(ct);
    settings = settings with { Enabled = true };
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(TimeSpan.FromSeconds(20));
    try
    {
        SmtpSettingsStore.Validate(settings);
        using var connection = await transport.Connect(settings, MailboxAddress.Parse(settings.From), timeout.Token);
        return Results.NoContent();
    }
    catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
    catch (Exception) when (!ct.IsCancellationRequested)
    {
        return Results.Problem(statusCode: 502, extensions: new Dictionary<string, object?>
        {
            ["message"] = "Không kết nối hoặc xác thực được SMTP. Kiểm tra máy chủ, TLS và thông tin xác thực."
        });
    }
});
adminApi.MapGet("/department-account", async (DepartmentAccount account, CancellationToken ct) =>
    Results.Ok(new { username = DepartmentAccount.Username, active = await account.Active(ct) }));
adminApi.MapPut("/department-account", async (DepartmentPassword request, DepartmentAccount account, CancellationToken ct) =>
{
    try { await account.SetPassword(request.Password, ct); return Results.NoContent(); }
    catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
});
adminApi.MapGet("/runs", (DashboardStore store, int? page, int? pageSize, CancellationToken ct) => store.Runs(page, pageSize, ct));
adminApi.MapGet("/runs/{id:long}/errors", (DashboardStore store, long id, CancellationToken ct) => store.Errors(id, ct));
adminApi.MapGet("/notifications", (DashboardStore store, int? page, int? pageSize, CancellationToken ct) => store.Notifications(page, pageSize, ct));
adminApi.MapPost("/poll", (PollWorker worker) => worker.Request()
    ? Results.Accepted()
    : Results.Conflict(new { message = "Worker đang tắt hoặc đã có yêu cầu chạy trong hàng đợi." }));
adminApi.MapGet("/configuration", (ConfigStore store, CancellationToken ct) => store.Read(ct));
adminApi.MapPost("/configuration/groups", (ConfigStore store, KeywordGroup value, CancellationToken ct) => Save(() => store.SaveGroup(null, value, ct)));
adminApi.MapPut("/configuration/groups/{id:long}", (ConfigStore store, long id, KeywordGroup value, CancellationToken ct) => Save(() => store.SaveGroup(id, value, ct)));
adminApi.MapPost("/configuration/keywords", (ConfigStore store, Keyword value, CancellationToken ct) => Save(() => store.SaveKeyword(null, value, ct)));
adminApi.MapPut("/configuration/keywords/{id:long}", (ConfigStore store, long id, Keyword value, CancellationToken ct) => Save(() => store.SaveKeyword(id, value, ct)));
adminApi.MapPost("/configuration/recipients", (ConfigStore store, Recipient value, CancellationToken ct) => Save(() => store.SaveRecipient(null, value, ct)));
adminApi.MapPut("/configuration/recipients/{id:long}", (ConfigStore store, long id, Recipient value, CancellationToken ct) => Save(() => store.SaveRecipient(id, value, ct)));
adminApi.MapDelete("/configuration/{table}/{id:long}", (ConfigStore store, string table, long id, CancellationToken ct) => Save(() => store.Delete(table, id, ct)));
app.Map("/api/{**path}", () => Results.NotFound());
if (File.Exists(Path.Combine(app.Environment.WebRootPath ?? "wwwroot", "index.html")))
    app.MapFallbackToFile("index.html");
app.Run();

bool IsAdmin(ClaimsPrincipal principal) => FixedEquals(principal.Identity?.Name, username);

static bool FixedEquals(string? supplied, string expected) => CryptographicOperations.FixedTimeEquals(
    SHA256.HashData(Encoding.UTF8.GetBytes(supplied ?? "")), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));

static async Task<IResult> Save(Func<Task<long>> operation)
{
    try { return Results.Ok(new { id = await operation() }); }
    catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
    catch (KeyNotFoundException) { return Results.NotFound(new { message = "Không tìm thấy cấu hình." }); }
    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
    {
        return Results.Conflict(new { message = "Tên nhóm hoặc email đã tồn tại." });
    }
    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
    {
        return Results.BadRequest(new { message = "Nhóm hoặc người nhận đã thay đổi. Hãy tải lại cấu hình." });
    }
}

record Login(string? Username, string? Password);
record DepartmentPassword(string? Password);


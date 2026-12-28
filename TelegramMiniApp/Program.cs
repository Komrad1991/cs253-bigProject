using Microsoft.Data.Sqlite;
using TelegramMailMcp.Clips;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Data;
using TelegramMailMcp.Integrations;
using TelegramMailMcp.Models;
using TelegramMailMcp.Services;

var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
var demo = args.Contains("--demo");
var envPath = Path.Combine(root, ".env");
var file = !demo && File.Exists(envPath) ? EnvFile.Load(envPath) : new Dictionary<string, string>();
string? Read(string key) => Environment.GetEnvironmentVariable(key) ?? file.GetValueOrDefault(key);
var config = demo ? ServerConfig.Create(k => k switch
{
    "INCIDENT_DB_PATH" => "TelegramMiniApp/local/demo.db",
    "INCIDENT_CRITICAL_SERVICES" => "Git,VPN",
    "SUPPORT_AUTO_NOTIFY" => "false",
    _ => null
}, root) : ServerConfig.Load(baseDirectory: root);
var token = config.Telegram.BotToken ?? "";
var admins = (demo ? "" : Read("TELEGRAM_ADMIN_IDS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Select(long.Parse).ToHashSet();
if (!demo && token.Length == 0) throw new InvalidOperationException("Укажите TELEGRAM_BOT_TOKEN в .env в корне проекта.");
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(config.Telegram.TimeoutSeconds) };
if (args.Contains("--menu"))
{
    if (demo || !Uri.TryCreate(Read("TELEGRAM_MINI_APP_URL"), UriKind.Absolute, out var url) || url.Scheme != "https")
        throw new InvalidOperationException("Для кнопки нужен TELEGRAM_MINI_APP_URL с HTTPS.");
    try
    {
        using var r = await http.PostAsJsonAsync($"{config.Telegram.ApiBaseUrl}bot{token}/setChatMenuButton",
            new { menu_button = new { type = "web_app", text = "Заявки", web_app = new { url = url.AbsoluteUri } } });
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException("Telegram отклонил настройку кнопки.");
        Console.WriteLine("Кнопка «Заявки» установлена.");
    }
    catch (HttpRequestException) { Console.Error.WriteLine("Не удалось связаться с Telegram."); Environment.ExitCode = 1; }
    return;
}

var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls(demo ? "http://127.0.0.1:8765" : "http://127.0.0.1:8766");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var app = builder.Build();
var repo = new IncidentRepository(config.Incidents);
await repo.InitializeAsync();
var python = Path.Combine(root, ".venv", OperatingSystem.IsWindows() ? "Scripts/python.exe" : "bin/python");
var clipsConfig = (demo || string.IsNullOrEmpty(Read("CLIPS_PYTHON_PATH"))) && File.Exists(python)
    ? config.Clips with { PythonPath = python } : config.Clips;
await using var clips = new ClipsEngineClient(clipsConfig, app.Services.GetRequiredService<ILogger<ClipsEngineClient>>());
var tg = new TelegramService(config.Telegram, http);
var notifier = new SupportNotifier(config.Support, config.Automation, tg, repo, app.Services.GetRequiredService<ILogger<SupportNotifier>>());
var incidents = new IncidentService(repo, clips, notifier, config.Incidents, config.Automation, config.Support);
var gate = new SemaphoreSlim(1);
string Owner(long id) => "miniapp:owner:" + id;
TelegramUser Identity(HttpContext ctx) => (TelegramUser)ctx.Items["user"]!;
IResult Error(int status, string detail) => Results.Json(new { detail }, statusCode: status);

if (demo && (await repo.ListAsync(new IncidentFilters(Limit: 1))).Count == 0)
{
    foreach (var item in new[]{
        new CreateIncidentInput("Доступ к VPN","Не удаётся войти в сеть","Access","VPN","single_user","degraded","Демо"),
        new CreateIncidentInput("Пропадает Wi-Fi","Соединение прерывается каждые пять минут","Network","Wi-Fi","single_user","intermittent","Демо"),
        new CreateIncidentInput("Сервер Git недоступен","У всей команды ошибка 503","Server","Git","team","unavailable","Демо")
    })
    {
        var result = await incidents.CreateAsync(item, default);
        var id = result.Incident.Id;
        await repo.SetMetaAsync(Owner(id), "1");
        if (item.ServiceName != "Wi-Fi") await incidents.UpdateStatusAsync(id, "IN_PROGRESS", null, "Дежурный", default);
        if (item.ServiceName == "VPN") await incidents.UpdateStatusAsync(id, "RESOLVED", null, "Дежурный", default);
    }
}
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    var desk = ctx.Request.Path.StartsWithSegments("/desk");
    if (desk || ctx.Request.Path.StartsWithSegments("/api"))
    {
        var uid = ctx.Request.Headers["X-Demo"].ToString();
        var user = demo ? uid switch
        {
            "2" => new TelegramUser(2, "Ирина Котова", true, true),
            "3" => new TelegramUser(3, "Олег Зорин", false, true),
            _ => new TelegramUser(1, "Алексей Морозов", false, true)
        } : TelegramUser.Verify(ctx.Request.Headers["X-Telegram"].ToString(), token, admins);
        if (user == null)
        {
            // Telegram supplies initData in the fragment, invisible to the first HTTP request.
            if (desk && !ctx.Request.Headers.ContainsKey("X-Telegram"))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.SendFileAsync(Path.Combine(root, "miniapp/desk-login.html"));
                return;
            }
            await Error(401, "Откройте приложение через Telegram").ExecuteAsync(ctx);
            return;
        }
        if ((desk || ctx.Request.Path.StartsWithSegments("/api/admin")) && !user.Admin)
        {
            await Error(403, "Доступ только для администраторов").ExecuteAsync(ctx);
            return;
        }
        ctx.Items["user"] = user;
    }
    try { await next(); }
    catch (IntegrationException) { await Error(400, "Проверьте данные заявки, допустимый статус и доступность CLIPS.").ExecuteAsync(ctx); }
    catch (ArgumentException) { await Error(400, "Некорректные данные").ExecuteAsync(ctx); }
});
app.MapGet("/", () => Results.File(Path.Combine(root, "miniapp/index.html"), "text/html; charset=utf-8"));
app.MapGet("/style.css", () => Results.File(Path.Combine(root, "miniapp/style.css"), "text/css; charset=utf-8"));
app.MapGet("/desk", () => Results.File(Path.Combine(root, "frontend/dist/index.html"), "text/html; charset=utf-8"));
app.MapGet("/api/admin/panel", () => Results.File(Path.Combine(root, "miniapp/admin.html"), "text/html; charset=utf-8"));
app.MapGet("/api/me", (HttpContext ctx) => Identity(ctx));

object View(Incident i, bool linked, IReadOnlyList<IncidentHistoryEntry>? history = null) => new
{
    i.Id,
    i.Title,
    i.Description,
    i.Status,
    created = i.CreatedAt,
    service_name = i.ServiceName,
    source = linked ? "Mini App" : "MCP",
    decision = new { priority = i.Priority, reasons = i.ClipsReasons, matched_rules = i.ClipsRule is null ? Array.Empty<string>() : new[] { i.ClipsRule } },
    history = history?.Where(x => x.Field == "Status").Select(x => new { status = x.NewValue, at = x.ChangedAt, x.Comment })
};
async Task<IResult> Details(long id, TelegramUser user)
{
    var owner = await repo.GetMetaAsync(Owner(id));
    if ((!user.Admin && owner != user.Id.ToString()) || await repo.GetByIdAsync(id) == null) return Error(404, "Заявка не найдена");
    var d = await incidents.GetAsync(id, default);
    return Results.Ok(View(d.Incident, owner != null, d.History));
}
app.MapGet("/api/incidents/{id:long}", (long id, HttpContext ctx) => Details(id, Identity(ctx)));
app.MapGet("/api/incidents", async (HttpContext ctx) =>
{
    var user = Identity(ctx);
    var list = new List<object>();
    // Filter by authenticated ownership before displaying tickets. ReportedBy is free text.
    await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = repo.DatabasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
    await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT i.Id,i.Title,i.Status,i.CreatedAt,i.ServiceName,i.Priority,m.Value FROM Incidents i LEFT JOIN Meta m ON m.Key='miniapp:owner:'||i.Id WHERE @admin=1 OR m.Value=@uid ORDER BY i.Id DESC";
    cmd.Parameters.AddWithValue("@admin", user.Admin ? 1 : 0);
    cmd.Parameters.AddWithValue("@uid", user.Id.ToString());
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
        list.Add(new
        {
            id = reader.GetInt64(0),
            title = reader.GetString(1),
            status = reader.GetString(2),
            created = reader.GetString(3),
            service_name = reader.GetString(4),
            decision = new { priority = reader.GetString(5) },
            source = reader.IsDBNull(6) ? "MCP" : "Mini App"
        });
    }
    return list;
});
app.MapPost("/api/incidents", async (NewTicket form, HttpContext ctx) =>
{
    var user = Identity(ctx);
    if (new[] { form.title, form.description, form.service_name, form.category, form.affected_scope, form.service_status }.Any(string.IsNullOrWhiteSpace))
        return Error(400, "Заполните все поля");
    if (!Guid.TryParse(ctx.Request.Headers["X-Request-Id"], out var key)) return Error(400, "Не задан идентификатор запроса");
    var requestKey = $"miniapp:request:{user.Id}:{key}";
    await gate.WaitAsync(ctx.RequestAborted);
    try
    {
        if (long.TryParse(await repo.GetMetaAsync(requestKey), out var prior)) return await Details(prior, user);
        var result = await incidents.CreateAsync(new CreateIncidentInput(form.title, form.description, form.category,
            form.service_name, form.affected_scope, form.service_status, $"Telegram {user.Id}"), default);
        var id = result.Incident.Id;
        if (result.Duplicate && await repo.GetMetaAsync(Owner(id)) != user.Id.ToString())
            return Error(409, "Похожая заявка уже существует. Уточните тему для отдельного обращения.");
        if (!result.Duplicate) await repo.SetMetaAsync(Owner(id), user.Id.ToString());
        await repo.SetMetaAsync(requestKey, id.ToString());
        return await Details(id, user);
    }
    finally { gate.Release(); }
});
app.MapPost("/api/incidents/{id:long}/status", async (long id, Change change, HttpContext ctx) =>
{
    var user = Identity(ctx);
    if (!user.Admin) return Error(403, "Только для дежурного");
    await incidents.UpdateStatusAsync(id, change.status, null, $"Telegram {user.Id}", ctx.RequestAborted);
    var owner = await repo.GetMetaAsync(Owner(id));
    if (!demo && owner != null && Read("TELEGRAM_NOTIFY_USER") == "1")
    {
        var state = change.status switch { "IN_PROGRESS" => "в работе", "RESOLVED" => "решена", "CLOSED" => "закрыта", _ => change.status };
        try { await tg.SendMessageAsync(owner, $"Заявка №{id} — {state}", null, false, true, default); }
        catch (Exception ex) when (ex is IntegrationException or HttpRequestException or TaskCanceledException)
        {
            app.Logger.LogWarning("Не удалось доставить обновление заявки {Id}", id);
        }
    }
    return await Details(id, user);
});
await app.RunAsync();

record NewTicket(string title, string description, string category, string service_name, string affected_scope, string service_status);
record Change(string status);


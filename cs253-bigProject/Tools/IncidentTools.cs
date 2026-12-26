using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol.Server;
using TelegramMailMcp.Integrations;
using TelegramMailMcp.Services;

namespace TelegramMailMcp.Tools;

[McpServerToolType]
public sealed class IncidentTools(IncidentService incidents, ToolRunner runner)
{
    [McpServerTool(
        Name = "create_incident",
        Title = "Инциденты: зарегистрировать",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = true)]
    [Description(
        "Регистрирует технический инцидент. Приоритет НЕ принимается от модели: MCP-сервер передаёт " +
        "структурированные факты в CLIPS и сохраняет вычисленный экспертной системой приоритет, причины " +
        "и необходимость уведомления. При необходимости сразу отправляет уведомление ответственному чату. " +
        "Возвращает инцидент, решение CLIPS, признак дубликата и результат уведомления.")]
    public Task<string> CreateIncident(
        [Description("Краткое название проблемы, 3–200 символов. Например: «Сервер Git недоступен».")]
        string title,
        [Description("Подробное описание проблемы, 5–4000 символов. Только факты, известные пользователю.")]
        string description,
        [Description("Категория: Network, Server, Database, Application, Hardware, Access или Other.")]
        string category,
        [Description("Название затронутого сервиса, сервера или устройства. Может быть пустым, если неизвестно.")]
        string service_name,
        [Description("Масштаб: single_user, several_users, team, whole_service или unknown. Если пользователь не сказал — unknown.")]
        string affected_scope,
        [Description("Состояние сервиса: operational, degraded, unavailable, intermittent или unknown.")]
        string service_status,
        [Description("Необязательно: кто сообщил проблему (имя или Telegram username).")]
        string? reported_by = null,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await incidents.CreateAsync(
                new CreateIncidentInput(
                    title,
                    description,
                    category,
                    service_name,
                    affected_scope,
                    service_status,
                    reported_by),
                ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "get_incident",
        Title = "Инциденты: подробности",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Возвращает инцидент по номеру вместе с историей изменения статуса и уведомлений.")]
    public Task<string> GetIncident(
        [Description("Числовой идентификатор инцидента.")]
        long incident_id,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await incidents.GetAsync(incident_id, ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "list_incidents",
        Title = "Инциденты: список",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false)]
    [Description(
        "Возвращает инциденты с фильтрами по приоритету, категории, статусу и сервису. " +
        "Для открытых заявок используйте open_only=true. Сортировка: сначала новые.")]
    public Task<string> ListIncidents(
        [Description("Необязательный приоритет: LOW, MEDIUM, HIGH, CRITICAL или NEEDS_TRIAGE.")]
        string? priority = null,
        [Description("Необязательная категория: Network, Server, Database, Application, Hardware, Access, Other.")]
        string? category = null,
        [Description("Необязательный статус: NEW, IN_PROGRESS, RESOLVED или CLOSED.")]
        string? status = null,
        [Description("Необязательное точное название сервиса (без учёта регистра).")]
        string? service_name = null,
        [Description("true — только незакрытые инциденты. По умолчанию false.")]
        bool open_only = false,
        [Description("Максимум записей, 1–200. По умолчанию 20.")]
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await incidents.ListAsync(
                priority,
                category,
                status,
                service_name,
                open_only,
                limit,
                ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "update_incident_status",
        Title = "Инциденты: изменить статус",
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = false)]
    [Description(
        "Меняет статус инцидента с проверкой допустимых переходов: NEW → IN_PROGRESS/CLOSED, " +
        "IN_PROGRESS → RESOLVED/CLOSED, RESOLVED → CLOSED/IN_PROGRESS. Каждое изменение пишется в историю.")]
    public Task<string> UpdateIncidentStatus(
        [Description("Числовой идентификатор инцидента.")]
        long incident_id,
        [Description("Новый статус: NEW, IN_PROGRESS, RESOLVED или CLOSED.")]
        string status,
        [Description("Необязательный комментарий к изменению.")]
        string? comment = null,
        [Description("Необязательно: кто изменил статус.")]
        string? changed_by = null,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await incidents.UpdateStatusAsync(
                incident_id,
                status,
                comment,
                changed_by,
                ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "notify_telegram_support",
        Title = "Инциденты: уведомить ответственных",
        ReadOnly = false,
        Destructive = true,
        Idempotent = true,
        OpenWorld = true)]
    [Description(
        "Отправляет уведомление об инциденте в заранее настроенный Telegram-чат ответственных " +
        "(SUPPORT_TELEGRAM_CHAT_ID). Сервер сам проверяет, разрешил ли CLIPS уведомление, и не отправляет " +
        "одно и то же уведомление повторно. Произвольный chat_id указать нельзя.")]
    public Task<string> NotifyTelegramSupport(
        [Description("Числовой идентификатор инцидента.")]
        long incident_id,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await incidents.NotifyAsync(incident_id, ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "get_incident_report",
        Title = "Инциденты: отчёт",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false)]
    [Description(
        "Строит отчёт по реальным данным SQLite: новые, закрытые, открытые, критические и высокие " +
        "инциденты, разбивка по категориям/приоритетам/статусам и список проблем, требующих внимания. " +
        "По умолчанию — текущий день.")]
    public Task<string> GetIncidentReport(
        [Description("Необязательная начальная дата периода в формате yyyy-MM-dd. По умолчанию сегодня.")]
        string? from_date = null,
        [Description("Необязательная конечная дата периода в формате yyyy-MM-dd (включительно). По умолчанию равна from_date.")]
        string? to_date = null,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct =>
            {
                var from = ParseDate(from_date, "from_date");
                var to = ParseDate(to_date, "to_date");
                var report = await incidents.BuildReportAsync(from, to, ct);
                var effectiveFrom = from ?? to ?? incidents.TodayLocal;
                var effectiveTo = to ?? effectiveFrom;
                var periodText = effectiveFrom == effectiveTo
                    ? effectiveFrom.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)
                    : $"{effectiveFrom:dd.MM.yyyy}–{effectiveTo:dd.MM.yyyy}";
                return JsonOutput.Serialize(new
                {
                    report,
                    period = periodText,
                    text = incidents.FormatReport(report, effectiveFrom),
                });
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "check_open_incidents",
        Title = "Инциденты: проверить и уведомить",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = true)]
    [Description(
        "Ручной запуск автоматической проверки: находит открытые инциденты, для которых CLIPS требует " +
        "уведомление и которые ещё не отправлены, и отправляет уведомления в настроенный чат. " +
        "Повторные уведомления исключены.")]
    public Task<string> CheckOpenIncidents(CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await incidents.SendPendingNotificationsAsync(ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "send_daily_report",
        Title = "Инциденты: отправить дневной отчёт",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = true)]
    [Description(
        "Формирует и сразу отправляет ежедневный отчёт в настроенный Telegram-чат ответственных. " +
        "Используйте для ручной проверки автоматизации.")]
    public Task<string> SendDailyReport(
        [Description("Необязательная дата отчёта в формате yyyy-MM-dd. По умолчанию сегодня.")]
        string? date = null,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct =>
            {
                var parsed = ParseDate(date, "date") ?? incidents.TodayLocal;
                var (report, text) = await incidents.SendDailyReportAsync(parsed, ct);
                return JsonOutput.Serialize(new
                {
                    sent = true,
                    date = parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    report,
                    text,
                });
            },
            cancellationToken);
    }

    private static DateOnly? ParseDate(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!DateOnly.TryParseExact(
                value.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date))
        {
            throw new IntegrationException($"{field} должен быть датой в формате yyyy-MM-dd.");
        }

        return date;
    }
}

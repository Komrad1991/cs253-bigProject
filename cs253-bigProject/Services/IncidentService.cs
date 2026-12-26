using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using TelegramMailMcp.Clips;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Data;
using TelegramMailMcp.Integrations;
using TelegramMailMcp.Models;

namespace TelegramMailMcp.Services;

public sealed record CreateIncidentInput(
    string Title,
    string Description,
    string Category,
    string ServiceName,
    string AffectedScope,
    string ServiceStatus,
    string? ReportedBy);

public sealed record CreateIncidentResult(
    Incident Incident,
    ClipsDecision Decision,
    bool Duplicate,
    NotificationDelivery Notification,
    string Message);

public sealed record IncidentDetails(
    Incident Incident,
    IReadOnlyList<IncidentHistoryEntry> History);

public sealed record StatusChangeResult(
    Incident Incident,
    string PreviousStatus,
    IReadOnlyList<string> AllowedNextStatuses);

public sealed record PendingNotificationResult(
    int Checked,
    int Sent,
    int Failed,
    IReadOnlyList<string> Details);

/// <summary>
/// Application service for the incident lifecycle. It is the only component that
/// calls CLIPS for classification; the model cannot pass a priority in.
/// </summary>
public sealed class IncidentService(
    IncidentRepository repository,
    ClipsEngineClient clips,
    SupportNotifier notifier,
    IncidentConfig incidentConfig,
    AutomationConfig automation,
    SupportConfig support)
{
    public DateOnly TodayLocal =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, automation.TimeZone).DateTime);

    public async Task<CreateIncidentResult> CreateAsync(
        CreateIncidentInput input,
        CancellationToken cancellationToken)
    {
        var title = RequireText(input.Title, "title", 3, 200);
        var description = RequireText(input.Description, "description", 5, 4000);
        var serviceName = OptionalText(input.ServiceName, "service_name", 200);
        var reportedBy = OptionalText(input.ReportedBy, "reported_by", 100);
        var category = Normalize(
            () => IncidentValues.NormalizeCategory(input.Category),
            "category");
        var scope = Normalize(
            () => IncidentValues.NormalizeScope(input.AffectedScope),
            "affected_scope");
        var serviceStatus = Normalize(
            () => IncidentValues.NormalizeServiceStatus(input.ServiceStatus),
            "service_status");
        var criticalService = incidentConfig.IsCriticalService(serviceName);

        ClipsDecision decision;
        try
        {
            decision = await clips.ClassifyAsync(
                new ClipsFacts(
                    title,
                    description,
                    category,
                    serviceName,
                    scope,
                    serviceStatus,
                    criticalService,
                    DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
                cancellationToken);
        }
        catch (IntegrationException)
        {
            throw;
        }

        var dedupKey = IncidentValues.DeduplicationKey(title, serviceName);
        var duplicate = await repository.FindActiveDuplicateAsync(
            dedupKey,
            DateTimeOffset.UtcNow.AddHours(-incidentConfig.DeduplicationWindowHours),
            cancellationToken);
        if (duplicate is not null)
        {
            return new CreateIncidentResult(
                duplicate,
                decision,
                true,
                new NotificationDelivery(
                    decision.NotifyRequired,
                    duplicate.NotificationSentAt is not null,
                    null,
                    null,
                    duplicate.NotificationSentAt),
                $"Похожий активный инцидент уже зарегистрирован: #{duplicate.Id}. Новый инцидент не создан.");
        }

        var incident = await repository.CreateAsync(
            new NewIncident(
                title,
                description,
                category,
                serviceName,
                scope,
                serviceStatus,
                decision.Priority,
                decision.PriorityRule,
                decision.Reasons,
                decision.NotifyRequired,
                reportedBy,
                dedupKey),
            cancellationToken);

        NotificationDelivery notification = new(
            decision.NotifyRequired,
            false,
            null,
            null,
            null);

        if (decision.NotifyRequired && support.AutoNotify && notifier.IsConfigured)
        {
            notification = await notifier.SendIncidentAsync(incident, cancellationToken);
        }
        else if (decision.NotifyRequired && support.AutoNotify && !notifier.IsConfigured)
        {
            notification = new NotificationDelivery(
                true,
                false,
                "SUPPORT_TELEGRAM_CHAT_ID не настроен: уведомление не отправлено.",
                null,
                null);
        }
        else if (decision.NotifyRequired)
        {
            notification = new NotificationDelivery(
                true,
                false,
                null,
                null,
                null,
                "Автоматическая отправка отключена (SUPPORT_AUTO_NOTIFY=false).");
        }

        return new CreateIncidentResult(
            incident,
            decision,
            false,
            notification,
            decision.NotifyRequired
                ? "Инцидент зарегистрирован. Требуется уведомление ответственного."
                : "Инцидент зарегистрирован.");
    }

    public async Task<IncidentDetails> GetAsync(long id, CancellationToken cancellationToken)
    {
        var incident = await repository.GetByIdAsync(id, cancellationToken)
            ?? throw new IntegrationException($"Инцидент #{id} не найден.");
        var history = await repository.GetHistoryAsync(id, cancellationToken);
        return new IncidentDetails(incident, history);
    }

    public async Task<IReadOnlyList<Incident>> ListAsync(
        string? priority,
        string? category,
        string? status,
        string? serviceName,
        bool openOnly,
        int limit,
        CancellationToken cancellationToken)
    {
        string? normalizedPriority = null;
        if (!string.IsNullOrWhiteSpace(priority))
        {
            normalizedPriority = Normalize(() => IncidentValues.NormalizePriority(priority), "priority");
        }

        string? normalizedCategory = null;
        if (!string.IsNullOrWhiteSpace(category))
        {
            normalizedCategory = Normalize(() => IncidentValues.NormalizeCategory(category), "category");
        }

        string? normalizedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            normalizedStatus = Normalize(() => IncidentValues.NormalizeStatus(status), "status");
        }

        var normalizedService = OptionalText(serviceName, "service_name", 200);
        return await repository.ListAsync(
            new IncidentFilters(
                normalizedPriority,
                normalizedCategory,
                normalizedStatus,
                normalizedService.Length == 0 ? null : normalizedService,
                openOnly,
                limit),
            cancellationToken);
    }

    public async Task<StatusChangeResult> UpdateStatusAsync(
        long id,
        string newStatus,
        string? comment,
        string? changedBy,
        CancellationToken cancellationToken)
    {
        var normalizedStatus = Normalize(() => IncidentValues.NormalizeStatus(newStatus), "status");
        var actor = OptionalText(changedBy, "changed_by", 100);
        var note = OptionalText(comment, "comment", 1000);
        var existing = await repository.GetByIdAsync(id, cancellationToken)
            ?? throw new IntegrationException($"Инцидент #{id} не найден.");

        if (!IncidentValues.IsAllowedTransition(existing.Status, normalizedStatus))
        {
            var allowed = IncidentValues.AllowedNextStatuses(existing.Status);
            throw new IntegrationException(
                $"Недопустимый переход статуса {existing.Status} → {normalizedStatus}. " +
                $"Допустимо: {(allowed.Count == 0 ? "нет переходов, заявка закрыта" : string.Join(", ", allowed))}.");
        }

        var updated = await repository.UpdateStatusAsync(
            id,
            normalizedStatus,
            actor.Length == 0 ? "hermes" : actor,
            note.Length == 0 ? null : note,
            cancellationToken)
            ?? throw new IntegrationException($"Инцидент #{id} не найден.");

        return new StatusChangeResult(
            updated,
            existing.Status,
            IncidentValues.AllowedNextStatuses(updated.Status).Order(StringComparer.Ordinal).ToArray());
    }

    public async Task<NotificationDelivery> NotifyAsync(long id, CancellationToken cancellationToken)
    {
        var incident = await repository.GetByIdAsync(id, cancellationToken)
            ?? throw new IntegrationException($"Инцидент #{id} не найден.");

        if (!incident.NotificationRequired)
        {
            throw new IntegrationException(
                $"CLIPS не требует срочного уведомления по инциденту #{id}. Отправка запрещена.");
        }

        if (incident.NotificationSentAt is not null)
        {
            return new NotificationDelivery(
                true,
                true,
                null,
                null,
                incident.NotificationSentAt,
                "Уведомление уже отправлено; повторная отправка не выполнялась.");
        }

        if (!notifier.IsConfigured)
        {
            throw new IntegrationException(
                "Уведомления не настроены: задайте SUPPORT_TELEGRAM_CHAT_ID в окружении или .env.");
        }

        return await notifier.SendIncidentAsync(incident, cancellationToken);
    }

    public async Task<PendingNotificationResult> SendPendingNotificationsAsync(
        CancellationToken cancellationToken)
    {
        var pending = await repository.GetPendingNotificationsAsync(50, cancellationToken);
        var sent = 0;
        var failed = 0;
        var details = new List<string>();

        foreach (var incident in pending)
        {
            var result = await notifier.SendIncidentAsync(incident, cancellationToken);
            if (result.Sent)
            {
                sent++;
                details.Add($"#{incident.Id} {incident.Priority}: отправлено.");
            }
            else
            {
                failed++;
                details.Add($"#{incident.Id} {incident.Priority}: не отправлено ({result.Error ?? "нет причины"}).");
            }
        }

        return new PendingNotificationResult(pending.Count, sent, failed, details);
    }

    public async Task<IncidentReport> BuildReportAsync(
        DateOnly? fromDate,
        DateOnly? toDate,
        CancellationToken cancellationToken)
    {
        var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, automation.TimeZone);
        var from = fromDate ?? toDate ?? DateOnly.FromDateTime(nowLocal.DateTime);
        var to = toDate ?? from;
        if (to < from)
        {
            throw new IntegrationException("Дата окончания периода не может быть раньше даты начала.");
        }

        if (to.DayNumber - from.DayNumber > 366)
        {
            throw new IntegrationException("Период отчёта не должен превышать 366 дней.");
        }

        var fromUtc = ToUtc(from, automation.TimeZone);
        var toUtc = ToUtc(to.AddDays(1), automation.TimeZone);
        return await repository.BuildReportAsync(fromUtc, toUtc, cancellationToken);
    }

    public async Task<(IncidentReport Report, string Text)> BuildDailyReportAsync(
        DateOnly date,
        CancellationToken cancellationToken)
    {
        var report = await BuildReportAsync(date, date, cancellationToken);
        return (report, FormatReport(report, date));
    }

    public async Task<(IncidentReport Report, string Text)> SendDailyReportAsync(
        DateOnly date,
        CancellationToken cancellationToken)
    {
        var result = await BuildDailyReportAsync(date, cancellationToken);
        await notifier.SendTextAsync(result.Text, cancellationToken);
        return result;
    }

    public string FormatReport(IncidentReport report, DateOnly date)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Отчёт по инцидентам за {date:dd.MM.yyyy}");
        builder.AppendLine($"Новых: {report.Counts.NewCount}");
        builder.AppendLine($"Закрытых: {report.Counts.ClosedCount}");
        builder.AppendLine($"Открытых сейчас: {report.Counts.OpenCount}");
        builder.AppendLine($"Критических открытых: {report.Counts.CriticalCount}");
        builder.AppendLine($"Высоких открытых: {report.Counts.HighCount}");

        if (report.ByCategory.Count > 0)
        {
            builder.AppendLine(
                "По категориям: " +
                string.Join(", ", report.ByCategory.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value}")));
        }

        if (report.ByPriority.Count > 0)
        {
            builder.AppendLine(
                "По приоритетам: " +
                string.Join(", ", report.ByPriority.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value}")));
        }

        if (report.Attention.Count == 0)
        {
            builder.AppendLine("Проблем, требующих внимания, нет.");
        }
        else
        {
            builder.AppendLine("Требуют внимания:");
            foreach (var incident in report.Attention.Take(15))
            {
                builder.AppendLine($"#{incident.Id} [{incident.Priority}] {incident.Title} ({incident.ServiceName})");
            }

            if (report.Attention.Count > 15)
            {
                builder.AppendLine($"… и ещё {report.Attention.Count - 15}.");
            }
        }

        var text = builder.ToString().TrimEnd();
        return text.Length <= 4000 ? text : text[..3990] + "\n…";
    }

    private static DateTimeOffset ToUtc(DateOnly date, TimeZoneInfo timeZone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        var offset = timeZone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    private static string RequireText(string? value, string field, int min, int max)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length < min)
        {
            throw new IntegrationException($"Поле {field} должно содержать минимум {min} символов.");
        }

        if (text.Length > max)
        {
            throw new IntegrationException($"Поле {field} длиннее {max} символов.");
        }

        return text;
    }

    private static string OptionalText(string? value, string field, int max)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length > max)
        {
            throw new IntegrationException($"Поле {field} длиннее {max} символов.");
        }

        return text;
    }

    private static string Normalize(Func<string> normalize, string field)
    {
        try
        {
            return normalize();
        }
        catch (ArgumentException ex)
        {
            throw new IntegrationException($"Некорректное поле {field}: {ex.Message}");
        }
    }
}

using Microsoft.Extensions.Logging;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Data;
using TelegramMailMcp.Integrations;
using TelegramMailMcp.Models;

namespace TelegramMailMcp.Services;

public sealed record NotificationDelivery(
    bool Required,
    bool Sent,
    string? Error,
    long? MessageId,
    DateTimeOffset? SentAt,
    string? Message = null);

/// <summary>
/// Sends support notifications to the single configured chat. The notifier owns
/// the claim/complete cycle so a failed Telegram call can be retried and the same
/// incident is never delivered twice.
/// </summary>
public sealed class SupportNotifier(
    SupportConfig support,
    AutomationConfig automation,
    TelegramService telegram,
    IncidentRepository repository,
    ILogger<SupportNotifier> logger)
{
    public bool IsConfigured => support.IsConfigured;

    public string? ChatId => support.ChatId;

    public async Task<NotificationDelivery> SendIncidentAsync(
        Incident incident,
        CancellationToken cancellationToken)
    {
        if (!incident.NotificationRequired)
        {
            return new NotificationDelivery(false, false, null, null, null);
        }

        if (!support.IsConfigured)
        {
            return new NotificationDelivery(
                true,
                false,
                "SUPPORT_TELEGRAM_CHAT_ID не настроен: уведомление не отправлено.",
                null,
                null);
        }

        if (incident.NotificationSentAt is not null)
        {
            return new NotificationDelivery(
                true,
                true,
                null,
                null,
                incident.NotificationSentAt,
                "Уведомление уже было отправлено.");
        }

        var claimed = await repository.TryClaimNotificationAsync(incident.Id, cancellationToken);
        if (!claimed)
        {
            return new NotificationDelivery(
                true,
                false,
                "Уведомление уже отправляется другим процессом или инцидент закрыт.",
                null,
                null);
        }

        try
        {
            var text = FormatIncident(incident);
            var sent = await telegram.SendMessageAsync(
                support.ChatId!,
                text,
                parseMode: null,
                disableNotification: false,
                disableWebPagePreview: true,
                cancellationToken);
            var sentAt = DateTimeOffset.UtcNow;
            await repository.CompleteNotificationAsync(incident.Id, sent.MessageId, cancellationToken);
            return new NotificationDelivery(true, true, null, sent.MessageId, sentAt);
        }
        catch (IntegrationException ex)
        {
            await repository.CancelNotificationClaimAsync(incident.Id, cancellationToken);
            logger.LogWarning("Telegram notification for incident {IncidentId} failed: {Error}", incident.Id, ex.Message);
            return new NotificationDelivery(true, false, ex.Message, null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await repository.CancelNotificationClaimAsync(incident.Id, cancellationToken);
            logger.LogError(ex, "Unexpected error while notifying about incident {IncidentId}.", incident.Id);
            return new NotificationDelivery(
                true,
                false,
                "Внутренняя ошибка отправки уведомления. Подробности в stderr-журнале.",
                null,
                null);
        }
    }

    public async Task SendTextAsync(string text, CancellationToken cancellationToken)
    {
        if (!support.IsConfigured)
        {
            throw new IntegrationException(
                "Telegram для ответственных не настроен: задайте SUPPORT_TELEGRAM_CHAT_ID.");
        }

        await telegram.SendMessageAsync(
            support.ChatId!,
            text,
            parseMode: null,
            disableNotification: false,
            disableWebPagePreview: true,
            cancellationToken);
    }

    public string FormatIncident(Incident incident)
    {
        var local = TimeZoneInfo.ConvertTime(incident.CreatedAt, automation.TimeZone);
        var lines = new List<string>
        {
            $"Инцидент #{incident.Id} — {incident.Priority}",
            $"Проблема: {incident.Title}",
            $"Категория: {incident.Category}",
            $"Сервис: {(string.IsNullOrWhiteSpace(incident.ServiceName) ? "не указан" : incident.ServiceName)}",
            $"Масштаб: {incident.AffectedScope}",
            $"Состояние: {incident.ServiceStatus}",
            $"Статус: {incident.Status}",
            $"Создан: {local:dd.MM.yyyy HH:mm}",
        };

        if (incident.ClipsReasons.Count > 0)
        {
            lines.Add("Причины решения CLIPS:");
            lines.AddRange(incident.ClipsReasons.Select(reason => $"• {reason}"));
        }

        var text = string.Join('\n', lines);
        return text.Length <= 4000 ? text : text[..3990] + "\n…";
    }
}

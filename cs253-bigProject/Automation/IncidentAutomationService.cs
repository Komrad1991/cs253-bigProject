using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Data;
using TelegramMailMcp.Integrations;
using TelegramMailMcp.Services;

namespace TelegramMailMcp.Automation;

/// <summary>
/// Periodic maintenance: retries pending critical notifications and sends the
/// daily report once per local date. It runs inside the MCP server process, so no
/// Telegram user has to be online and no second getUpdates loop is started.
/// </summary>
public sealed class IncidentAutomationService(
    IncidentService incidents,
    IncidentRepository repository,
    SupportNotifier notifier,
    AutomationConfig automation,
    SupportConfig support,
    ILogger<IncidentAutomationService> logger) : BackgroundService
{
    private const string DailyReportMetaKey = "LastDailyReportDate";
    private bool _unconfiguredWarningLogged;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!automation.Enabled)
        {
            logger.LogInformation("Incident automation is disabled (AUTOMATION_ENABLED=false).");
            return;
        }

        logger.LogInformation(
            "Incident automation started: check every {Interval} min, daily report at {Time} ({Zone}).",
            automation.CheckIntervalMinutes,
            automation.DailyReportTime.ToString("HH:mm"),
            automation.TimeZone.Id);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(automation.CheckIntervalMinutes));
        do
        {
            try
            {
                await RunCycleAsync(DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Automation must never take the MCP server down.
                logger.LogError(ex, "Incident automation cycle failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RunCycleAsync(DateTimeOffset utcNow, CancellationToken cancellationToken)
    {
        if (!support.IsConfigured)
        {
            if (!_unconfiguredWarningLogged)
            {
                logger.LogWarning(
                    "Automation is active but SUPPORT_TELEGRAM_CHAT_ID is empty; notifications and daily report are skipped.");
                _unconfiguredWarningLogged = true;
            }

            return;
        }

        var pending = await incidents.SendPendingNotificationsAsync(cancellationToken);
        if (pending.Checked > 0)
        {
            logger.LogInformation(
                "Automation notification pass: checked {Checked}, sent {Sent}, failed {Failed}.",
                pending.Checked,
                pending.Sent,
                pending.Failed);
        }

        if (!automation.DailyReportEnabled)
        {
            return;
        }

        var localNow = TimeZoneInfo.ConvertTime(utcNow, automation.TimeZone);
        var today = DateOnly.FromDateTime(localNow.DateTime);
        if (TimeOnly.FromDateTime(localNow.DateTime) < automation.DailyReportTime)
        {
            return;
        }

        var lastDate = await repository.GetMetaAsync(DailyReportMetaKey, cancellationToken);
        if (string.Equals(lastDate, today.ToString("yyyy-MM-dd"), StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var (_, text) = await incidents.BuildDailyReportAsync(today, cancellationToken);
            await notifier.SendTextAsync(text, cancellationToken);
            await repository.SetMetaAsync(DailyReportMetaKey, today.ToString("yyyy-MM-dd"), cancellationToken);
            logger.LogInformation("Daily incident report for {Date} sent.", today);
        }
        catch (IntegrationException ex)
        {
            logger.LogWarning("Daily report was not sent: {Error}", ex.Message);
        }
    }
}

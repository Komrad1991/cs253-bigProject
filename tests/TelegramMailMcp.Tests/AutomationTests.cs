using TelegramMailMcp.Automation;

namespace TelegramMailMcp.Tests;

public sealed class AutomationTests
{
    [Fact]
    public async Task PendingNotification_IsRetriedWithoutDuplicates()
    {
        await using var harness = await IncidentTestHarness.StartAsync();
        harness.Telegram.FlakyFailuresRemaining = 1;
        var automation = harness.Config.Automation with { DailyReportEnabled = false };
        var service = harness.CreateAutomation(automation);

        var created = await harness.CreateAsync(
            title: "TEST_FLAKY: база данных недоступна",
            description: "Сервис недоступен для всей команды",
            category: "Database",
            serviceName: "main-db",
            scope: "team",
            status: "unavailable");

        Assert.True(created.Notification.Required);
        Assert.False(created.Notification.Sent);
        Assert.Null((await harness.Repository.GetByIdAsync(created.Incident.Id))!.NotificationSentAt);
        Assert.Single(harness.Telegram.Requests);

        await service.RunCycleAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        var stored = await harness.Repository.GetByIdAsync(created.Incident.Id);
        Assert.NotNull(stored);
        Assert.NotNull(stored.NotificationSentAt);
        Assert.Equal(2, harness.Telegram.Requests.Count);

        // Second pass: nothing pending, so no third message.
        await service.RunCycleAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(2, harness.Telegram.Requests.Count);
    }

    [Fact]
    public async Task DailyReport_IsSentOncePerDayAfterConfiguredTime()
    {
        await using var harness = await IncidentTestHarness.StartAsync();
        var automation = harness.Config.Automation with
        {
            DailyReportTime = new TimeOnly(0, 0),
            DailyReportEnabled = true,
        };
        var service = harness.CreateAutomation(automation);
        await harness.CreateAsync(
            title: "Сервер недоступен",
            description: "Вся команда не может подключиться",
            category: "Server",
            serviceName: "git-server",
            scope: "team",
            status: "unavailable");
        var before = harness.Telegram.Requests.Count;

        await service.RunCycleAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(before + 1, harness.Telegram.Requests.Count);
        var reportRequest = harness.Telegram.Requests[^1];
        using (var document = System.Text.Json.JsonDocument.Parse(reportRequest.Body))
        {
            var text = document.RootElement.GetProperty("text").GetString()!;
            Assert.Contains("Отчёт по инцидентам", text, StringComparison.Ordinal);
            Assert.Contains("Новых: 1", text, StringComparison.Ordinal);
            Assert.Contains("Критических открытых: 1", text, StringComparison.Ordinal);
            Assert.Contains("Требуют внимания", text, StringComparison.Ordinal);
        }

        // Same local date: the report is not repeated.
        await service.RunCycleAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(before + 1, harness.Telegram.Requests.Count);
    }

    [Fact]
    public async Task DailyReport_BeforeConfiguredTime_IsNotSent()
    {
        await using var harness = await IncidentTestHarness.StartAsync();
        var automation = harness.Config.Automation with
        {
            DailyReportTime = new TimeOnly(23, 59),
            DailyReportEnabled = true,
        };
        var service = harness.CreateAutomation(automation);
        var morning = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(6), TimeSpan.Zero);

        await service.RunCycleAsync(morning, CancellationToken.None);

        Assert.Empty(harness.Telegram.Requests);
    }

    [Fact]
    public async Task CriticalIncidentWithoutSupportChat_ReportsActionableError()
    {
        await using var harness = await IncidentTestHarness.StartAsync(chatId: "");

        var created = await harness.CreateAsync(
            title: "Критический сбой",
            description: "Сервис недоступен для всех",
            category: "Application",
            serviceName: "portal",
            scope: "whole_service",
            status: "unavailable");

        Assert.True(created.Notification.Required);
        Assert.False(created.Notification.Sent);
        Assert.Contains("SUPPORT_TELEGRAM_CHAT_ID", created.Notification.Error, StringComparison.Ordinal);

        var repositoryError = await Assert.ThrowsAsync<TelegramMailMcp.Integrations.IntegrationException>(
            () => harness.Incidents.NotifyAsync(created.Incident.Id, CancellationToken.None));
        Assert.Contains("SUPPORT_TELEGRAM_CHAT_ID", repositoryError.Message, StringComparison.Ordinal);
    }
}

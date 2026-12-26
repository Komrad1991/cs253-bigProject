using System.Text.Json;
using TelegramMailMcp.Integrations;
using TelegramMailMcp.Models;

namespace TelegramMailMcp.Tests;

public sealed class IncidentPipelineTests
{
    [Fact]
    public async Task LowIncident_IsClassifiedAndPersisted()
    {
        await using var harness = await IncidentTestHarness.StartAsync();

        var result = await harness.CreateAsync(
            title: "Мерцает монитор",
            description: "У одного пользователя немного мерцает монитор",
            category: "Hardware",
            scope: "single_user",
            status: "degraded");

        Assert.False(result.Duplicate);
        Assert.Equal("LOW", result.Decision.Priority);
        Assert.Equal("LOW", result.Incident.Priority);
        Assert.Equal(IncidentValues.New, result.Incident.Status);
        Assert.False(result.Decision.NotifyRequired);
        Assert.False(result.Notification.Required);

        var stored = await harness.Repository.GetByIdAsync(result.Incident.Id);
        Assert.NotNull(stored);
        Assert.Equal("Мерцает монитор", stored.Title);
        Assert.NotEmpty(stored.ClipsReasons);
    }

    [Fact]
    public async Task TeamServerOutage_IsCriticalAndNotifiedOnce()
    {
        await using var harness = await IncidentTestHarness.StartAsync();

        var result = await harness.CreateAsync(
            title: "Сервер Git недоступен",
            description: "Никто из команды не может подключиться к серверу",
            category: "Server",
            serviceName: "git-server",
            scope: "team",
            status: "unavailable");

        Assert.Equal("CRITICAL", result.Decision.Priority);
        Assert.True(result.Decision.NotifyRequired);
        Assert.True(result.Notification.Required);
        Assert.True(result.Notification.Sent);
        Assert.Single(harness.Telegram.Requests);
        using (var document = JsonDocument.Parse(harness.Telegram.Requests[0].Body))
        {
            var text = document.RootElement.GetProperty("text").GetString();
            Assert.Contains("Инцидент #", text, StringComparison.Ordinal);
            Assert.Contains("CRITICAL", text, StringComparison.Ordinal);
        }

        var again = await harness.Incidents.NotifyAsync(result.Incident.Id, CancellationToken.None);
        Assert.True(again.Sent);
        Assert.Contains("уже отправлено", again.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(harness.Telegram.Requests);
    }

    [Fact]
    public async Task DuplicateActiveIncident_IsNotInsertedTwice()
    {
        await using var harness = await IncidentTestHarness.StartAsync();

        var first = await harness.CreateAsync(title: "Не работает VPN", serviceName: "vpn");
        var second = await harness.CreateAsync(title: "Не работает VPN", serviceName: "vpn");

        Assert.False(first.Duplicate);
        Assert.True(second.Duplicate);
        Assert.Equal(first.Incident.Id, second.Incident.Id);
        Assert.Contains("уже зарегистрирован", second.Message, StringComparison.OrdinalIgnoreCase);

        var all = await harness.Incidents.ListAsync(null, null, null, null, true, 50, CancellationToken.None);
        Assert.Single(all);
    }

    [Fact]
    public async Task StatusTransitions_AreValidatedAndWrittenToHistory()
    {
        await using var harness = await IncidentTestHarness.StartAsync();
        var created = await harness.CreateAsync();

        var inProgress = await harness.Incidents.UpdateStatusAsync(
            created.Incident.Id,
            "IN_PROGRESS",
            "Взял в работу",
            "agent",
            CancellationToken.None);
        Assert.Equal("IN_PROGRESS", inProgress.Incident.Status);

        var resolved = await harness.Incidents.UpdateStatusAsync(
            created.Incident.Id,
            "RESOLVED",
            null,
            "agent",
            CancellationToken.None);
        Assert.Equal("RESOLVED", resolved.Incident.Status);

        var error = await Assert.ThrowsAsync<IntegrationException>(() =>
            harness.Incidents.UpdateStatusAsync(
                created.Incident.Id,
                "NEW",
                null,
                "agent",
                CancellationToken.None));
        Assert.Contains("Недопустимый переход", error.Message, StringComparison.Ordinal);

        var details = await harness.Incidents.GetAsync(created.Incident.Id, CancellationToken.None);
        Assert.Contains(details.History, entry => entry.Field == "Status" && entry.NewValue == "IN_PROGRESS");
        Assert.Contains(details.History, entry => entry.Field == "Status" && entry.NewValue == "RESOLVED");
    }

    [Fact]
    public async Task Notify_IsForbiddenForNonCriticalIncident()
    {
        await using var harness = await IncidentTestHarness.StartAsync();
        var created = await harness.CreateAsync();
        Assert.False(created.Decision.NotifyRequired);

        var error = await Assert.ThrowsAsync<IntegrationException>(() =>
            harness.Incidents.NotifyAsync(created.Incident.Id, CancellationToken.None));

        Assert.Contains("CLIPS", error.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Telegram.Requests);
    }

    [Fact]
    public async Task NotificationFailure_ReleasesClaimForRetry()
    {
        await using var harness = await IncidentTestHarness.StartAsync();

        var created = await harness.CreateAsync(
            title: "TEST_REJECT критический сбой",
            description: "Сервис недоступен всей команде",
            category: "Server",
            serviceName: "core-server",
            scope: "team",
            status: "unavailable");

        Assert.True(created.Notification.Required);
        Assert.False(created.Notification.Sent);
        Assert.NotNull(created.Notification.Error);

        var stored = await harness.Repository.GetByIdAsync(created.Incident.Id);
        Assert.NotNull(stored);
        Assert.Null(stored.NotificationSentAt);

        // The failed attempt must leave the claim free, so automation can retry.
        Assert.True(await harness.Repository.TryClaimNotificationAsync(created.Incident.Id));
        await harness.Repository.CancelNotificationClaimAsync(created.Incident.Id);
    }

    [Fact]
    public async Task Report_IsBuiltFromSqliteRows()
    {
        await using var harness = await IncidentTestHarness.StartAsync();
        var first = await harness.CreateAsync(title: "Проблема сети А", category: "Network", serviceName: "lan");
        await harness.CreateAsync(title: "Проблема сети Б", category: "Network", serviceName: "lan");

        await harness.Incidents.UpdateStatusAsync(
            first.Incident.Id,
            "CLOSED",
            "Закрыто",
            "agent",
            CancellationToken.None);

        var today = harness.Incidents.TodayLocal;
        var report = await harness.Incidents.BuildReportAsync(today, today, CancellationToken.None);

        Assert.Equal(2, report.Counts.NewCount);
        Assert.Equal(1, report.Counts.ClosedCount);
        Assert.Equal(1, report.Counts.OpenCount);
        Assert.Equal(2, report.ByCategory["Network"]);
        Assert.Contains(report.ByStatus, pair => pair.Key == "CLOSED" && pair.Value == 1);
    }

    [Fact]
    public async Task ClipsWorkerMissing_ProducesClearError()
    {
        await using var harness = await IncidentTestHarness.StartAsync(
            workerScript: Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.py"));

        var error = await Assert.ThrowsAsync<IntegrationException>(() => harness.CreateAsync());

        Assert.Contains("CLIPS", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SequentialRequests_AreIndependent()
    {
        await using var harness = await IncidentTestHarness.StartAsync();

        for (var index = 0; index < 6; index++)
        {
            var low = await harness.CreateAsync(
                title: $"Мелкая проблема {index}",
                description: "Один пользователь, незначительная проблема",
                category: "Hardware",
                serviceName: $"pc-{index}",
                scope: "single_user",
                status: "operational");
            Assert.Equal("LOW", low.Decision.Priority);
        }

        var critical = await harness.CreateAsync(
            title: "Критический сбой",
            description: "Сервис недоступен для всех",
            category: "Application",
            serviceName: "portal",
            scope: "whole_service",
            status: "unavailable");
        Assert.Equal("CRITICAL", critical.Decision.Priority);
    }
}

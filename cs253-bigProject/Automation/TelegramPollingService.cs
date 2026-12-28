using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Data;
using TelegramMailMcp.Integrations;

namespace TelegramMailMcp.Automation;

public sealed class TelegramPollingService(
    TelegramConfig config, TelegramService telegram, IncidentRepository repository,
    IHermesChat hermes, ILogger<TelegramPollingService> logger) : BackgroundService
{
    private readonly string _offsetKey = "telegram.offset." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(config.BotToken!)))[..16];
    private readonly HashSet<long> _users = TryParseUsers(config.AllowedUsers, out var users)
        ? users : throw new ConfigurationException("Некорректный TELEGRAM_ALLOWED_USERS.");

    public static bool TryParseUsers(string value, out HashSet<long> users)
    {
        users = [];
        foreach (var item in value.Split(',', StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(item, out var id) || id <= 0)
                return false;
            users.Add(id);
        }
        return users.Count > 0;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(stoppingToken);
            }
            catch (IntegrationException ex)
            {
                logger.LogWarning("Ошибка опроса Telegram. Проверьте сеть, токен и другие процессы getUpdates. {Reason}", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    public async Task PollOnceAsync(CancellationToken ct)
    {
        var saved = await repository.GetMetaAsync(_offsetKey, ct);
        long? offset = saved is null ? null : long.Parse(saved, CultureInfo.InvariantCulture);
        var timeout = Math.Clamp(config.TimeoutSeconds - 5, 0, 20);
        var batch = await telegram.GetUpdatesAsync(offset, 1, timeout, ct);
        if (batch.NextOffset is not long next)
        {
            if (timeout == 0)
                await Task.Delay(1000, ct);
            return;
        }

        foreach (var message in batch.Updates)
        {
            if (!message.CanReply || message.FromId is not long user)
                continue;

            // A private launch request never reaches Hermes or grants an operator role.
            if (message.ChatType == "private" && message.ChatId == user &&
                message.Text.Trim() is "/app" or "/start miniapp" or "/start")
            {
                await OpenMiniAppAsync(user, ct);
                continue;
            }

            if (!_users.Contains(user))
                continue;

            string answer;
            try
            {
                answer = await hermes.AnswerAsync(message.Text, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Hermes не ответил ({Error}).", ex.GetType().Name);
                answer = "Не удалось получить ответ от Hermes. Попробуйте ещё раз позже.";
            }
            await SendReplyAsync(message.ChatId, answer, ct);
        }

        // Also acknowledge updates without a text message, such as a channel post.
        await repository.SetMetaAsync(_offsetKey, next.ToString(CultureInfo.InvariantCulture), ct);
    }

    private async Task OpenMiniAppAsync(long user, CancellationToken ct)
    {
        Uri? url;
        try
        {
            url = config.CurrentMiniAppUrl();
        }
        catch (ConfigurationException)
        {
            url = null;
        }
        if (url is null)
        {
            await SendReplyAsync(user, "Приложение пока недоступно. Повторите /app через минуту.", ct);
            return;
        }

        try
        {
            await telegram.SendMiniAppAsync(user, url, ct);
        }
        catch (IntegrationException)
        {
            logger.LogWarning("Не удалось отправить кнопку мини-приложения.");
            await SendReplyAsync(user, "Не удалось загрузить кнопку. Повторите /app через минуту.", ct);
            return;
        }

        try
        {
            await telegram.ResetChatMenuAsync(user, ct);
        }
        catch (IntegrationException)
        {
            logger.LogWarning("Кнопка отправлена, но обновить меню чата не удалось.");
        }
    }

    private async Task SendReplyAsync(long chatId, string answer, CancellationToken ct)
    {
        while (answer.Length > 0)
        {
            var length = Math.Min(4096, answer.Length);
            if (length < answer.Length && char.IsHighSurrogate(answer[length - 1]))
                length--;
            var part = answer[..length];
            answer = answer[length..];
            if (string.IsNullOrWhiteSpace(part))
                continue;

            // Retry delivery without asking the agent to repeat actions on incidents.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await telegram.SendMessageAsync(chatId.ToString(CultureInfo.InvariantCulture),
                        part, null, false, true, ct);
                    break;
                }
                catch (IntegrationException)
                {
                    if (attempt == 3)
                    {
                        logger.LogError("Не удалось доставить ответ после трёх попыток.");
                        return;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
                }
            }
        }
    }
}

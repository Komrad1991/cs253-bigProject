using System.Globalization;
using System.Text;
using System.Text.Json;
using TelegramMailMcp.Configuration;

namespace TelegramMailMcp.Integrations;

/// <summary>Small typed wrapper over the Telegram Bot API methods used by the MCP tools.</summary>
public sealed class TelegramService
{
    private const int MaxMessageLength = 4096;
    private readonly TelegramConfig _config;
    private readonly HttpClient _http;

    public TelegramService(TelegramConfig config, HttpClient http)
    {
        _config = config;
        _http = http;
    }

    public async Task<TelegramBotInfo> GetMeAsync(CancellationToken cancellationToken)
    {
        var result = await CallAsync("getMe", new Dictionary<string, object?>(), cancellationToken);
        return new TelegramBotInfo(
            GetRequiredInt64(result, "id"),
            result.TryGetProperty("is_bot", out var isBot) && isBot.ValueKind == JsonValueKind.True,
            GetOptionalString(result, "first_name") ?? string.Empty,
            GetOptionalString(result, "last_name"),
            GetOptionalString(result, "username"));
    }

    public async Task<TelegramChatInfo> GetChatAsync(string chatId, CancellationToken cancellationToken)
    {
        var chatIdValue = RequireChatId(chatId);
        var result = await CallAsync(
            "getChat",
            new Dictionary<string, object?> { ["chat_id"] = chatIdValue },
            cancellationToken);

        return new TelegramChatInfo(
            GetRequiredInt64(result, "id"),
            GetOptionalString(result, "type") ?? "unknown",
            GetOptionalString(result, "title"),
            GetOptionalString(result, "username"),
            GetOptionalString(result, "first_name"),
            GetOptionalString(result, "last_name"));
    }

    public async Task<TelegramUpdatesResult> GetUpdatesAsync(
        long? offset,
        int limit,
        int pollTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        if (offset is < 0)
        {
            throw new IntegrationException("offset должен быть неотрицательным целым числом.");
        }

        if (limit is < 1 or > 100)
        {
            throw new IntegrationException("limit должен быть в диапазоне от 1 до 100.");
        }

        if (pollTimeoutSeconds is < 0 or > 20)
        {
            throw new IntegrationException("poll_timeout_seconds должен быть в диапазоне от 0 до 20.");
        }

        var parameters = new Dictionary<string, object?>
        {
            ["limit"] = limit,
            ["timeout"] = pollTimeoutSeconds,
            ["allowed_updates"] = new[] { "message", "edited_message", "channel_post", "edited_channel_post" },
        };
        if (offset.HasValue)
        {
            parameters["offset"] = offset.Value;
        }

        var result = await CallAsync("getUpdates", parameters, cancellationToken);
        if (result.ValueKind != JsonValueKind.Array)
        {
            throw new IntegrationException("Telegram API вернул неожиданный формат списка обновлений.");
        }

        var messages = new List<TelegramIncomingMessage>();
        long? maxUpdateId = null;
        foreach (var update in result.EnumerateArray())
        {
            var updateId = GetRequiredInt64(update, "update_id");
            if (maxUpdateId is null || updateId > maxUpdateId)
            {
                maxUpdateId = updateId;
            }

            foreach (var updateType in new[] { "message", "edited_message", "channel_post", "edited_channel_post" })
            {
                if (!update.TryGetProperty(updateType, out var message) || message.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                messages.Add(ParseIncomingMessage(updateId, updateType, message));
                break;
            }
        }

        // Advance past every received update, including ones this compact projection does not render.
        long? nextOffset = maxUpdateId is null ? null : maxUpdateId + 1;
        return new TelegramUpdatesResult(messages.Count, nextOffset, messages);
    }

    public async Task SendMiniAppAsync(long chatId, Uri url, CancellationToken ct)
    {
        var button = new { text = "Открыть заявки", web_app = new { url = url.AbsoluteUri } };
        await CallAsync("sendMessage", new Dictionary<string, object?>
        {
            ["chat_id"] = chatId.ToString(CultureInfo.InvariantCulture),
            ["text"] = "Откройте приложение кнопкой ниже. Если старая ссылка перестанет работать, отправьте /app.",
            ["reply_markup"] = new { inline_keyboard = new[] { new[] { button } } }
        }, ct);
    }

    public async Task ResetChatMenuAsync(long chatId, CancellationToken ct)
    {
        // A chat-specific URL would override the new default after the next reconnect.
        await CallAsync("setChatMenuButton", new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["menu_button"] = new { type = "default" }
        }, ct);
    }

    public async Task<TelegramSendResult> SendMessageAsync(
        string chatId,
        string text,
        string? parseMode,
        bool disableNotification,
        bool disableWebPagePreview,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var chatIdValue = RequireChatId(chatId);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new IntegrationException("Текст сообщения не должен быть пустым.");
        }

        if (text.Length > MaxMessageLength)
        {
            throw new IntegrationException($"Текст сообщения длиннее лимита Telegram ({MaxMessageLength} символов).");
        }

        var parameters = new Dictionary<string, object?>
        {
            ["chat_id"] = chatIdValue,
            ["text"] = text,
        };

        var normalizedMode = NormalizeParseMode(parseMode);
        if (normalizedMode is not null)
        {
            parameters["parse_mode"] = normalizedMode;
        }

        if (disableNotification)
        {
            parameters["disable_notification"] = true;
        }

        if (disableWebPagePreview)
        {
            parameters["link_preview_options"] = new Dictionary<string, object?> { ["is_disabled"] = true };
        }

        var result = await CallAsync("sendMessage", parameters, cancellationToken);
        var chat = result.TryGetProperty("chat", out var chatElement) && chatElement.ValueKind == JsonValueKind.Object
            ? GetRequiredInt64(chatElement, "id")
            : 0;
        DateTimeOffset? date = result.TryGetProperty("date", out var dateElement) &&
                               dateElement.TryGetInt64(out var unixSeconds)
            ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds)
            : null;

        return new TelegramSendResult(
            GetRequiredInt64(result, "message_id"),
            chat,
            date,
            GetOptionalString(result, "text"));
    }

    private static TelegramIncomingMessage ParseIncomingMessage(long updateId, string updateType, JsonElement message)
    {
        var messageId = GetRequiredInt64(message, "message_id");
        if (!message.TryGetProperty("chat", out var chat) || chat.ValueKind != JsonValueKind.Object)
        {
            throw new IntegrationException("Telegram API вернул сообщение без данных чата.");
        }

        var chatId = GetRequiredInt64(chat, "id");
        var chatType = GetOptionalString(chat, "type") ?? "unknown";
        var chatTitle = GetOptionalString(chat, "title");
        var unixSeconds = message.TryGetProperty("date", out var date) && date.TryGetInt64(out var seconds) ? seconds : 0;

        long? fromId = null;
        string? fromUsername = null;
        string? fromName = null;
        if (message.TryGetProperty("from", out var from) && from.ValueKind == JsonValueKind.Object)
        {
            if (from.TryGetProperty("id", out var id) && id.TryGetInt64(out var numericId))
            {
                fromId = numericId;
            }

            fromUsername = GetOptionalString(from, "username");
            fromName = string.Join(
                " ",
                new[] { GetOptionalString(from, "first_name"), GetOptionalString(from, "last_name") }
                    .Where(part => !string.IsNullOrWhiteSpace(part)));
            if (fromName.Length == 0)
            {
                fromName = null;
            }
        }

        var text = GetOptionalString(message, "text") ?? GetOptionalString(message, "caption");
        var canReply = updateType == "message" && !string.IsNullOrWhiteSpace(text)
            && from.ValueKind == JsonValueKind.Object
            && (!from.TryGetProperty("is_bot", out var bot) || bot.ValueKind == JsonValueKind.False);
        if (text is null)
        {
            text = message.TryGetProperty("photo", out _) ? "[photo]"
                : message.TryGetProperty("document", out _) ? "[document]"
                : message.TryGetProperty("sticker", out _) ? "[sticker]"
                : message.TryGetProperty("video", out _) ? "[video]"
                : message.TryGetProperty("voice", out _) ? "[voice]"
                : message.TryGetProperty("audio", out _) ? "[audio]"
                : "[message without text]";
        }

        return new TelegramIncomingMessage(
            updateId,
            updateType,
            messageId,
            chatId,
            chatType,
            chatTitle,
            fromId,
            fromUsername,
            fromName,
            DateTimeOffset.FromUnixTimeSeconds(unixSeconds),
            text) { CanReply = canReply };
    }

    private async Task<JsonElement> CallAsync(
        string method,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var token = _config.BotToken!;
        // Bot tokens contain ':' (for example "123456:ABC..."). A relative URI whose first
        // segment contains ':' is parsed as an absolute scheme, so append to the normalized
        // absolute base instead of using the two-argument Uri constructor.
        var requestUri = new Uri($"{_config.ApiBaseUrl.AbsoluteUri}bot{token}/{method}");
        var payload = JsonSerializer.Serialize(parameters);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_config.TimeoutSeconds));

        string responseBody;
        int statusCode;
        try
        {
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(requestUri, content, timeout.Token);
            statusCode = (int)response.StatusCode;
            responseBody = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IntegrationException($"Telegram API не ответил за {_config.TimeoutSeconds} с.");
        }
        catch (HttpRequestException)
        {
            throw new IntegrationException("Не удалось подключиться к Telegram API. Проверьте сеть и TELEGRAM_API_BASE_URL.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(responseBody);
        }
        catch (JsonException)
        {
            throw new IntegrationException($"Telegram API вернул ответ, который не удалось разобрать (HTTP {statusCode}).");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok))
            {
                throw new IntegrationException($"Telegram API вернул неожиданный ответ (HTTP {statusCode}).");
            }

            if (ok.ValueKind == JsonValueKind.True)
            {
                if (!root.TryGetProperty("result", out var result))
                {
                    throw new IntegrationException("В ответе Telegram API отсутствует поле result.");
                }

                return result.Clone();
            }

            var errorCode = root.TryGetProperty("error_code", out var code) && code.TryGetInt32(out var value)
                ? value
                : statusCode;
            var description = GetOptionalString(root, "description") ?? "описание не предоставлено";
            description = SanitizeText(description, token, 500);
            throw new IntegrationException($"Telegram API отклонил запрос {method} (код {errorCode}): {description}");
        }
    }

    private void EnsureConfigured()
    {
        if (!_config.IsConfigured)
        {
            throw new IntegrationException("Telegram не настроен: задайте TELEGRAM_BOT_TOKEN в окружении или .env-файле.");
        }
    }

    private static string RequireChatId(string chatId)
    {
        var value = chatId?.Trim() ?? string.Empty;
        if (value.Length == 0 || value.Length > 128 || value.Any(char.IsControl) || value.Any(char.IsWhiteSpace))
        {
            throw new IntegrationException("chat_id должен быть числовым идентификатором, @username канала или другим корректным идентификатором Telegram.");
        }

        return value;
    }

    private static string? NormalizeParseMode(string? parseMode)
    {
        if (string.IsNullOrWhiteSpace(parseMode))
        {
            return null;
        }

        return parseMode.Trim().ToLowerInvariant() switch
        {
            "html" => "HTML",
            "markdown" => "Markdown",
            "markdownv2" => "MarkdownV2",
            _ => throw new IntegrationException("parse_mode должен быть HTML, Markdown или MarkdownV2 (без учёта регистра)."),
        };
    }

    private static long GetRequiredInt64(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var property) && property.TryGetInt64(out var value))
        {
            return value;
        }

        throw new IntegrationException($"В ответе Telegram API отсутствует числовое поле {propertyName}.");
    }

    private static string? GetOptionalString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static string SanitizeText(string value, string secret, int maxLength)
    {
        var sanitized = value.Replace(secret, "[скрыто]", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ');
        sanitized = new string(sanitized.Where(symbol => !char.IsControl(symbol)).ToArray());
        return sanitized.Length <= maxLength ? sanitized : string.Concat(sanitized.AsSpan(0, maxLength), "…");
    }
}

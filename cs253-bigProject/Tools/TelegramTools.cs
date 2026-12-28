using System.ComponentModel;
using ModelContextProtocol.Server;
using TelegramMailMcp.Integrations;

namespace TelegramMailMcp.Tools;

[McpServerToolType]
public sealed class TelegramTools(TelegramService telegram, ToolRunner runner)
{
    [McpServerTool(
        Name = "telegram_get_me",
        Title = "Telegram: сведения о боте",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true)]
    [Description("Проверяет токен Telegram-бота и возвращает его id, имя и username через Bot API getMe. Сетевой запрос к Telegram.")]
    public Task<string> GetMe(CancellationToken cancellationToken)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await telegram.GetMeAsync(ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "telegram_get_chat",
        Title = "Telegram: сведения о чате",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true)]
    [Description("Возвращает тип, название и username Telegram-чата, канала или пользователя по chat_id (число или @username). Используйте для проверки получателя перед отправкой.")]
    public Task<string> GetChat(
        [Description("Идентификатор чата: числовой id (например, 123456789 или -1001234567890) либо @username публичного канала/группы.")]
        string chat_id,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await telegram.GetChatAsync(chat_id, ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "telegram_get_updates",
        Title = "Telegram: входящие обновления",
        ReadOnly = false,
        Idempotent = false,
        OpenWorld = true)]
    [Description("Получает последние входящие сообщения через getUpdates и возвращает компактный список с next_offset. Передайте next_offset в offset следующего вызова, чтобы подтвердить обработанные обновления. Без offset Telegram может повторно вернуть уже полученные обновления. Long polling ограничен poll_timeout_seconds <= 20.")]
    public Task<string> GetUpdates(
        [Description("Необязательный offset: подтвердить обновления с update_id меньше указанного. Обычно равно next_offset из предыдущего ответа.")]
        long? offset = null,
        [Description("Максимальное число обновлений за вызов, от 1 до 100. По умолчанию 20.")]
        int limit = 20,
        [Description("Тайм-аут long polling в секундах, от 0 до 20. 0 — вернуть доступные обновления сразу. По умолчанию 0.")]
        int poll_timeout_seconds = 0,
        CancellationToken cancellationToken = default)
    {
        if (Environment.GetEnvironmentVariable("IT_SUPPORT_ONESHOT") == "1")
            throw new ModelContextProtocol.McpException("Входящие сообщения уже получает основной процесс.");

        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await telegram.GetUpdatesAsync(offset, limit, poll_timeout_seconds, ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "telegram_send_message",
        Title = "Telegram: отправить сообщение",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = true)]
    [Description("Отправляет текстовое сообщение в Telegram-чат от имени настроенного бота (sendMessage). Это реальное внешнее действие: отправленное сообщение нельзя отозвать этим сервером. Текст до 4096 символов. При parse_mode HTML/MarkdownV2 разметка должна быть корректной.")]
    public Task<string> SendMessage(
        [Description("Чат получателя: числовой chat_id (например, 123456789) или @username публичного канала. Личные сообщения обычно требуют числовой id.")]
        string chat_id,
        [Description("Текст сообщения, от 1 до 4096 символов.")]
        string text,
        [Description("Необязательный режим разметки: HTML, Markdown или MarkdownV2. Оставьте пустым для обычного текста.")]
        string? parse_mode = null,
        [Description("Отправить без звукового уведомления. По умолчанию false.")]
        bool disable_notification = false,
        [Description("Отключить предпросмотр ссылок. По умолчанию false.")]
        bool disable_web_page_preview = false,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await telegram.SendMessageAsync(
                chat_id,
                text,
                parse_mode,
                disable_notification,
                disable_web_page_preview,
                ct)),
            cancellationToken);
    }
}

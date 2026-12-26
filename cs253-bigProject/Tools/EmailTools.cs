using System.ComponentModel;
using ModelContextProtocol.Server;
using TelegramMailMcp.Integrations;

namespace TelegramMailMcp.Tools;

[McpServerToolType]
public sealed class EmailTools(EmailService email, ToolRunner runner)
{
    [McpServerTool(
        Name = "email_list_folders",
        Title = "Почта: список папок",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true)]
    [Description("Подключается к почтовому ящику по IMAP только для чтения и возвращает список папок (например, INBOX, Sent) с их атрибутами. Используйте имена папок в email_list_messages и email_read_message.")]
    public Task<string> ListFolders(CancellationToken cancellationToken)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await email.ListFoldersAsync(ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "email_list_messages",
        Title = "Почта: список писем",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true)]
    [Description("Возвращает заголовки последних писем из IMAP-папки (по умолчанию INBOX), сначала самые новые: UID, отправитель, тема, дата, флаги прочтения и важности, размер. UID нужен для email_read_message. Тела писем здесь не загружаются.")]
    public Task<string> ListMessages(
        [Description("Необязательное имя IMAP-папки, например INBOX или Sent. По умолчанию INBOX.")]
        string folder = "INBOX",
        [Description("Сколько последних писем вернуть, от 1 до 100. По умолчанию 10.")]
        int limit = 10,
        [Description("true — только непрочитанные письма; false — все письма. По умолчанию false.")]
        bool unread_only = false,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await email.ListMessagesAsync(folder, limit, unread_only, ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "email_read_message",
        Title = "Почта: прочитать письмо",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = true)]
    [Description("Читает письмо из IMAP-папки по UID, полученному от email_list_messages. Возвращает отправителя, получателей, тему, дату, текст (plain; HTML преобразуется в текст), список вложений без их содержимого. Письмо не помечается прочитанным. Длинный текст обрезается до max_body_chars.")]
    public Task<string> ReadMessage(
        [Description("UID письма из результата email_list_messages. UID уникален в пределах папки и IMAP-сессии.")]
        long uid,
        [Description("Имя IMAP-папки. По умолчанию INBOX.")]
        string folder = "INBOX",
        [Description("Максимальная длина возвращаемого текста письма, от 1 до 20000 символов. По умолчанию 4000.")]
        int max_body_chars = 4000,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await email.ReadMessageAsync(folder, uid, max_body_chars, ct)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "email_send",
        Title = "Почта: отправить письмо",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = true)]
    [Description("Отправляет электронное письмо через SMTP от настроенного ящика. Это реальное внешнее действие: отменить отправку нельзя. Поддерживает To/Cc/Bcc, UTF-8, тему и текст plain или HTML (is_html=true). Вложения не поддерживаются. Перед вызовом убедитесь, что получатели, тема и текст согласованы с пользователем.")]
    public Task<string> Send(
        [Description("Получатели To: массив адресов электронной почты, минимум один.")]
        string[] to,
        [Description("Тема письма, одна строка до 500 символов.")]
        string subject,
        [Description("Текст письма (UTF-8), до 200000 символов.")]
        string body,
        [Description("Необязательные получатели копии Cc: массив адресов.")]
        string[]? cc = null,
        [Description("Необязательные скрытые получатели Bcc: массив адресов.")]
        string[]? bcc = null,
        [Description("true — тело является HTML; false (по умолчанию) — обычный текст.")]
        bool is_html = false,
        CancellationToken cancellationToken = default)
    {
        return runner.RunAsync(
            async ct => JsonOutput.Serialize(await email.SendEmailAsync(to, subject, body, cc, bcc, is_html, ct)),
            cancellationToken);
    }
}

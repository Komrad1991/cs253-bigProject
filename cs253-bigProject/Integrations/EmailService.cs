using System.Net.Sockets;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using TelegramMailMcp.Configuration;

namespace TelegramMailMcp.Integrations;

/// <summary>IMAP (read-only) and SMTP integration built on MailKit/MimeKit.</summary>
public sealed class EmailService(MailConfig config)
{
    private const int MaxBodyCharacters = 20_000;
    private const int MaxInputBodyCharacters = 200_000;
    private const int MaxRecipients = 50;

    public async Task<EmailFoldersResult> ListFoldersAsync(CancellationToken cancellationToken)
    {
        EnsureImapConfigured();
        var folders = await WithImapAsync(async (client, ct) =>
        {
            var namespaces = client.PersonalNamespaces;
            var root = namespaces.Count > 0 ? namespaces[0] : throw new IntegrationException("IMAP-сервер не сообщил личное пространство имён.");
            var list = await client.GetFoldersAsync(root, cancellationToken: ct);
            return list
                .OrderBy(folder => folder.FullName, StringComparer.OrdinalIgnoreCase)
                .Select(folder => new EmailFolderInfo(folder.FullName, DescribeFolder(folder)))
                .ToList();
        }, cancellationToken);

        return new EmailFoldersResult(folders);
    }

    public async Task<EmailListResult> ListMessagesAsync(
        string folderName,
        int limit,
        bool unreadOnly,
        CancellationToken cancellationToken)
    {
        EnsureImapConfigured();
        var normalizedFolder = RequireFolderName(folderName);
        if (limit is < 1 or > 100)
        {
            throw new IntegrationException("limit должен быть в диапазоне от 1 до 100.");
        }

        return await WithImapAsync(async (client, ct) =>
        {
            var folder = await OpenFolderAsync(client, normalizedFolder, ct);
            var query = unreadOnly ? SearchQuery.NotSeen : SearchQuery.All;
            var matched = await folder.SearchAsync(query, ct);
            var selected = matched.OrderByDescending(uid => uid.Id).Take(limit).ToList();
            if (selected.Count == 0)
            {
                return new EmailListResult(folder.FullName, matched.Count, 0, []);
            }

            var summaries = await folder.FetchAsync(
                selected,
                MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags |
                MessageSummaryItems.InternalDate | MessageSummaryItems.Size,
                ct);

            var messages = summaries
                .OrderByDescending(summary => summary.UniqueId.Id)
                .Select(summary => new EmailSummary(
                    summary.UniqueId.Id,
                    summary.Envelope?.From?.ToString(),
                    summary.Envelope?.Subject,
                    summary.Envelope?.Date ?? summary.InternalDate,
                    summary.Flags?.HasFlag(MessageFlags.Seen) == true,
                    summary.Flags?.HasFlag(MessageFlags.Flagged) == true,
                    summary.Size is { } size && size != uint.MaxValue ? size : null))
                .ToList();

            return new EmailListResult(folder.FullName, matched.Count, messages.Count, messages);
        }, cancellationToken);
    }

    public async Task<EmailContent> ReadMessageAsync(
        string folderName,
        long uid,
        int maxBodyChars,
        CancellationToken cancellationToken)
    {
        EnsureImapConfigured();
        var normalizedFolder = RequireFolderName(folderName);
        if (uid is < 1 or > uint.MaxValue)
        {
            throw new IntegrationException("uid должен быть целым числом от 1 до 4294967295; получите его через email_list_messages.");
        }

        if (maxBodyChars is < 1 or > MaxBodyCharacters)
        {
            throw new IntegrationException($"max_body_chars должен быть в диапазоне от 1 до {MaxBodyCharacters}.");
        }

        return await WithImapAsync(async (client, ct) =>
        {
            var folder = await OpenFolderAsync(client, normalizedFolder, ct);
            MimeMessage message;
            try
            {
                // GetMessageAsync fetches the message with BODY.PEEK[], so the \Seen flag is not changed.
                message = await folder.GetMessageAsync(new UniqueId((uint)uid), ct);
            }
            catch (MessageNotFoundException)
            {
                throw new IntegrationException($"Письмо с UID {uid} не найдено в папке «{folder.FullName}».");
            }

            string body;
            string format;
            if (message.TextBody is not null)
            {
                body = message.TextBody;
                format = "text/plain";
            }
            else if (message.HtmlBody is not null)
            {
                body = HtmlText.FromHtml(message.HtmlBody);
                format = "text/html (извлечённый текст)";
            }
            else
            {
                body = string.Empty;
                format = "text/plain";
            }

            body = body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var truncated = body.Length > maxBodyChars;
            if (truncated)
            {
                body = TruncateWithoutSplittingSurrogate(body, maxBodyChars) + "\n… [текст обрезан]";
            }

            var attachments = new List<EmailAttachmentInfo>();
            foreach (var attachment in message.Attachments)
            {
                if (attachment is MimePart part)
                {
                    var fileName = part.FileName ?? part.ContentDisposition?.FileName ?? part.ContentType.Name ?? "attachment";
                    attachments.Add(new EmailAttachmentInfo(fileName, part.ContentType.MimeType));
                }
            }

            return new EmailContent(
                folder.FullName,
                (uint)uid,
                message.From?.ToString(),
                AddressStrings(message.To),
                AddressStrings(message.Cc),
                message.Subject,
                message.Date,
                message.MessageId,
                body,
                format,
                truncated,
                attachments);
        }, cancellationToken);
    }

    public async Task<EmailSendResult> SendEmailAsync(
        string[] to,
        string subject,
        string body,
        string[]? cc,
        string[]? bcc,
        bool isHtml,
        CancellationToken cancellationToken)
    {
        EnsureSmtpConfigured();

        var toAddresses = ParseAddresses(to, "to", required: true);
        var ccAddresses = ParseAddresses(cc, "cc", required: false);
        var bccAddresses = ParseAddresses(bcc, "bcc", required: false);
        var totalRecipients = toAddresses.Count + ccAddresses.Count + bccAddresses.Count;
        if (totalRecipients == 0)
        {
            throw new IntegrationException("Укажите хотя бы одного получателя в to.");
        }

        if (totalRecipients > MaxRecipients)
        {
            throw new IntegrationException($"Слишком много получателей: максимум {MaxRecipients}.");
        }

        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new IntegrationException("Тема письма не должна быть пустой.");
        }

        if (subject.Length > 500 || subject.Contains('\r') || subject.Contains('\n'))
        {
            throw new IntegrationException("Тема письма должна быть одной строкой длиной до 500 символов.");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new IntegrationException("Текст письма не должен быть пустым.");
        }

        if (body.Length > MaxInputBodyCharacters)
        {
            throw new IntegrationException($"Текст письма слишком большой: максимум {MaxInputBodyCharacters} символов.");
        }

        var message = new MimeMessage
        {
            Subject = subject.Trim(),
        };
        message.From.Add(config.From!);
        message.To.AddRange(toAddresses);
        message.Cc.AddRange(ccAddresses);
        message.Bcc.AddRange(bccAddresses);
        message.Body = new TextPart(isHtml ? "html" : "plain") { Text = body };

        using var smtp = new SmtpClient { Timeout = config.TimeoutSeconds * 1000 };
        try
        {
            await smtp.ConnectAsync(config.SmtpHost, config.SmtpPort, config.SmtpSecurity, cancellationToken);
            await smtp.AuthenticateAsync(config.Username, config.Password, cancellationToken);
            await smtp.SendAsync(message, cancellationToken);
            await TryDisconnectSmtpAsync(smtp);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is AuthenticationException or SaslException)
        {
            throw new IntegrationException("SMTP-сервер отклонил логин или пароль. Проверьте MAIL_USERNAME, MAIL_PASSWORD и разрешение SMTP-доступа.");
        }
        catch (SslHandshakeException)
        {
            throw new IntegrationException("Не удалось установить защищённое TLS-соединение с SMTP-сервером. Проверьте SMTP_PORT и SMTP_SECURITY.");
        }
        catch (SmtpCommandException ex)
        {
            throw new IntegrationException($"SMTP-сервер отклонил операцию (код {(int)ex.StatusCode}): {SanitizeServerMessage(ex.Message)}");
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            throw new IntegrationException($"SMTP-сервер не ответил за {config.TimeoutSeconds} с.");
        }
        catch (Exception ex) when (ex is ServiceNotConnectedException or IOException or SocketException or SmtpProtocolException)
        {
            throw new IntegrationException("Не удалось подключиться к SMTP-серверу или завершить обмен с ним. Проверьте SMTP_HOST, SMTP_PORT, SMTP_SECURITY и сеть.");
        }
        catch (NotSupportedException)
        {
            throw new IntegrationException("SMTP-сервер не поддерживает доступный способ аутентификации.");
        }

        return new EmailSendResult(
            toAddresses.Select(address => address.Address).ToList(),
            ccAddresses.Select(address => address.Address).ToList(),
            bccAddresses.Select(address => address.Address).ToList(),
            message.Subject,
            message.MessageId,
            "sent");
    }

    private async Task<T> WithImapAsync<T>(Func<ImapClient, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var imap = new ImapClient { Timeout = config.TimeoutSeconds * 1000 };
        try
        {
            await imap.ConnectAsync(config.ImapHost, config.ImapPort, config.ImapSecurity, cancellationToken);
            await imap.AuthenticateAsync(config.Username, config.Password, cancellationToken);
            var result = await action(imap, cancellationToken);
            await TryDisconnectImapAsync(imap);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IntegrationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is AuthenticationException or SaslException)
        {
            throw new IntegrationException("IMAP-сервер отклонил логин или пароль. Проверьте MAIL_USERNAME, MAIL_PASSWORD и разрешение IMAP-доступа.");
        }
        catch (SslHandshakeException)
        {
            throw new IntegrationException("Не удалось установить защищённое TLS-соединение с IMAP-сервером. Проверьте IMAP_PORT и IMAP_SECURITY.");
        }
        catch (FolderNotFoundException)
        {
            throw new IntegrationException("Указанная папка не найдена на IMAP-сервере.");
        }
        catch (ImapCommandException ex)
        {
            throw new IntegrationException($"IMAP-сервер отклонил команду: {SanitizeServerMessage(ex.Message)}");
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            throw new IntegrationException($"IMAP-сервер не ответил за {config.TimeoutSeconds} с.");
        }
        catch (Exception ex) when (ex is ServiceNotConnectedException or IOException or SocketException or ImapProtocolException)
        {
            throw new IntegrationException("Не удалось подключиться к IMAP-серверу или завершить обмен с ним. Проверьте IMAP_HOST, IMAP_PORT, IMAP_SECURITY и сеть.");
        }
        catch (NotSupportedException)
        {
            throw new IntegrationException("IMAP-сервер не поддерживает доступный способ аутентификации.");
        }
    }

    private static async Task<IMailFolder> OpenFolderAsync(ImapClient client, string folderName, CancellationToken cancellationToken)
    {
        IMailFolder folder;
        try
        {
            folder = folderName.Equals("INBOX", StringComparison.OrdinalIgnoreCase)
                ? client.Inbox
                : await client.GetFolderAsync(folderName, cancellationToken);
            await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
            return folder;
        }
        catch (FolderNotFoundException)
        {
            throw new IntegrationException($"Папка «{folderName}» не найдена.");
        }
    }

    private static List<MailboxAddress> ParseAddresses(string[]? values, string fieldName, bool required)
    {
        var result = new List<MailboxAddress>();
        if (values is null || values.Length == 0)
        {
            if (required)
            {
                throw new IntegrationException("Поле to должно содержать хотя бы один адрес электронной почты.");
            }

            return result;
        }

        foreach (var raw in values)
        {
            var value = raw?.Trim() ?? string.Empty;
            if (value.Length == 0 || value.Any(symbol => symbol is '\r' or '\n' or '\0'))
            {
                throw new IntegrationException($"Поле {fieldName} содержит пустой или недопустимый адрес.");
            }

            try
            {
                result.Add(MailboxAddress.Parse(value));
            }
            catch (ParseException)
            {
                throw new IntegrationException($"Поле {fieldName} содержит некорректный адрес электронной почты.");
            }
        }

        return result;
    }

    private static IReadOnlyList<string> AddressStrings(InternetAddressList? list)
    {
        return list is null ? [] : list.Select(address => address.ToString()).ToList();
    }

    private static List<string> DescribeFolder(IMailFolder folder)
    {
        var flags = new List<string>();
        foreach (var attribute in Enum.GetValues<FolderAttributes>())
        {
            if (attribute != FolderAttributes.None && folder.Attributes.HasFlag(attribute))
            {
                flags.Add(attribute.ToString());
            }
        }

        return flags;
    }

    private static string RequireFolderName(string? folderName)
    {
        var name = string.IsNullOrWhiteSpace(folderName) ? "INBOX" : folderName.Trim();
        if (name.Length > 256 || name.Any(symbol => char.IsControl(symbol)))
        {
            throw new IntegrationException("Имя папки содержит недопустимые символы или слишком длинное.");
        }

        return name;
    }

    private static string TruncateWithoutSplittingSurrogate(string value, int length)
    {
        if (length > 0 && length < value.Length && char.IsHighSurrogate(value[length - 1]) && char.IsLowSurrogate(value[length]))
        {
            length--;
        }

        return value[..length];
    }

    private static string SanitizeServerMessage(string message)
    {
        var builder = new StringBuilder(Math.Min(message.Length, 500));
        foreach (var symbol in message)
        {
            if (builder.Length >= 500)
            {
                builder.Append('…');
                break;
            }

            builder.Append(char.IsControl(symbol) ? ' ' : symbol);
        }

        return builder.ToString().Trim();
    }

    private static async Task TryDisconnectSmtpAsync(SmtpClient smtp)
    {
        if (!smtp.IsConnected)
        {
            return;
        }

        try
        {
            await smtp.DisconnectAsync(quit: true, CancellationToken.None);
        }
        catch (Exception)
        {
            // The message has already been accepted. A failed QUIT must not turn a successful send into an error.
        }
    }

    private static async Task TryDisconnectImapAsync(ImapClient imap)
    {
        if (!imap.IsConnected)
        {
            return;
        }

        try
        {
            await imap.DisconnectAsync(quit: true, CancellationToken.None);
        }
        catch (Exception)
        {
            // Read operations have already completed; cleaning up the socket is best effort.
        }
    }

    private void EnsureSmtpConfigured()
    {
        if (!config.SmtpConfigured)
        {
            throw new IntegrationException("SMTP не настроен: задайте SMTP_HOST, MAIL_USERNAME, MAIL_PASSWORD и MAIL_FROM (или корректный MAIL_USERNAME как адрес).");
        }
    }

    private void EnsureImapConfigured()
    {
        if (!config.ImapConfigured)
        {
            throw new IntegrationException("IMAP не настроен: задайте IMAP_HOST, MAIL_USERNAME и MAIL_PASSWORD.");
        }
    }
}

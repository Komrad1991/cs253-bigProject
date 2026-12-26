using System.Text;
using MailKit;
using MimeKit;
using MimeKit.Utils;

namespace TelegramMailMcp.Tests;

internal static class TestMailFixture
{
    public const string Robot = "robot@example.test";

    public static async Task<List<FakeImapMailbox>> CreateMailboxesAsync()
    {
        var inbox = new List<FakeImapMessage>
        {
            await CreateAsync(
                uid: 101,
                from: "Алиса <alice@example.test>",
                subject: "Привет из теста",
                date: new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(3)),
                flags: MessageFlags.None,
                textBody: "Здравствуйте!\nЭто первое тестовое письмо.\nБудьте здоровы."),
            await CreateAsync(
                uid: 102,
                from: "Бот отчётов <bot@example.test>",
                subject: "Отчёт за декабрь",
                date: new DateTimeOffset(2026, 12, 21, 11, 30, 0, TimeSpan.FromHours(3)),
                flags: MessageFlags.Seen | MessageFlags.Flagged,
                htmlBody: "<html><head><style>p{color:red}</style></head><body><h1>Итоги декабря</h1><p>Продажи &laquo;выросли&raquo;.</p><script>alert('x')</script><p>Спасибо &amp; до встречи!</p></body></html>"),
            await CreateAsync(
                uid: 103,
                from: "Дарья <daria@example.test>",
                subject: "Длинное письмо с вложением",
                date: new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.FromHours(3)),
                flags: MessageFlags.None,
                textBody: "Начало письма. " + string.Concat(Enumerable.Repeat("Длинный текст для проверки обрезки. ", 12)),
                attachmentName: "report.txt",
                attachmentContent: "вложение"),
        };

        var sent = new List<FakeImapMessage>
        {
            await CreateAsync(
                uid: 7,
                from: "Робот <robot@example.test>",
                subject: "Отправленное письмо",
                date: new DateTimeOffset(2026, 12, 19, 15, 45, 0, TimeSpan.FromHours(3)),
                flags: MessageFlags.Seen,
                textBody: "Это письмо лежит в папке Sent."),
        };

        return
        [
            new FakeImapMailbox("INBOX", inbox),
            new FakeImapMailbox("Sent", sent),
            new FakeImapMailbox("Archive", []),
        ];
    }

    private static async Task<FakeImapMessage> CreateAsync(
        uint uid,
        string from,
        string subject,
        DateTimeOffset date,
        MessageFlags flags,
        string? textBody = null,
        string? htmlBody = null,
        string? attachmentName = null,
        string? attachmentContent = null)
    {
        var message = new MimeMessage
        {
            Date = date,
            Subject = subject,
            MessageId = MimeUtils.GenerateMessageId("example.test"),
        };
        message.From.Add(MailboxAddress.Parse(from));
        message.To.Add(MailboxAddress.Parse($"Получатель <{Robot}>"));

        if (attachmentName is not null)
        {
            var builder = new BodyBuilder { TextBody = textBody };
            await builder.Attachments.AddAsync(attachmentName, new MemoryStream(Encoding.UTF8.GetBytes(attachmentContent ?? string.Empty))).ConfigureAwait(false);
            message.Body = builder.ToMessageBody();
        }
        else if (htmlBody is not null)
        {
            message.Body = new TextPart("html") { Text = htmlBody };
        }
        else
        {
            message.Body = new TextPart("plain") { Text = textBody ?? string.Empty };
        }

        using var stream = new MemoryStream();
        await message.WriteToAsync(stream);
        return new FakeImapMessage(uid, message, flags, date, stream.ToArray());
    }
}

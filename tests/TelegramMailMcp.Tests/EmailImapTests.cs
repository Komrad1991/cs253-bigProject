using MailKit.Security;
using MimeKit;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Integrations;

namespace TelegramMailMcp.Tests;

public sealed class EmailImapTests
{
    private static MailConfig Config(FakeImapServer fake, string? password = null) =>
        new(
            fake.Username,
            password ?? fake.Password,
            new MailboxAddress("Робот", TestMailFixture.Robot),
            string.Empty,
            465,
            SecureSocketOptions.SslOnConnect,
            "127.0.0.1",
            fake.Port,
            SecureSocketOptions.None,
            5);

    [Fact]
    public async Task ListFolders_ReturnsMailboxesFromImap()
    {
        await using var fake = new FakeImapServer(await TestMailFixture.CreateMailboxesAsync());
        var service = new EmailService(Config(fake));

        var result = await service.ListFoldersAsync(CancellationToken.None);

        Assert.Equal(["Archive", "INBOX", "Sent"], result.Folders.Select(folder => folder.Name).ToArray());
        Assert.All(result.Folders, folder => Assert.Contains("HasNoChildren", folder.Attributes));
        Assert.Contains(fake.Commands, command => command.Contains("AUTHENTICATE PLAIN", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(fake.Commands, command => command.Contains("EXAMINE", StringComparison.OrdinalIgnoreCase) == false && command.Contains("LIST", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ListMessages_ReturnsNewestFirstWithHeadersAndFlags()
    {
        await using var fake = new FakeImapServer(await TestMailFixture.CreateMailboxesAsync());
        var service = new EmailService(Config(fake));

        var result = await service.ListMessagesAsync("INBOX", 10, unreadOnly: false, CancellationToken.None);
        Assert.Equal("INBOX", result.Folder);
        Assert.Equal(3, result.TotalMatched);
        Assert.Equal(3, result.Returned);
        Assert.Equal([103u, 102u, 101u], result.Messages.Select(message => message.Uid).ToArray());
        Assert.Contains("daria@example.test", result.Messages[0].From, StringComparison.Ordinal);
        Assert.Equal("Длинное письмо с вложением", result.Messages[0].Subject);
        Assert.False(result.Messages[0].IsSeen);
        Assert.True(result.Messages[0].SizeBytes > 0);
        Assert.True(result.Messages[1].IsSeen);
        Assert.True(result.Messages[1].IsFlagged);
        Assert.Equal("Отчёт за декабрь", result.Messages[1].Subject);
        Assert.Equal(
            new DateTimeOffset(2026, 12, 21, 11, 30, 0, TimeSpan.FromHours(3)),
            result.Messages[1].Date!.Value.ToUniversalTime().ToOffset(TimeSpan.FromHours(3)));
        Assert.False(result.Messages[2].IsFlagged);
        Assert.Contains("alice@example.test", result.Messages[2].From, StringComparison.Ordinal);
        Assert.DoesNotContain(fake.Commands, command => command.Contains("STORE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ListMessages_FiltersUnreadAndAppliesLimitAfterSorting()
    {
        await using var fake = new FakeImapServer(await TestMailFixture.CreateMailboxesAsync());
        var service = new EmailService(Config(fake));

        var unread = await service.ListMessagesAsync("INBOX", 10, unreadOnly: true, CancellationToken.None);
        var limited = await service.ListMessagesAsync("INBOX", 1, unreadOnly: true, CancellationToken.None);
        var empty = await service.ListMessagesAsync("Archive", 10, unreadOnly: false, CancellationToken.None);

        Assert.Equal(2, unread.TotalMatched);
        Assert.Equal([103u, 101u], unread.Messages.Select(message => message.Uid).ToArray());
        Assert.Equal(2, limited.TotalMatched);
        Assert.Equal(1, limited.Returned);
        Assert.Equal(103u, Assert.Single(limited.Messages).Uid);
        Assert.Equal("Archive", empty.Folder);
        Assert.Equal(0, empty.TotalMatched);
        Assert.Empty(empty.Messages);
        Assert.Contains(fake.Commands, command => command.Contains("SEARCH UNSEEN", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReadMessage_ReturnsPlainTextWithoutSettingSeenFlag()
    {
        await using var fake = new FakeImapServer(await TestMailFixture.CreateMailboxesAsync());
        var service = new EmailService(Config(fake));

        var message = await service.ReadMessageAsync("INBOX", 101, 4000, CancellationToken.None);

        Assert.Equal(101u, message.Uid);
        Assert.Equal("INBOX", message.Folder);
        Assert.Contains("alice@example.test", message.From, StringComparison.Ordinal);
        Assert.Equal("Привет из теста", message.Subject);
        Assert.Equal("text/plain", message.BodyFormat);
        Assert.Equal("Здравствуйте!\nЭто первое тестовое письмо.\nБудьте здоровы.", message.Body.TrimEnd('\n'));
        Assert.False(message.BodyTruncated);
        Assert.Empty(message.Attachments);
        Assert.Contains(message.To, recipient => recipient.Contains(TestMailFixture.Robot, StringComparison.Ordinal));
        Assert.Contains(fake.Commands, command => command.Contains("BODY.PEEK[]", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(fake.Commands, command => command.Contains("STORE", StringComparison.OrdinalIgnoreCase));

        var stillUnread = await service.ListMessagesAsync("INBOX", 10, unreadOnly: true, CancellationToken.None);
        Assert.Contains(stillUnread.Messages, item => item.Uid == 101);
    }

    [Fact]
    public async Task ReadMessage_ConvertsHtmlToReadableText()
    {
        await using var fake = new FakeImapServer(await TestMailFixture.CreateMailboxesAsync());
        var service = new EmailService(Config(fake));

        var message = await service.ReadMessageAsync("INBOX", 102, 4000, CancellationToken.None);

        Assert.Contains("html", message.BodyFormat, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Итоги декабря", message.Body);
        Assert.Contains("Продажи «выросли».", message.Body);
        Assert.Contains("Спасибо & до встречи!", message.Body);
        Assert.DoesNotContain("<h1>", message.Body);
        Assert.DoesNotContain("alert", message.Body);
        Assert.DoesNotContain("color:red", message.Body);
        Assert.False(message.BodyTruncated);
    }

    [Fact]
    public async Task ReadMessage_ReportsAttachmentsAndTruncatesBodySafely()
    {
        await using var fake = new FakeImapServer(await TestMailFixture.CreateMailboxesAsync());
        var service = new EmailService(Config(fake));

        var truncated = await service.ReadMessageAsync("INBOX", 103, 20, CancellationToken.None);
        var full = await service.ReadMessageAsync("INBOX", 103, 19_000, CancellationToken.None);

        Assert.True(truncated.BodyTruncated);
        Assert.StartsWith("Начало письма. Длинн", truncated.Body);
        Assert.EndsWith("[текст обрезан]", truncated.Body);
        Assert.Equal("text/plain", truncated.BodyFormat);
        var attachment = Assert.Single(truncated.Attachments);
        Assert.Equal("report.txt", attachment.FileName);
        Assert.Equal("text/plain", attachment.ContentType);
        Assert.False(full.BodyTruncated);
        Assert.Contains("Длинный текст для проверки обрезки.", full.Body);
        Assert.DoesNotContain("вложение", full.Body);
        Assert.Single(full.Attachments);
    }

    [Fact]
    public async Task ReadMessage_MissingUidAndFolderReturnSafeErrors()
    {
        await using var fake = new FakeImapServer(await TestMailFixture.CreateMailboxesAsync());
        var service = new EmailService(Config(fake));

        var missingUid = await Assert.ThrowsAsync<IntegrationException>(
            () => service.ReadMessageAsync("INBOX", 999, 4000, CancellationToken.None));
        var missingFolder = await Assert.ThrowsAsync<IntegrationException>(
            () => service.ReadMessageAsync("NoSuchFolder", 101, 4000, CancellationToken.None));

        Assert.Contains("UID 999", missingUid.Message, StringComparison.Ordinal);
        Assert.Contains("NoSuchFolder", missingFolder.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidImapPassword_IsRejectedWithoutLeakingIt()
    {
        await using var fake = new FakeImapServer(await TestMailFixture.CreateMailboxesAsync());
        const string wrongPassword = "WRONG_IMAP_SECRET_321";
        var service = new EmailService(Config(fake, wrongPassword));

        var error = await Assert.ThrowsAsync<IntegrationException>(() => service.ListFoldersAsync(CancellationToken.None));

        Assert.Contains("IMAP-сервер отклонил логин или пароль", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(wrongPassword, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidArguments_AreRejectedBeforeNetwork()
    {
        await using var fake = new FakeImapServer(await TestMailFixture.CreateMailboxesAsync());
        var service = new EmailService(Config(fake));

        await Assert.ThrowsAsync<IntegrationException>(() => service.ListMessagesAsync("INBOX", 0, false, CancellationToken.None));
        await Assert.ThrowsAsync<IntegrationException>(() => service.ReadMessageAsync("INBOX", 0, 100, CancellationToken.None));
        await Assert.ThrowsAsync<IntegrationException>(() => service.ReadMessageAsync("INBOX\r\nLOGOUT", 101, 100, CancellationToken.None));
        await Assert.ThrowsAsync<IntegrationException>(() => service.ReadMessageAsync("INBOX", 101, 20_001, CancellationToken.None));

        Assert.Empty(fake.Commands);
    }
}

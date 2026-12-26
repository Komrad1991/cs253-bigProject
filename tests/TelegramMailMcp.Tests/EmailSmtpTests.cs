using MailKit.Security;
using MimeKit;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Integrations;

namespace TelegramMailMcp.Tests;

public sealed class EmailSmtpTests
{
    private static MailConfig Config(FakeSmtpServer fake, string? password = null, int timeoutSeconds = 5) =>
        new(
            fake.Username,
            password ?? fake.Password,
            new MailboxAddress("Робот", "robot@example.test"),
            "127.0.0.1",
            fake.Port,
            SecureSocketOptions.None,
            string.Empty,
            993,
            SecureSocketOptions.None,
            timeoutSeconds);

    [Fact]
    public async Task SendEmail_AuthenticatesAndDeliversUtf8MessageToAllEnvelopeRecipients()
    {
        await using var fake = new FakeSmtpServer();
        var service = new EmailService(Config(fake));

        var result = await service.SendEmailAsync(
            ["alice@example.test", "Боб <bob@example.test>"],
            "Отчёт за декабрь",
            "Здравствуйте!\nЭто тестовое письмо с кириллицей.",
            ["carol@example.test"],
            ["hidden@example.test"],
            isHtml: false,
            CancellationToken.None);

        Assert.Equal("sent", result.Status);
        Assert.Equal(["alice@example.test", "bob@example.test"], result.To);
        Assert.Equal(["carol@example.test"], result.Cc);
        Assert.Equal(["hidden@example.test"], result.Bcc);
        Assert.Equal("Отчёт за декабрь", result.Subject);
        Assert.Equal(1, fake.AuthenticatedSessions);
        var captured = Assert.Single(fake.Messages);
        Assert.Equal("robot@example.test", captured.MailFrom);
        Assert.Equal(
            ["alice@example.test", "bob@example.test", "carol@example.test", "hidden@example.test"],
            captured.Recipients.OrderBy(value => value, StringComparer.Ordinal).ToArray());
        Assert.Equal("Отчёт за декабрь", captured.Message.Subject);
        Assert.Equal("Здравствуйте!\nЭто тестовое письмо с кириллицей.", captured.Message.TextBody?.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n'));
        var from = Assert.IsType<MailboxAddress>(Assert.Single(captured.Message.From));
        Assert.Equal("Робот", from.Name);
        Assert.Equal("robot@example.test", from.Address);
        Assert.Contains("bob@example.test", captured.Message.To.ToString());
        Assert.DoesNotContain("hidden@example.test", captured.Raw);
    }

    [Fact]
    public async Task SendEmail_SupportsHtmlBody()
    {
        await using var fake = new FakeSmtpServer();
        var service = new EmailService(Config(fake));

        await service.SendEmailAsync(
            ["alice@example.test"],
            "HTML-письмо",
            "<h1>Привет</h1><p>Это <b>HTML</b>.</p>",
            null,
            null,
            isHtml: true,
            CancellationToken.None);

        var captured = Assert.Single(fake.Messages);
        Assert.Equal("<h1>Привет</h1><p>Это <b>HTML</b>.</p>", captured.Message.HtmlBody?.TrimEnd('\r', '\n'));
        Assert.Contains("text/html", captured.Raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendEmail_InvalidCredentialsReturnsSanitizedError()
    {
        await using var fake = new FakeSmtpServer();
        const string wrongPassword = "WRONG_SECRET_PASSWORD_123";
        var service = new EmailService(Config(fake, wrongPassword));

        var error = await Assert.ThrowsAsync<IntegrationException>(
            () => service.SendEmailAsync(["alice@example.test"], "Тема", "Текст", null, null, false, CancellationToken.None));

        Assert.Contains("SMTP-сервер отклонил логин или пароль", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(wrongPassword, error.Message, StringComparison.Ordinal);
        Assert.Empty(fake.Messages);
        Assert.Equal(0, fake.AuthenticatedSessions);
    }

    [Fact]
    public async Task SendEmail_ValidatesInputsBeforeConnecting()
    {
        await using var fake = new FakeSmtpServer();
        var service = new EmailService(Config(fake));

        await Assert.ThrowsAsync<IntegrationException>(
            () => service.SendEmailAsync(["not-an-email"], "Тема", "Текст", null, null, false, CancellationToken.None));
        await Assert.ThrowsAsync<IntegrationException>(
            () => service.SendEmailAsync(["alice@example.test"], "Тема\nBcc: evil@example.test", "Текст", null, null, false, CancellationToken.None));
        await Assert.ThrowsAsync<IntegrationException>(
            () => service.SendEmailAsync(["alice@example.test"], "Тема", "   ", null, null, false, CancellationToken.None));
        await Assert.ThrowsAsync<IntegrationException>(
            () => service.SendEmailAsync([], "Тема", "Текст", null, null, false, CancellationToken.None));

        Assert.Equal(0, fake.AuthenticatedSessions);
        Assert.Empty(fake.Messages);
    }

    [Fact]
    public async Task SmtpTools_ReturnErrorWhenNotConfigured()
    {
        var config = new MailConfig(string.Empty, string.Empty, null, string.Empty, 465, SecureSocketOptions.SslOnConnect, string.Empty, 993, SecureSocketOptions.SslOnConnect, 5);
        var service = new EmailService(config);

        var error = await Assert.ThrowsAsync<IntegrationException>(
            () => service.SendEmailAsync(["alice@example.test"], "Тема", "Текст", null, null, false, CancellationToken.None));
        Assert.Contains("SMTP_HOST", error.Message, StringComparison.Ordinal);
    }
}

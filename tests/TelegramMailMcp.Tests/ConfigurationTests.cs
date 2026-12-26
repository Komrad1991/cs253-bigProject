using Microsoft.Extensions.Logging.Abstractions;
using TelegramMailMcp.Clips;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Data;
using TelegramMailMcp.Tools;

namespace TelegramMailMcp.Tests;

public sealed class ConfigurationTests
{
    [Fact]
    public void EnvFile_ParsesCommentsQuotesExportsAndEscapes()
    {
        const string text = """
            # comment
            export TELEGRAM_BOT_TOKEN=123:abc
            MAIL_PASSWORD="p@ss word # not a comment"
            MAIL_FROM_NAME='Иван Петров'
            QUOTED_HASH="value # inside" # trailing comment
            UNQUOTED=value with spaces   # trailing comment
            HASH_INSIDE=abc#def
            ESCAPED="line1\nline2\\quote\""
            EMPTY=
            """;

        var values = EnvFile.Parse(text);

        Assert.Equal("123:abc", values["TELEGRAM_BOT_TOKEN"]);
        Assert.Equal("p@ss word # not a comment", values["MAIL_PASSWORD"]);
        Assert.Equal("Иван Петров", values["MAIL_FROM_NAME"]);
        Assert.Equal("value # inside", values["QUOTED_HASH"]);
        Assert.Equal("value with spaces", values["UNQUOTED"]);
        Assert.Equal("abc#def", values["HASH_INSIDE"]);
        Assert.Equal("line1\nline2\\quote\"", values["ESCAPED"]);
        Assert.Equal(string.Empty, values["EMPTY"]);
    }

    [Theory]
    [InlineData("NOT A PAIR")]
    [InlineData("1INVALID=value")]
    [InlineData("SPACED KEY=value")]
    [InlineData("BROKEN=\"unterminated")]
    [InlineData("BROKEN='unterminated")]
    [InlineData("TRAILING=\"x\" y")]
    [InlineData("BAD_ESCAPE=\"\\q\"")]
    public void EnvFile_RejectsMalformedLinesWithoutLeakingValues(string text)
    {
        var error = Assert.Throws<ConfigurationException>(() => EnvFile.Parse(text));
        Assert.DoesNotContain("unterminated", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingCredentials_DoNotPreventStartupAndAreNotConfigured()
    {
        var config = ServerConfig.Create(_ => null);

        Assert.False(config.Telegram.IsConfigured);
        Assert.Equal(ServerConfig.DefaultTelegramApiBaseUrl, config.Telegram.ApiBaseUrl.ToString());
        Assert.Equal(25, config.Telegram.TimeoutSeconds);
        Assert.False(config.Mail.SmtpConfigured);
        Assert.False(config.Mail.ImapConfigured);
        Assert.Equal(465, config.Mail.SmtpPort);
        Assert.Equal(993, config.Mail.ImapPort);
    }

    [Fact]
    public void ExplicitValues_AreParsedAndNormalized()
    {
        var values = new Dictionary<string, string>
        {
            ["TELEGRAM_BOT_TOKEN"] = "123456:TEST_TOKEN",
            ["TELEGRAM_API_BASE_URL"] = "http://127.0.0.1:8080",
            ["TELEGRAM_TIMEOUT_SECONDS"] = "7",
            ["MAIL_USERNAME"] = "robot@example.test",
            ["MAIL_PASSWORD"] = "app password",
            ["MAIL_FROM_NAME"] = "Робот",
            ["SMTP_HOST"] = "127.0.0.1",
            ["SMTP_PORT"] = "2525",
            ["SMTP_SECURITY"] = "none",
            ["IMAP_HOST"] = "127.0.0.1",
            ["IMAP_PORT"] = "1143",
            ["IMAP_SECURITY"] = "StartTls",
            ["MAIL_TIMEOUT_SECONDS"] = "9",
        };

        var config = ServerConfig.Create(name => values.GetValueOrDefault(name));

        Assert.True(config.Telegram.IsConfigured);
        Assert.Equal("http://127.0.0.1:8080/", config.Telegram.ApiBaseUrl.ToString());
        Assert.Equal(7, config.Telegram.TimeoutSeconds);
        Assert.True(config.Mail.SmtpConfigured);
        Assert.True(config.Mail.ImapConfigured);
        Assert.Equal("app password", config.Mail.Password);
        Assert.Equal("Робот", config.Mail.From!.Name);
        Assert.Equal("robot@example.test", config.Mail.From.Address);
        Assert.Equal(MailKit.Security.SecureSocketOptions.None, config.Mail.SmtpSecurity);
        Assert.Equal(MailKit.Security.SecureSocketOptions.StartTls, config.Mail.ImapSecurity);
        Assert.Equal(9, config.Mail.TimeoutSeconds);
    }

    [Theory]
    [InlineData("TELEGRAM_BOT_TOKEN", "bad/token")]
    [InlineData("TELEGRAM_API_BASE_URL", "ftp://example.test")]
    [InlineData("TELEGRAM_TIMEOUT_SECONDS", "999")]
    [InlineData("SMTP_PORT", "70000")]
    [InlineData("IMAP_PORT", "abc")]
    [InlineData("SMTP_SECURITY", "Magic")]
    [InlineData("MAIL_FROM", "not an email")]
    public void InvalidConfiguration_FailsWithSafeMessage(string key, string value)
    {
        var error = Assert.Throws<ConfigurationException>(
            () => ServerConfig.Create(name => name == key ? value : null));

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnvironmentOverridesEnvFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"telegram-mail-mcp-{Guid.NewGuid():N}.env");
        File.WriteAllText(path, "TELEGRAM_BOT_TOKEN=111:from_file\nSMTP_HOST=file.smtp.test\n");
        var previous = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("TELEGRAM_BOT_TOKEN", "222:from_process");
            var config = ServerConfig.Load(path);
            Assert.Equal("222:from_process", config.Telegram.BotToken);
            Assert.Equal("file.smtp.test", config.Mail.SmtpHost);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TELEGRAM_BOT_TOKEN", previous);
            File.Delete(path);
        }
    }

    [Fact]
    public void ExplicitMissingEnvFile_FailsFast()
    {
        var path = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.env");
        var error = Assert.Throws<ConfigurationException>(() => ServerConfig.Load(path));
        Assert.Contains("не найден", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Status_ShowsReadinessButNeverSecrets()
    {
        var values = new Dictionary<string, string>
        {
            ["TELEGRAM_BOT_TOKEN"] = "123456:SUPER_SECRET_TOKEN",
            ["MAIL_USERNAME"] = "robot@example.test",
            ["MAIL_PASSWORD"] = "SUPER_SECRET_PASSWORD",
            ["SMTP_HOST"] = "smtp.example.test",
            ["IMAP_HOST"] = "imap.example.test",
        };
        var config = ServerConfig.Create(name => values.GetValueOrDefault(name));
        var tools = new StatusTools(
            config,
            new IncidentRepository(config.Incidents),
            new ClipsEngineClient(config.Clips, NullLogger<ClipsEngineClient>.Instance));

        var status = tools.GetStatus();

        Assert.Contains("\"isConfigured\":true", status, StringComparison.Ordinal);
        Assert.Contains("\"smtpConfigured\":true", status, StringComparison.Ordinal);
        Assert.Contains("\"imapConfigured\":true", status, StringComparison.Ordinal);
        Assert.DoesNotContain("SUPER_SECRET", status, StringComparison.Ordinal);
        Assert.DoesNotContain("robot@example.test", status, StringComparison.Ordinal);
    }
}

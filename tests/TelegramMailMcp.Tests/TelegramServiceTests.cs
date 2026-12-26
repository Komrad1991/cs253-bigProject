using System.Text.Json;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Integrations;

namespace TelegramMailMcp.Tests;

public sealed class TelegramServiceTests
{
    private static TelegramConfig Config(string baseUrl, string token = "123456:TEST_API_TOKEN") =>
        new(token, new Uri(baseUrl), 5);

    [Fact]
    public async Task GetMe_SendsTokenAndParsesBotIdentity()
    {
        await using var fake = await FakeTelegramServer.StartAsync();
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var service = new TelegramService(Config(fake.BaseUrl), http);

        var bot = await service.GetMeAsync(CancellationToken.None);

        Assert.Equal(987654321L, bot.Id);
        Assert.True(bot.IsBot);
        Assert.Equal("test_mail_mcp_bot", bot.Username);
        Assert.Equal("getMe", Assert.Single(fake.Requests).Method);
    }

    [Fact]
    public async Task GetChat_ResolvesUsernameAndNumericGroup()
    {
        await using var fake = await FakeTelegramServer.StartAsync();
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var service = new TelegramService(Config(fake.BaseUrl), http);

        var channel = await service.GetChatAsync("@demo_channel", CancellationToken.None);
        var group = await service.GetChatAsync("-1001234567890", CancellationToken.None);

        Assert.Equal("channel", channel.Type);
        Assert.Equal("demo_channel", channel.Username);
        Assert.Equal(-1001234567890L, group.Id);
        Assert.Equal("supergroup", group.Type);
    }

    [Fact]
    public async Task SendMessage_SendsExpectedJsonAndReturnsMessageReference()
    {
        await using var fake = await FakeTelegramServer.StartAsync();
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var service = new TelegramService(Config(fake.BaseUrl), http);

        var result = await service.SendMessageAsync(
            "123456789",
            "Привет, <b>мир</b>!",
            "html",
            disableNotification: true,
            disableWebPagePreview: true,
            CancellationToken.None);

        Assert.Equal(555L, result.MessageId);
        Assert.Equal(123456789L, result.ChatId);
        var request = Assert.Single(fake.Requests);
        Assert.Equal("sendMessage", request.Method);
        using var json = JsonDocument.Parse(request.Body);
        var root = json.RootElement;
        Assert.Equal("123456789", root.GetProperty("chat_id").GetString());
        Assert.Equal("Привет, <b>мир</b>!", root.GetProperty("text").GetString());
        Assert.Equal("HTML", root.GetProperty("parse_mode").GetString());
        Assert.True(root.GetProperty("disable_notification").GetBoolean());
        Assert.True(root.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SendMessage_RejectsEmptyTextBeforeNetwork(string text)
    {
        await using var fake = await FakeTelegramServer.StartAsync();
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var service = new TelegramService(Config(fake.BaseUrl), http);

        await Assert.ThrowsAsync<IntegrationException>(
            () => service.SendMessageAsync("123", text, null, false, false, CancellationToken.None));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task SendMessage_RejectsUnsupportedParseModeAndOversizedText()
    {
        await using var fake = await FakeTelegramServer.StartAsync();
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var service = new TelegramService(Config(fake.BaseUrl), http);

        await Assert.ThrowsAsync<IntegrationException>(
            () => service.SendMessageAsync("123", "text", "LaTeX", false, false, CancellationToken.None));
        await Assert.ThrowsAsync<IntegrationException>(
            () => service.SendMessageAsync("123", new string('x', 4097), null, false, false, CancellationToken.None));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task GetUpdates_ParsesMessagesAndReturnsNextOffset()
    {
        await using var fake = await FakeTelegramServer.StartAsync();
        fake.PendingUpdates.AddRange([
            """
            {"update_id":101,"message":{"message_id":11,"date":1766400000,"chat":{"id":42,"type":"private","first_name":"Анна"},"from":{"id":42,"is_bot":false,"first_name":"Анна","last_name":"К."},"text":"Привет, бот!"}}
            """,
            """
            {"update_id":102,"edited_message":{"message_id":12,"date":1766400100,"chat":{"id":-100555,"type":"channel","title":"Новости"},"caption":"Подпись к фото","photo":[{"file_id":"small"}]}}
            """,
        ]);
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var service = new TelegramService(Config(fake.BaseUrl), http);

        var first = await service.GetUpdatesAsync(null, 20, 0, CancellationToken.None);

        Assert.Equal(2, first.UpdateCount);
        Assert.Equal(103, first.NextOffset);
        Assert.Equal("Привет, бот!", first.Updates[0].Text);
        Assert.Equal("Анна К.", first.Updates[0].FromName);
        Assert.Equal("edited_message", first.Updates[1].UpdateType);
        Assert.Equal("Новости", first.Updates[1].ChatTitle);
        Assert.Equal("Подпись к фото", first.Updates[1].Text);

        using var sent = JsonDocument.Parse(Assert.Single(fake.Requests).Body);
        Assert.False(sent.RootElement.TryGetProperty("offset", out _));
        Assert.Equal(0, sent.RootElement.GetProperty("timeout").GetInt32());
        Assert.Equal(4, sent.RootElement.GetProperty("allowed_updates").GetArrayLength());

        var second = await service.GetUpdatesAsync(first.NextOffset, 20, 0, CancellationToken.None);
        Assert.Equal(0, second.UpdateCount);
        Assert.Null(second.NextOffset);
        Assert.Empty(fake.PendingUpdates);
    }

    [Fact]
    public async Task ApiError_IsReportedButTokenIsRedacted()
    {
        await using var fake = await FakeTelegramServer.StartAsync("999999:SECRET_SERVER_TOKEN");
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var wrongToken = "999999:SECRET_TYPED_TOKEN";
        var service = new TelegramService(Config(fake.BaseUrl, wrongToken), http);

        var error = await Assert.ThrowsAsync<IntegrationException>(() => service.GetMeAsync(CancellationToken.None));

        Assert.Contains("401", error.Message, StringComparison.Ordinal);
        Assert.Contains("[скрыто]", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_TYPED_TOKEN", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(wrongToken, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingToken_ProducesActionableError()
    {
        var service = new TelegramService(new TelegramConfig(null, new Uri("https://api.telegram.org/"), 5), new HttpClient());

        var error = await Assert.ThrowsAsync<IntegrationException>(() => service.GetMeAsync(CancellationToken.None));

        Assert.Contains("TELEGRAM_BOT_TOKEN", error.Message, StringComparison.Ordinal);
    }
}

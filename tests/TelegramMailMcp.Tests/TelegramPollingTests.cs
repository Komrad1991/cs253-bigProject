using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TelegramMailMcp.Automation;
using TelegramMailMcp.Integrations;

namespace TelegramMailMcp.Tests;

public sealed class TelegramPollingTests
{
    private sealed class Chat(string answer) : IHermesChat
    {
        public List<string> Questions { get; } = [];

        public Task<string> AnswerAsync(string text, CancellationToken cancellationToken)
        {
            Questions.Add(text);
            if (answer.Length == 0) throw new TimeoutException("private diagnostic");
            return Task.FromResult(answer);
        }
    }

    private static TelegramPollingService Create(IncidentTestHarness h, HttpClient http, Chat chat)
    {
        var config = h.Config.Telegram with { AllowedUsers = "12, 42", TimeoutSeconds = 25 };
        return new(config, new TelegramService(config, http), h.Repository, chat,
            NullLogger<TelegramPollingService>.Instance);
    }

    [Fact]
    public async Task PrivateLaunchUsesLatestUrlWithoutOpeningHermesAccess()
    {
        await using var h = await IncidentTestHarness.StartAsync();
        using var http = new HttpClient();
        var chat = new Chat("should not run");
        var file = Path.Combine(Path.GetDirectoryName(h.Repository.DatabasePath)!, "launch.env");
        var config = h.Config.Telegram with { AllowedUsers = "42", SettingsFile = file };
        var poller = new TelegramPollingService(config, new TelegramService(config, http),
            h.Repository, chat, NullLogger<TelegramPollingService>.Instance);

        h.Telegram.PendingUpdates.AddRange([
            """{"update_id":1,"message":{"message_id":1,"chat":{"type":"private","id":99},"from":{"id":99},"text":"/start miniapp"}}""",
            """{"update_id":2,"message":{"message_id":2,"chat":{"type":"private","id":99},"from":{"id":99},"text":"/app"}}""",
            """{"update_id":3,"message":{"message_id":3,"chat":{"type":"private","id":99},"from":{"id":99},"text":"запрос к модели"}}""",
            """{"update_id":4,"message":{"message_id":4,"chat":{"type":"group","id":-7},"from":{"id":99},"text":"/app"}}"""
        ]);
        foreach (var host in new[] { "first.test", "second.test" })
        {
            await File.WriteAllTextAsync(file, $"TELEGRAM_MINI_APP_URL=https://{host}");
            await poller.PollOnceAsync(default);
            var reply = JsonSerializer.Deserialize<JsonElement>(h.Telegram.Requests[^2].Body);
            Assert.Equal("99", reply.GetProperty("chat_id").GetString());
            var button = reply.GetProperty("reply_markup").GetProperty("inline_keyboard")[0][0];
            Assert.Equal($"https://{host}/", button.GetProperty("web_app").GetProperty("url").GetString());
            Assert.Equal("setChatMenuButton", h.Telegram.Requests[^1].Method);
            var menu = JsonSerializer.Deserialize<JsonElement>(h.Telegram.Requests[^1].Body);
            Assert.Equal(99, menu.GetProperty("chat_id").GetInt64());
            Assert.Equal("default", menu.GetProperty("menu_button").GetProperty("type").GetString());
        }
        await poller.PollOnceAsync(default);
        await poller.PollOnceAsync(default);
        Assert.Empty(chat.Questions);
        Assert.Equal(2, h.Telegram.Requests.Count(r => r.Method == "sendMessage"));
    }

    [Fact]
    public async Task RepliesToOriginalChatAndRestoresOffsetAfterRestart()
    {
        await using var h = await IncidentTestHarness.StartAsync();
        using var http = new HttpClient();
        var answer = new string('я', 4095) + "🙂готово";
        var chat = new Chat(answer);
        h.Telegram.PendingUpdates.AddRange([
            """{"update_id":7,"message":{"message_id":4,"chat":{"id":-111},"from":{"id":42},"text":"Как помочь?"}}""",
            """{"update_id":8,"message":{"message_id":5,"chat":{"id":7},"from":{"id":7},"text":"чужой"}}""",
            """{"update_id":9,"edited_message":{"message_id":6,"chat":{"id":42},"from":{"id":42},"text":"правка"}}""",
            """{"update_id":10,"message":{"message_id":7,"chat":{"id":42},"from":{"id":42,"is_bot":true},"text":"бот"}}""",
            """{"update_id":11,"message":{"message_id":8,"chat":{"id":42},"from":{"id":42},"photo":[]}}""",
            """{"update_id":12,"callback_query":{}}"""
        ]);
        for (var i = 0; i < 7; i++)
            await Create(h, http, chat).PollOnceAsync(default);

        Assert.Equal("Как помочь?", Assert.Single(chat.Questions));
        var replies = h.Telegram.Requests.Where(r => r.Method == "sendMessage")
            .Select(r => JsonSerializer.Deserialize<JsonElement>(r.Body)).ToList();
        Assert.Equal(2, replies.Count);
        Assert.All(replies, r => Assert.Equal("-111", r.GetProperty("chat_id").GetString()));
        Assert.Equal(answer, string.Concat(replies.Select(r => r.GetProperty("text").GetString())));
        Assert.Empty(h.Telegram.PendingUpdates);
        Assert.Equal(13, JsonSerializer.Deserialize<JsonElement>(h.Telegram.Requests.Last().Body)
            .GetProperty("offset").GetInt64());
    }

    [Theory]
    [InlineData("")]
    [InlineData("TEST_FLAKY")]
    public async Task ErrorsDoNotRepeatHermesActionsOrExposeDiagnostics(string answer)
    {
        await using var h = await IncidentTestHarness.StartAsync();
        using var http = new HttpClient();
        var chat = new Chat(answer);
        h.Telegram.FlakyFailuresRemaining = 1;
        h.Telegram.PendingUpdates.Add(
            """{"update_id":1,"message":{"message_id":1,"chat":{"id":42},"from":{"id":42},"text":"вопрос"}}""");
        var poller = Create(h, http, chat);
        await poller.PollOnceAsync(default);
        await poller.PollOnceAsync(default);
        Assert.Single(chat.Questions);
        var sends = h.Telegram.Requests.Where(r => r.Method == "sendMessage").ToList();
        Assert.Equal(answer.Length == 0 ? 1 : 2, sends.Count);
        Assert.DoesNotContain("private diagnostic", sends.Last().Body);
        Assert.Empty(h.Telegram.PendingUpdates);
    }
}

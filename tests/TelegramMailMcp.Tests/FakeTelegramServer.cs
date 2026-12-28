using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TelegramMailMcp.Tests;

/// <summary>In-process HTTP fake of the subset of Telegram Bot API used by the server.</summary>
public sealed class FakeTelegramServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    public string Token { get; }
    public string BaseUrl { get; }
    public List<RecordedTelegramRequest> Requests { get; } = [];
    public List<string> PendingUpdates { get; } = [];
    /// <summary>Transient failures for messages containing TEST_FLAKY, for retry tests.</summary>
    public int FlakyFailuresRemaining { get; set; }

    private FakeTelegramServer(WebApplication app, string token, string baseUrl)
    {
        _app = app;
        Token = token;
        BaseUrl = baseUrl;
    }

    public static async Task<FakeTelegramServer> StartAsync(string token = "123456:TEST_API_TOKEN")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        FakeTelegramServer? fake = null;

        app.Run(async context =>
        {
            var current = fake ?? throw new InvalidOperationException("Fake Telegram is not initialized.");
            var segments = context.Request.Path.Value?.Trim('/').Split('/') ?? [];
            if (segments.Length != 2 || !segments[0].StartsWith("bot", StringComparison.Ordinal))
            {
                context.Response.StatusCode = 404;
                return;
            }

            var suppliedToken = segments[0]["bot".Length..];
            var method = segments[1];
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            context.Response.ContentType = "application/json; charset=utf-8";

            if (!string.Equals(suppliedToken, current.Token, StringComparison.Ordinal))
            {
                await WriteRawAsync(context, JsonSerializer.Serialize(new
                {
                    ok = false,
                    error_code = 401,
                    description = $"Unauthorized for bot {suppliedToken}",
                }));
                return;
            }

            lock (current.Requests)
            {
                current.Requests.Add(new RecordedTelegramRequest(method, body));
            }

            using var document = string.IsNullOrWhiteSpace(body) ? null : JsonDocument.Parse(body);
            var payload = document?.RootElement;
            switch (method)
            {
                case "getMe":
                    await WriteRawAsync(context, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        result = new
                        {
                            id = 987654321L,
                            is_bot = true,
                            first_name = "Почтовый",
                            last_name = "Бот",
                            username = "test_mail_mcp_bot",
                        },
                    }));
                    break;

                case "getChat":
                    await HandleGetChatAsync(context, payload);
                    break;

                case "getUpdates":
                    await current.HandleGetUpdatesAsync(context, payload);
                    break;

                case "setChatMenuButton":
                    await WriteRawAsync(context, """{"ok":true,"result":true}""");
                    break;

                case "sendMessage":
                    await current.HandleSendMessageAsync(context, payload);
                    break;

                default:
                    context.Response.StatusCode = 404;
                    await WriteRawAsync(context, JsonSerializer.Serialize(new
                    {
                        ok = false,
                        error_code = 404,
                        description = "Not Found",
                    }));
                    break;
            }
        });

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        fake = new FakeTelegramServer(app, token, address.TrimEnd('/') + "/");
        return fake;
    }

    private static async Task HandleGetChatAsync(HttpContext context, JsonElement? payload)
    {
        var chatId = payload?.TryGetProperty("chat_id", out var id) == true ? id.GetString() ?? string.Empty : string.Empty;
        if (chatId == "404")
        {
            await WriteRawAsync(context, JsonSerializer.Serialize(new
            {
                ok = false,
                error_code = 400,
                description = "Bad Request: chat not found",
            }));
            return;
        }

        object result;
        if (chatId.StartsWith('@'))
        {
            result = new { id = -100555L, type = "channel", title = "Тестовый канал", username = chatId[1..] };
        }
        else if (long.TryParse(chatId, out var numeric) && numeric < 0)
        {
            result = new { id = numeric, type = "supergroup", title = "Тестовая группа" };
        }
        else
        {
            result = new { id = numeric, type = "private", first_name = "Даня", username = "test_user" };
        }

        await WriteRawAsync(context, JsonSerializer.Serialize(new { ok = true, result }));
    }

    private async Task HandleGetUpdatesAsync(HttpContext context, JsonElement? payload)
    {
        var offset = payload?.TryGetProperty("offset", out var offsetValue) == true ? offsetValue.GetInt64() : (long?)null;
        var limit = payload?.TryGetProperty("limit", out var limitValue) == true ? limitValue.GetInt32() : 100;
        var selected = new List<string>();
        lock (PendingUpdates)
        {
            if (offset.HasValue)
            {
                PendingUpdates.RemoveAll(raw => JsonDocument.Parse(raw).RootElement.GetProperty("update_id").GetInt64() < offset.Value);
            }

            foreach (var raw in PendingUpdates)
            {
                using var document = JsonDocument.Parse(raw);
                var id = document.RootElement.GetProperty("update_id").GetInt64();
                if ((!offset.HasValue || id >= offset.Value) && selected.Count < limit)
                {
                    selected.Add(raw);
                }
            }
        }

        await WriteRawAsync(context, $$"""{"ok":true,"result":[{{string.Join(",", selected)}}]}""");
    }

    private async Task HandleSendMessageAsync(HttpContext context, JsonElement? payload)
    {
        var chatIdText = payload?.TryGetProperty("chat_id", out var chatValue) == true ? chatValue.GetString() : "123";
        var text = payload?.TryGetProperty("text", out var textValue) == true ? textValue.GetString() : string.Empty;
        if (text?.Contains("TEST_REJECT", StringComparison.Ordinal) == true)
        {
            await WriteRawAsync(context, JsonSerializer.Serialize(new
            {
                ok = false,
                error_code = 400,
                description = $"Bad Request: chat not found (token={Token})",
            }));
            return;
        }

        if (text?.Contains("TEST_FLAKY", StringComparison.Ordinal) == true)
        {
            var shouldFail = false;
            lock (Requests)
            {
                if (FlakyFailuresRemaining > 0)
                {
                    FlakyFailuresRemaining--;
                    shouldFail = true;
                }
            }

            if (shouldFail)
            {
                await WriteRawAsync(context, JsonSerializer.Serialize(new
                {
                    ok = false,
                    error_code = 502,
                    description = "Bad Gateway: transient Telegram failure",
                }));
                return;
            }
        }

        var chatId = long.TryParse(chatIdText, out var numeric) ? numeric : 123456789L;
        await WriteRawAsync(context, JsonSerializer.Serialize(new
        {
            ok = true,
            result = new
            {
                message_id = 555L,
                date = 1766400000L,
                chat = new { id = chatId, type = chatId < 0 ? "supergroup" : "private" },
                text,
            },
        }));
    }

    private static async Task WriteRawAsync(HttpContext context, string json)
    {
        await context.Response.WriteAsync(json);
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(_app.DisposeAsync().AsTask());
    }
}

public sealed record RecordedTelegramRequest(string Method, string Body);

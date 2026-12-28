using System.Text;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using TelegramMailMcp.Automation;
using TelegramMailMcp.Clips;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Data;
using TelegramMailMcp.Integrations;
using TelegramMailMcp.Services;
using TelegramMailMcp.Tools;

namespace TelegramMailMcp;

public static class Program
{
    public const string ServerName = "telegram-mail-mcp";
    public const string ServerVersion = "2.0.0";

    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        string? envFilePath;
        string[] hostArgs;
        try
        {
            (envFilePath, hostArgs) = ParseArguments(args);
        }
        catch (ConfigurationException ex)
        {
            Console.Error.WriteLine($"Ошибка запуска: {ex.Message}");
            return 2;
        }

        ServerConfig config;
        try
        {
            config = ServerConfig.Load(envFilePath);
        }
        catch (ConfigurationException ex)
        {
            Console.Error.WriteLine($"Ошибка конфигурации: {ex.Message}");
            return 2;
        }

        var polling = hostArgs.Contains("--poll-telegram");
        hostArgs = hostArgs.Where(arg => arg != "--poll-telegram").ToArray();
        if (polling && (!config.Telegram.IsConfigured ||
            !TelegramPollingService.TryParseUsers(config.Telegram.AllowedUsers, out _)))
        {
            Console.Error.WriteLine("Для опроса задайте TELEGRAM_BOT_TOKEN и TELEGRAM_ALLOWED_USERS (числовые ID через запятую) в .env проекта.");
            return 2;
        }

        var repository = new IncidentRepository(config.Incidents);
        try
        {
            await repository.InitializeAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Ошибка инициализации SQLite: {ex.Message}");
            return 2;
        }

        var builder = Host.CreateApplicationBuilder(hostArgs);

        // stdout is reserved for MCP JSON-RPC frames. Every diagnostic must go to stderr.
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Services.AddSingleton(config.Telegram);
        builder.Services.AddSingleton(config.Mail);
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(config.Incidents);
        builder.Services.AddSingleton(config.Clips);
        builder.Services.AddSingleton(config.Support);
        builder.Services.AddSingleton(config.Automation);
        builder.Services.AddSingleton(repository);
        builder.Services.AddSingleton(_ => CreateHttpClient(config.Telegram));
        builder.Services.AddSingleton<TelegramService>();
        builder.Services.AddSingleton<EmailService>();
        builder.Services.AddSingleton<ToolRunner>();
        builder.Services.AddSingleton<ClipsEngineClient>();
        builder.Services.AddSingleton<SupportNotifier>();
        builder.Services.AddSingleton<IncidentService>();
        builder.Services.AddHostedService<IncidentAutomationService>();

        if (polling)
        {
            builder.Services.AddSingleton<IHermesChat, HermesChat>();
            builder.Services.AddHostedService<TelegramPollingService>();
        }
        else
        {
            AddStdioServer(builder.Services);
        }

        using var host = builder.Build();
        await host.RunAsync();
        return 0;
    }

    private static void AddStdioServer(IServiceCollection services)
    {
        services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = ServerName,
                    Version = ServerVersion,
                    Title = "IT Support MCP: Telegram, email, incidents",
                };
                options.ServerInstructions =
                    "Локальный MCP-сервер IT-поддержки: Telegram Bot API, электронная почта (SMTP/IMAP) и инциденты. " +
                    "Инструмент create_incident передаёт структурированные факты в CLIPS; приоритет и необходимость " +
                    "уведомления определяет только экспертная система, модель не может задать их сама. " +
                    "Используйте list_incidents/get_incident для просмотра, update_incident_status для смены статуса, " +
                    "get_incident_report для отчётов. Уведомления уходят только в заранее настроенный чат ответственных. " +
                    "Перед отправкой сообщения или письма убедитесь, что получатель и текст совпадают с намерением пользователя. " +
                    "Отправка необратима. Не выводите пароли и токены в ответах. " +
                    "Для диагностики без сетевых запросов используйте server_status.";
            })
            .WithStdioServerTransport()
            .WithTools<TelegramTools>()
            .WithTools<EmailTools>()
            .WithTools<StatusTools>()
            .WithTools<IncidentTools>();
    }

    private static HttpClient CreateHttpClient(TelegramConfig config)
    {
        if (config.ResolveIp is null)
        {
            return new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        }

        var address = IPAddress.Parse(config.ResolveIp);
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (context, cancellationToken) =>
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true,
                };
                try
                {
                    await socket.ConnectAsync(address, context.DnsEndPoint.Port, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static (string? EnvFilePath, string[] HostArgs) ParseArguments(string[] args)
    {
        string? envFilePath = null;
        var remaining = new List<string>(args.Length);

        for (var i = 0; i < args.Length; i++)
        {
            var argument = args[i];
            if (argument.Equals("--env-file", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    throw new ConfigurationException("После --env-file необходимо указать путь к файлу.");
                }

                envFilePath = args[++i];
            }
            else if (argument.StartsWith("--env-file=", StringComparison.OrdinalIgnoreCase))
            {
                envFilePath = argument["--env-file=".Length..];
                if (string.IsNullOrWhiteSpace(envFilePath))
                {
                    throw new ConfigurationException("После --env-file= необходимо указать путь к файлу.");
                }
            }
            else
            {
                remaining.Add(argument);
            }
        }

        return (envFilePath, [.. remaining]);
    }
}

using Microsoft.Extensions.Logging.Abstractions;
using TelegramMailMcp.Automation;
using TelegramMailMcp.Clips;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Data;
using TelegramMailMcp.Integrations;
using TelegramMailMcp.Services;

namespace TelegramMailMcp.Tests;

/// <summary>Wires the real SQLite repository, the real CLIPS worker and a fake Bot API.</summary>
internal sealed class IncidentTestHarness : IAsyncDisposable
{
    private readonly string _directory;
    private readonly HttpClient _http;

    private IncidentTestHarness(
        string directory,
        HttpClient http,
        FakeTelegramServer telegram,
        ServerConfig config,
        IncidentRepository repository,
        ClipsEngineClient clips,
        SupportNotifier notifier,
        IncidentService incidents)
    {
        _directory = directory;
        _http = http;
        Telegram = telegram;
        Config = config;
        Repository = repository;
        Clips = clips;
        Notifier = notifier;
        Incidents = incidents;
    }

    public FakeTelegramServer Telegram { get; }
    public ServerConfig Config { get; }
    public IncidentRepository Repository { get; }
    public ClipsEngineClient Clips { get; }
    public SupportNotifier Notifier { get; }
    public IncidentService Incidents { get; }

    public static string RepositoryRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "ClipsEngine")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName
                ?? throw new InvalidOperationException("Не удалось найти корень репозитория с ClipsEngine.");
        }
    }

    public static async Task<IncidentTestHarness> StartAsync(
        string? workerScript = null,
        string chatId = "123456789",
        bool startTelegram = true)
    {
        var root = RepositoryRoot;
        var directory = Path.Combine(Path.GetTempPath(), $"incident-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        var telegram = startTelegram
            ? await FakeTelegramServer.StartAsync()
            : null;
        var values = new Dictionary<string, string>
        {
            ["INCIDENT_DB_PATH"] = Path.Combine(directory, "incidents.db"),
            ["CLIPS_WORKER_SCRIPT"] = workerScript ?? Path.Combine(root, "ClipsEngine", "clips_worker.py"),
            ["CLIPS_RULES_DIR"] = Path.Combine(root, "ClipsEngine", "rules"),
            ["CLIPS_TIMEOUT_SECONDS"] = "20",
            ["SUPPORT_TELEGRAM_CHAT_ID"] = chatId,
            ["INCIDENT_CRITICAL_SERVICES"] = "payments,git-server",
            ["AUTOMATION_TIMEZONE"] = "UTC",
            ["TELEGRAM_BOT_TOKEN"] = "123456:TEST_API_TOKEN",
            ["TELEGRAM_API_BASE_URL"] = telegram?.BaseUrl ?? "http://127.0.0.1:1/",
            ["TELEGRAM_TIMEOUT_SECONDS"] = "5",
        };

        // CLIPS_PYTHON_PATH is optional: ServerConfig defaults to
        // ClipsEngine/.venv (Scripts/python.exe on Windows, bin/python3 elsewhere)
        // and falls back to python on PATH. An explicit environment variable lets
        // CI point the tests at a system interpreter.
        var pythonOverride = Environment.GetEnvironmentVariable("CLIPS_PYTHON_PATH");
        if (!string.IsNullOrWhiteSpace(pythonOverride))
        {
            values["CLIPS_PYTHON_PATH"] = pythonOverride;
        }

        var config = ServerConfig.Create(name => values.GetValueOrDefault(name), root);
        var repository = new IncidentRepository(config.Incidents);
        await repository.InitializeAsync();
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var clips = new ClipsEngineClient(config.Clips, NullLogger<ClipsEngineClient>.Instance);
        var telegramService = new TelegramService(config.Telegram, http);
        var notifier = new SupportNotifier(
            config.Support,
            config.Automation,
            telegramService,
            repository,
            NullLogger<SupportNotifier>.Instance);
        var incidents = new IncidentService(
            repository,
            clips,
            notifier,
            config.Incidents,
            config.Automation,
            config.Support);

        return new IncidentTestHarness(
            directory,
            http,
            telegram!,
            config,
            repository,
            clips,
            notifier,
            incidents);
    }

    public IncidentAutomationService CreateAutomation(AutomationConfig? automation = null) =>
        new(
            Incidents,
            Repository,
            Notifier,
            automation ?? Config.Automation,
            Config.Support,
            NullLogger<IncidentAutomationService>.Instance);

    public Task<CreateIncidentResult> CreateAsync(
        string title = "Не работает приложение",
        string description = "Пользователь сообщает о проблеме",
        string category = "Application",
        string serviceName = "demo",
        string scope = "single_user",
        string status = "degraded",
        string? reportedBy = null)
    {
        return Incidents.CreateAsync(
            new CreateIncidentInput(title, description, category, serviceName, scope, status, reportedBy),
            CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await Clips.DisposeAsync();
        _http.Dispose();
        if (Telegram is not null)
        {
            await Telegram.DisposeAsync();
        }

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // SQLite WAL files may still be closing; a temp directory is harmless.
        }
    }
}

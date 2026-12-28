using System.Globalization;
using MailKit.Security;
using MimeKit;

namespace TelegramMailMcp.Configuration;

public sealed record TelegramConfig(string? BotToken, Uri ApiBaseUrl, int TimeoutSeconds, string? ResolveIp = null, string AllowedUsers = "")
{
    public bool IsConfigured => !string.IsNullOrEmpty(BotToken);
    public string? SettingsFile { get; init; }

    public Uri? CurrentMiniAppUrl()
    {
        // The launcher replaces .env when the HTTPS tunnel reconnects.
        var url = Environment.GetEnvironmentVariable("TELEGRAM_MINI_APP_URL");
        if (string.IsNullOrWhiteSpace(url) && SettingsFile is not null)
            url = EnvFile.Load(SettingsFile).GetValueOrDefault("TELEGRAM_MINI_APP_URL");
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 ? uri : null;
    }
}

public sealed record MailConfig(
    string Username,
    string Password,
    MailboxAddress? From,
    string SmtpHost,
    int SmtpPort,
    SecureSocketOptions SmtpSecurity,
    string ImapHost,
    int ImapPort,
    SecureSocketOptions ImapSecurity,
    int TimeoutSeconds)
{
    public bool SmtpConfigured =>
        !string.IsNullOrEmpty(SmtpHost) &&
        !string.IsNullOrEmpty(Username) &&
        !string.IsNullOrEmpty(Password) &&
        From is not null;

    public bool ImapConfigured =>
        !string.IsNullOrEmpty(ImapHost) &&
        !string.IsNullOrEmpty(Username) &&
        !string.IsNullOrEmpty(Password);
}

public sealed record IncidentConfig(
    string DatabasePath,
    int DeduplicationWindowHours,
    IReadOnlyList<string> CriticalServices)
{
    public bool IsCriticalService(string? serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return false;
        }

        return CriticalServices.Any(candidate =>
            string.Equals(candidate.Trim(), serviceName.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record ClipsConfig(
    string PythonPath,
    string WorkerScriptPath,
    string RulesDirectory,
    int TimeoutSeconds);

public sealed record SupportConfig(string? ChatId, bool AutoNotify)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ChatId);
}

public sealed record AutomationConfig(
    bool Enabled,
    int CheckIntervalMinutes,
    bool DailyReportEnabled,
    TimeOnly DailyReportTime,
    TimeZoneInfo TimeZone);

public sealed record ServerConfig(
    TelegramConfig Telegram,
    MailConfig Mail,
    IncidentConfig Incidents,
    ClipsConfig Clips,
    SupportConfig Support,
    AutomationConfig Automation)
{
    public const string DefaultTelegramApiBaseUrl = "https://api.telegram.org/";

    /// <summary>
    /// Loads configuration from process environment with an optional .env file as fallback.
    /// Process environment variables take precedence. Missing credentials do not prevent startup:
    /// the MCP tools stay discoverable and explain what has to be configured when called.
    /// </summary>
    public static ServerConfig Load(string? envFilePath = null, string? baseDirectory = null)
    {
        var configuredPath = envFilePath;
        var explicitPath = configuredPath is not null;
        if (configuredPath is null)
        {
            var fromEnvironment = Environment.GetEnvironmentVariable("TELEGRAM_MAIL_ENV_FILE");
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
            {
                configuredPath = NormalizeSeparators(fromEnvironment.Trim());
                explicitPath = true;
            }
            else
            {
                var candidate = Path.Combine(baseDirectory ?? Directory.GetCurrentDirectory(), ".env");
                if (File.Exists(candidate))
                {
                    configuredPath = candidate;
                }
            }
        }

        IReadOnlyDictionary<string, string> fileValues = new Dictionary<string, string>();
        var pathBase = baseDirectory ?? Directory.GetCurrentDirectory();
        if (configuredPath is not null)
        {
            var fullPath = Path.GetFullPath(configuredPath);
            if (!File.Exists(fullPath))
            {
                if (explicitPath || envFilePath is not null)
                {
                    throw new ConfigurationException($"Файл настроек не найден: {fullPath}");
                }
            }
            else
            {
                fileValues = EnvFile.Load(fullPath);
                // Relative paths inside an explicit .env belong to that file's
                // directory, not to whatever working directory the MCP host used.
                pathBase = baseDirectory ?? Path.GetDirectoryName(fullPath) ?? pathBase;
            }
        }

        string? GetValue(string name)
        {
            var fromProcess = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(fromProcess))
            {
                return fromProcess;
            }

            return fileValues.TryGetValue(name, out var fromFile) ? fromFile : null;
        }

        var config = Create(GetValue, pathBase);
        return configuredPath is null ? config : config with
        {
            Telegram = config.Telegram with { SettingsFile = Path.GetFullPath(configuredPath) }
        };
    }

    public static ServerConfig Create(Func<string, string?> getValue, string? baseDirectory = null)
    {
        var root = baseDirectory ?? Directory.GetCurrentDirectory();
        string Text(string name) => getValue(name)?.Trim() ?? string.Empty;
        string Secret(string name) => getValue(name) ?? string.Empty;
        string PathValue(string name, string defaultValue)
        {
            var raw = Text(name);
            var value = NormalizeSeparators(raw.Length == 0 ? defaultValue : raw);
            return Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(root, value));
        }

        var token = Secret("TELEGRAM_BOT_TOKEN").Trim();
        if (token.Length > 0 && !IsSafeToken(token))
        {
            throw new ConfigurationException("TELEGRAM_BOT_TOKEN содержит недопустимые символы.");
        }

        var apiBaseText = Text("TELEGRAM_API_BASE_URL");
        if (apiBaseText.Length == 0)
        {
            apiBaseText = DefaultTelegramApiBaseUrl;
        }

        if (!Uri.TryCreate(apiBaseText, UriKind.Absolute, out var apiBase) ||
            (apiBase.Scheme != Uri.UriSchemeHttp && apiBase.Scheme != Uri.UriSchemeHttps))
        {
            throw new ConfigurationException("TELEGRAM_API_BASE_URL должен быть абсолютным HTTP(S)-адресом.");
        }

        if (!apiBaseText.EndsWith('/'))
        {
            apiBaseText += "/";
        }

        if (!Uri.TryCreate(apiBaseText, UriKind.Absolute, out apiBase))
        {
            throw new ConfigurationException("Некорректный TELEGRAM_API_BASE_URL.");
        }

        var telegramTimeout = ParseInt("TELEGRAM_TIMEOUT_SECONDS", 25, 1, 120);
        var resolveIp = Text("TELEGRAM_API_RESOLVE_IP");
        if (resolveIp.Length > 0 && !System.Net.IPAddress.TryParse(resolveIp, out _))
        {
            throw new ConfigurationException("TELEGRAM_API_RESOLVE_IP должен быть корректным IPv4- или IPv6-адресом.");
        }

        var username = Text("MAIL_USERNAME");
        var password = Secret("MAIL_PASSWORD");
        var fromText = Text("MAIL_FROM");
        MailboxAddress? from = null;
        var effectiveFrom = fromText.Length > 0 ? fromText : username;
        if (effectiveFrom.Length > 0)
        {
            try
            {
                from = MailboxAddress.Parse(effectiveFrom);
            }
            catch (ParseException)
            {
                throw new ConfigurationException("MAIL_FROM (или MAIL_USERNAME) не является корректным почтовым адресом.");
            }

            var displayName = Text("MAIL_FROM_NAME");
            if (displayName.Length > 0)
            {
                from = new MailboxAddress(displayName, from.Address);
            }
        }

        var smtpHost = Text("SMTP_HOST");
        var smtpPort = ParseInt("SMTP_PORT", 465, 1, 65535);
        var smtpSecurity = ParseSecurity("SMTP_SECURITY", SecureSocketOptions.SslOnConnect);
        var imapHost = Text("IMAP_HOST");
        var imapPort = ParseInt("IMAP_PORT", 993, 1, 65535);
        var imapSecurity = ParseSecurity("IMAP_SECURITY", SecureSocketOptions.SslOnConnect);
        var mailTimeout = ParseInt("MAIL_TIMEOUT_SECONDS", 30, 1, 120);

        foreach (var (name, host) in new[] { ("SMTP_HOST", smtpHost), ("IMAP_HOST", imapHost) })
        {
            if (host.Length > 0 && (host.Any(char.IsWhiteSpace) || host.Any(char.IsControl)))
            {
                throw new ConfigurationException($"{name} содержит недопустимые символы.");
            }
        }

        var databasePath = PathValue("INCIDENT_DB_PATH", Path.Combine("Data", "incidents.db"));
        var dedupHours = ParseInt("INCIDENT_DEDUP_WINDOW_HOURS", 24, 1, 720);
        var criticalServices = Text("INCIDENT_CRITICAL_SERVICES")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // A virtual environment lives in Scripts/python.exe on Windows and in
        // bin/python3 on Linux/macOS. The first existing candidate wins; if none
        // exists the interpreter is resolved from PATH at worker startup.
        var venvDirectory = Path.Combine(root, "ClipsEngine", ".venv");
        var defaultPython = OperatingSystem.IsWindows()
            ? Path.Combine(venvDirectory, "Scripts", "python.exe")
            : Path.Combine(venvDirectory, "bin", "python3");
        if (!File.Exists(defaultPython) && !OperatingSystem.IsWindows())
        {
            var unversioned = Path.Combine(venvDirectory, "bin", "python");
            if (File.Exists(unversioned))
            {
                defaultPython = unversioned;
            }
        }

        var pythonPath = NormalizeSeparators(Text("CLIPS_PYTHON_PATH"));
        if (pythonPath.Length == 0)
        {
            pythonPath = File.Exists(defaultPython)
                ? defaultPython
                : OperatingSystem.IsWindows() ? "python" : "python3";
        }
        else if (Path.IsPathRooted(pythonPath) || pythonPath.Contains('/') || pythonPath.Contains('\\'))
        {
            if (!Path.IsPathRooted(pythonPath))
            {
                pythonPath = Path.GetFullPath(Path.Combine(root, pythonPath));
            }

            // A .env copied from another OS may point at Scripts/python.exe,
            // which does not exist on Linux (bin/python3) and vice versa. Fall
            // back to the local virtual environment instead of failing to start.
            if (!File.Exists(pythonPath) && File.Exists(defaultPython))
            {
                pythonPath = defaultPython;
            }
        }

        var workerScript = PathValue("CLIPS_WORKER_SCRIPT", Path.Combine("ClipsEngine", "clips_worker.py"));
        var rulesDirectory = PathValue("CLIPS_RULES_DIR", Path.Combine("ClipsEngine", "rules"));
        var clipsTimeout = ParseInt("CLIPS_TIMEOUT_SECONDS", 15, 1, 300);

        var supportChatId = Text("SUPPORT_TELEGRAM_CHAT_ID");
        if (supportChatId.Length > 0 &&
            (supportChatId.Length > 128 || supportChatId.Any(char.IsControl) || supportChatId.Any(char.IsWhiteSpace)))
        {
            throw new ConfigurationException("SUPPORT_TELEGRAM_CHAT_ID должен быть числовым id или @username без пробелов.");
        }

        var autoNotify = ParseBool("SUPPORT_AUTO_NOTIFY", true);
        var automationEnabled = ParseBool("AUTOMATION_ENABLED", true);
        var checkInterval = ParseInt("AUTOMATION_CHECK_INTERVAL_MINUTES", 5, 1, 1440);
        var dailyReportEnabled = ParseBool("AUTOMATION_DAILY_REPORT_ENABLED", true);
        var dailyReportTime = ParseTime("AUTOMATION_DAILY_REPORT_TIME", new TimeOnly(9, 0));
        var timeZone = ParseTimeZone("AUTOMATION_TIMEZONE");

        return new ServerConfig(
            new TelegramConfig(token.Length == 0 ? null : token, apiBase, telegramTimeout, resolveIp.Length == 0 ? null : resolveIp,
                Text("TELEGRAM_ALLOWED_USERS")),
            new MailConfig(username, password, from, smtpHost, smtpPort, smtpSecurity, imapHost, imapPort, imapSecurity, mailTimeout),
            new IncidentConfig(databasePath, dedupHours, criticalServices),
            new ClipsConfig(pythonPath, workerScript, rulesDirectory, clipsTimeout),
            new SupportConfig(supportChatId.Length == 0 ? null : supportChatId, autoNotify),
            new AutomationConfig(automationEnabled, checkInterval, dailyReportEnabled, dailyReportTime, timeZone));

        int ParseInt(string name, int defaultValue, int min, int max)
        {
            var raw = Text(name);
            if (raw.Length == 0)
            {
                return defaultValue;
            }

            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            {
                throw new ConfigurationException($"{name} должно быть целым числом от {min} до {max}.");
            }

            return value;
        }

        SecureSocketOptions ParseSecurity(string name, SecureSocketOptions defaultValue)
        {
            var raw = Text(name);
            if (raw.Length == 0)
            {
                return defaultValue;
            }

            if (!Enum.TryParse<SecureSocketOptions>(raw, ignoreCase: true, out var value) || !Enum.IsDefined(value))
            {
                throw new ConfigurationException($"{name}: допустимы None, Auto, SslOnConnect, StartTls, StartTlsWhenAvailable.");
            }

            return value;
        }

        bool ParseBool(string name, bool defaultValue)
        {
            var raw = Text(name);
            if (raw.Length == 0)
            {
                return defaultValue;
            }

            return raw.ToLowerInvariant() switch
            {
                "true" or "1" or "yes" or "on" => true,
                "false" or "0" or "no" or "off" => false,
                _ => throw new ConfigurationException($"{name} должно быть true или false."),
            };
        }

        TimeOnly ParseTime(string name, TimeOnly defaultValue)
        {
            var raw = Text(name);
            if (raw.Length == 0)
            {
                return defaultValue;
            }

            if (!TimeOnly.TryParseExact(raw, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            {
                throw new ConfigurationException($"{name} должно быть временем в формате HH:mm.");
            }

            return value;
        }

        TimeZoneInfo ParseTimeZone(string name)
        {
            var raw = Text(name);
            if (raw.Length == 0)
            {
                return TimeZoneInfo.Local;
            }

            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(raw);
            }
            catch (TimeZoneNotFoundException)
            {
                throw new ConfigurationException($"{name}: неизвестный часовой пояс {raw}.");
            }
            catch (InvalidTimeZoneException)
            {
                throw new ConfigurationException($"{name}: некорректный часовой пояс {raw}.");
            }
        }
    }

    private static bool IsSafeToken(string token)
    {
        foreach (var symbol in token)
        {
            if (!(char.IsAsciiLetterOrDigit(symbol) || symbol is ':' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// On Unix a backslash is a valid filename character, not a directory
    /// separator, so a .env copied from Windows would point at a nonexistent
    /// file. Accept both conventions outside Windows.
    /// </summary>
    private static string NormalizeSeparators(string value) =>
        OperatingSystem.IsWindows() || !value.Contains('\\') ? value : value.Replace('\\', '/');
}

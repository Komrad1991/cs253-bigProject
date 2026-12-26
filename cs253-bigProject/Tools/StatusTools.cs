using System.ComponentModel;
using ModelContextProtocol.Server;
using TelegramMailMcp.Clips;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Data;

namespace TelegramMailMcp.Tools;

[McpServerToolType]
public sealed class StatusTools(
    ServerConfig config,
    IncidentRepository repository,
    ClipsEngineClient clips)
{
    [McpServerTool(
        Name = "server_status",
        Title = "Почта и Telegram: статус настройки",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Локальная диагностика без сетевых запросов: показывает, какие интеграции настроены, и несекретные параметры подключения (хосты, порты, TLS, пути, состояние CLIPS/SQLite). Никогда не возвращает токены, пароли и chat_id. Используйте, если другой инструмент сообщает, что сервис не настроен.")]
    public string GetStatus()
    {
        var telegram = config.Telegram;
        var mail = config.Mail;
        var rulesExist = Directory.Exists(config.Clips.RulesDirectory);
        var ruleFiles = rulesExist
            ? Directory.GetFiles(config.Clips.RulesDirectory, "*.clp").Length
            : 0;
        var status = new
        {
            Server = Program.ServerName,
            Version = Program.ServerVersion,
            Transport = "stdio",
            Telegram = new
            {
                telegram.IsConfigured,
                ApiBaseUrl = telegram.ApiBaseUrl.ToString(),
                telegram.TimeoutSeconds,
                ResolveIpConfigured = telegram.ResolveIp is not null,
            },
            Email = new
            {
                SmtpConfigured = mail.SmtpConfigured,
                mail.SmtpHost,
                mail.SmtpPort,
                SmtpSecurity = mail.SmtpSecurity.ToString(),
                ImapConfigured = mail.ImapConfigured,
                mail.ImapHost,
                mail.ImapPort,
                ImapSecurity = mail.ImapSecurity.ToString(),
                mail.TimeoutSeconds,
            },
            Incidents = new
            {
                DatabasePath = repository.DatabasePath,
                DatabaseExists = File.Exists(repository.DatabasePath),
                config.Incidents.DeduplicationWindowHours,
                CriticalServices = config.Incidents.CriticalServices,
            },
            Clips = new
            {
                config.Clips.PythonPath,
                WorkerScriptExists = File.Exists(config.Clips.WorkerScriptPath),
                RulesDirectory = config.Clips.RulesDirectory,
                RulesDirectoryExists = rulesExist,
                RuleFileCount = ruleFiles,
                config.Clips.TimeoutSeconds,
                Running = clips.IsRunning,
            },
            Support = new
            {
                config.Support.IsConfigured,
                config.Support.AutoNotify,
            },
            Automation = new
            {
                config.Automation.Enabled,
                config.Automation.CheckIntervalMinutes,
                config.Automation.DailyReportEnabled,
                DailyReportTime = config.Automation.DailyReportTime.ToString("HH:mm"),
                TimeZone = config.Automation.TimeZone.Id,
            },
        };

        return JsonOutput.Serialize(status);
    }
}

using System.Diagnostics;
using System.Text;

namespace TelegramMailMcp.Integrations;

public interface IHermesChat
{
    Task<string> AnswerAsync(string text, CancellationToken cancellationToken);
}

public sealed class HermesChat : IHermesChat
{
    public async Task<string> AnswerAsync(string text, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("HERMES_EXE") ?? "hermes")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            ArgumentList = { "chat", "--oneshot", "--quiet" }
        };
        // Keep even a query starting with "-" a single literal argument.
        if (text.StartsWith('-'))
            start.ArgumentList.Add("--query=" + text);
        else
        {
            start.ArgumentList.Add("-q");
            start.ArgumentList.Add(text);
        }
        start.Environment["PYTHONUTF8"] = "1";
        start.Environment["AUTOMATION_ENABLED"] = "false";
        start.Environment["IT_SUPPORT_ONESHOT"] = "1";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        try
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await errors;
            var answer = (await output).Trim();
            if (process.ExitCode != 0 || answer.Length == 0)
                throw new IntegrationException($"Hermes не вернул ответ (код {process.ExitCode}).");
            return answer;
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }
}

using ModelContextProtocol;
using Microsoft.Extensions.Logging;
using TelegramMailMcp.Integrations;

namespace TelegramMailMcp.Tools;

public sealed class ToolRunner(ILogger<ToolRunner> logger)
{
    public async Task<string> RunAsync(Func<CancellationToken, Task<string>> action, CancellationToken cancellationToken)
    {
        try
        {
            return await action(cancellationToken);
        }
        catch (McpException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IntegrationException ex)
        {
            throw new McpException(ex.Message);
        }
        catch (Exception ex)
        {
            // Never expose raw transport/library exceptions: URIs and diagnostics may contain credentials.
            logger.LogError(ex, "Unhandled error while executing an MCP tool.");
            throw new McpException("Внутренняя ошибка MCP-сервера при обращении к внешнему сервису. Подробности доступны в stderr-журнале.");
        }
    }
}

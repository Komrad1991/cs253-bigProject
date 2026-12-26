using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TelegramMailMcp.Configuration;
using TelegramMailMcp.Integrations;
using TelegramMailMcp.Models;

namespace TelegramMailMcp.Clips;

/// <summary>
/// Supervises the Python/clipspy worker. One request is in flight at a time, the
/// worker is restarted automatically after a crash or timeout, and stdout is
/// parsed strictly as JSON Lines.
/// </summary>
public sealed class ClipsEngineClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ClipsConfig _config;
    private readonly ILogger<ClipsEngineClient> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);

    private Process? _process;
    private StreamWriter? _stdin;
    private Task? _readTask;
    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _disposed;

    public ClipsEngineClient(ClipsConfig config, ILogger<ClipsEngineClient> logger)
    {
        _config = config;
        _logger = logger;
    }

    public bool IsRunning => _process is { HasExited: false };

    public ClipsConfig Config => _config;

    public async Task<ClipsDecision> ClassifyAsync(ClipsFacts facts, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureStartedAsync(cancellationToken);
            var requestId = Guid.NewGuid().ToString("N");
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[requestId] = completion;

            try
            {
                var request = new ClipsRequest(
                    requestId,
                    "classify",
                    new ClipsClassifyParams(
                        facts.Title,
                        facts.Description,
                        facts.Category,
                        facts.ServiceName,
                        facts.AffectedScope,
                        facts.ServiceStatus,
                        facts.CriticalService,
                        facts.ReportedAt));
                var payload = JsonSerializer.Serialize(request, JsonOptions);
                await _stdin!.WriteLineAsync(payload.AsMemory(), cancellationToken);
                await _stdin.FlushAsync(cancellationToken);

                JsonElement response;
                try
                {
                    response = await completion.Task.WaitAsync(
                        TimeSpan.FromSeconds(_config.TimeoutSeconds),
                        cancellationToken);
                }
                catch (TimeoutException)
                {
                    _logger.LogError("CLIPS worker did not answer within {Timeout} seconds; restarting it.", _config.TimeoutSeconds);
                    KillWorker();
                    throw new IntegrationException(
                        $"CLIPS не ответил за {_config.TimeoutSeconds} с. Проверьте ClipsEngine и файлы правил.");
                }

                return ParseDecision(response);
            }
            finally
            {
                _pending.TryRemove(requestId, out _);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> PingAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureStartedAsync(cancellationToken);
            return true;
        }
        catch (IntegrationException)
        {
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            KillWorker();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        if (_process is { HasExited: false } && _ready.Task.IsCompletedSuccessfully)
        {
            return;
        }

        KillWorker();

        if (!File.Exists(_config.WorkerScriptPath))
        {
            throw new IntegrationException(
                $"CLIPS-воркер не найден: {_config.WorkerScriptPath}. Проверьте CLIPS_WORKER_SCRIPT.");
        }

        if (!Directory.Exists(_config.RulesDirectory))
        {
            throw new IntegrationException(
                $"Каталог правил CLIPS не найден: {_config.RulesDirectory}. Проверьте CLIPS_RULES_DIR.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _config.PythonPath,
            WorkingDirectory = Directory.GetCurrentDirectory(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add(_config.WorkerScriptPath);
        startInfo.ArgumentList.Add("--rules");
        startInfo.ArgumentList.Add(_config.RulesDirectory);
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUNBUFFERED"] = "1";

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        _ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            if (!process.Start())
            {
                throw new IntegrationException("Не удалось запустить процесс CLIPS-воркера.");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            process.Dispose();
            throw new IntegrationException(
                $"Не удалось запустить Python для CLIPS ({_config.PythonPath}). Проверьте CLIPS_PYTHON_PATH и clipspy.");
        }

        _process = process;
        _stdin = process.StandardInput;
        _stdin.AutoFlush = false;
        process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
            {
                _logger.LogDebug("CLIPS: {Line}", args.Data);
            }
        };
        process.BeginErrorReadLine();
        _readTask = Task.Run(() => ReadLoopAsync(process));

        try
        {
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(_config.TimeoutSeconds), cancellationToken);
        }
        catch (TimeoutException)
        {
            KillWorker();
            throw new IntegrationException(
                $"CLIPS-воркер не подготовился за {_config.TimeoutSeconds} с. Проверьте, что установлен clipspy и правила компилируются.");
        }
        catch
        {
            KillWorker();
            throw;
        }
    }

    private async Task ReadLoopAsync(Process process)
    {
        try
        {
            var stdout = process.StandardOutput;
            while (true)
            {
                var line = await stdout.ReadLineAsync();
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonElement root;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    root = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    _logger.LogWarning("CLIPS worker wrote a non-JSON line to stdout; it was ignored.");
                    continue;
                }

                if (root.TryGetProperty("event", out var eventName))
                {
                    var name = eventName.GetString();
                    if (string.Equals(name, "ready", StringComparison.Ordinal))
                    {
                        _ready.TrySetResult();
                    }
                    else if (string.Equals(name, "startup_error", StringComparison.Ordinal))
                    {
                        var message = root.TryGetProperty("message", out var messageElement)
                            ? messageElement.GetString()
                            : "неизвестная ошибка запуска";
                        _ready.TrySetException(new IntegrationException($"CLIPS не загрузил правила: {message}"));
                    }

                    continue;
                }

                if (root.TryGetProperty("id", out var idElement) &&
                    idElement.GetString() is { } requestId &&
                    _pending.TryRemove(requestId, out var completion))
                {
                    completion.TrySetResult(root);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "CLIPS worker stdout loop ended.");
        }
        finally
        {
            var failure = new IntegrationException(
                "Процесс CLIPS завершился. Проверьте stderr-журнал MCP-сервера.");
            _ready.TrySetException(failure);
            foreach (var (_, completion) in _pending)
            {
                completion.TrySetException(failure);
            }
        }
    }

    private ClipsDecision ParseDecision(JsonElement response)
    {
        if (!response.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
        {
            var message = response.TryGetProperty("error", out var error) &&
                          error.TryGetProperty("message", out var errorMessage)
                ? errorMessage.GetString()
                : "CLIPS вернул ошибку без описания.";
            throw new IntegrationException($"CLIPS отклонил запрос: {message}");
        }

        if (!response.TryGetProperty("result", out var result))
        {
            throw new IntegrationException("CLIPS вернул ответ без результата.");
        }

        ClipsDecision? decision;
        try
        {
            decision = result.Deserialize<ClipsDecision>(JsonOptions);
        }
        catch (JsonException)
        {
            throw new IntegrationException("Не удалось разобрать структурированный ответ CLIPS.");
        }

        if (decision is null)
        {
            throw new IntegrationException("CLIPS вернул пустой результат.");
        }

        if (!IncidentValues.Priorities.Contains(decision.Priority, StringComparer.Ordinal))
        {
            throw new IntegrationException($"CLIPS вернул недопустимый приоритет: {decision.Priority}.");
        }

        return decision with
        {
            Reasons = decision.Reasons.Count > 0
                ? decision.Reasons
                : [$"Приоритет {decision.Priority} выбран правилом {decision.PriorityRule}."],
            MatchedRules = decision.MatchedRules ?? [],
        };
    }

    private void KillWorker()
    {
        var process = _process;
        _process = null;
        _stdin = null;
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            _logger.LogDebug(ex, "Could not kill the CLIPS worker cleanly.");
        }
        finally
        {
            process.Dispose();
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _gate.WaitAsync();
        try
        {
            if (_stdin is not null)
            {
                try
                {
                    _stdin.Close();
                }
                catch (IOException)
                {
                    // The worker may already be gone.
                }
            }

            var process = _process;
            if (process is not null && !process.HasExited)
            {
                try
                {
                    await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token);
                }
                catch (OperationCanceledException)
                {
                    // Fall through to KillWorker.
                }
            }

            KillWorker();
            if (_readTask is not null)
            {
                try
                {
                    await _readTask.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
                {
                    _logger.LogDebug(ex, "CLIPS stdout loop did not stop before shutdown.");
                }
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}

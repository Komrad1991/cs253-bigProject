#Requires -Version 5.1
<#
.SYNOPSIS
    Сборка, тесты и запуск IT Support Assistant (MCP-сервер + Hermes Agent).

.DESCRIPTION
    Скрипт последовательно:
      1. проверяет окружение и при необходимости создаёт ClipsEngine\.venv;
      2. собирает решение в конфигурации Release;
      3. запускает тесты CLIPS (Python) и .NET (xUnit);
      4. публикует MCP-сервер в dist\ItSupportMcp;
      5. запускает приложение:
           polling (по умолчанию) — настраивает MCP в Hermes, проверяет
               подключение и запускает бота и Telegram Mini App;
           mcp — запускает опубликованный MCP-сервер по stdio как отдельный
               процесс (stdout занят JSON-RPC).

    При ошибке сборки или тестов запуск не выполняется.

.PARAMETER Mode
    polling — бот и мини-приложение «Заявки» (по умолчанию).
    hermes — прежний Hermes Gateway.
    mcp    — запуск только MCP-сервера по stdio.

.PARAMETER SkipTests
    Пропустить тесты (для быстрого перезапуска; по умолчанию тесты обязательны).

.PARAMETER SkipHermesSetup
    Не запускать scripts\setup_hermes.py (использовать уже настроенный Hermes).

.PARAMETER SkipLaunch
    Только собрать, опубликовать и прогнать тесты, не запуская приложение.

.EXAMPLE
    .\start.ps1
    Сборка, тесты, публикация и запуск бота и мини-приложения.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\start.ps1 -SkipLaunch
    Только сборка, тесты и публикация (например, для CI).

.EXAMPLE
    .\start.ps1 -Mode mcp
    Сборка, тесты, публикация и запуск MCP-сервера по stdio.
#>
[CmdletBinding()]
param(
    [ValidateSet('polling', 'hermes', 'mcp')]
    [string]$Mode = 'polling',

    [switch]$SkipTests,

    [switch]$SkipHermesSetup,

    [switch]$SkipLaunch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

try {
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    [Console]::OutputEncoding = $utf8
    $OutputEncoding = $utf8
}
catch {
    # Перенаправленный вывод может не иметь консоли — это не критично.
}

$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location -LiteralPath $RepoRoot

$isWindows = ([System.Environment]::OSVersion.Platform -eq [System.PlatformID]::Win32NT)
$slnx = Join-Path $RepoRoot 'cs253-bigProject.slnx'
$project = Join-Path $RepoRoot 'cs253-bigProject\cs253-bigProject.csproj'
$envFile = Join-Path $RepoRoot '.env'
$publishDir = Join-Path $RepoRoot 'dist\ItSupportMcp'
$exeName = if ($isWindows) { 'TelegramMailMcp.exe' } else { 'TelegramMailMcp' }
$publishedExe = Join-Path $publishDir $exeName

function Write-Step {
    param([Parameter(Mandatory = $true)][string]$Text)
    Write-Host ''
    Write-Host "=== $Text ===" -ForegroundColor Cyan
}

function Write-Warn {
    param([Parameter(Mandatory = $true)][string]$Text)
    Write-Host "  ПРЕДУПРЕЖДЕНИЕ: $Text" -ForegroundColor Yellow
}

function Invoke-Native {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$Arguments = @()
    )
    Write-Host "  > $FilePath $($Arguments -join ' ')" -ForegroundColor DarkGray
    & $FilePath @Arguments
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        throw "Команда '$FilePath' завершилась с кодом $code."
    }
}

function Get-DotEnvValue {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Name
    )
    if (-not (Test-Path -LiteralPath $Path)) {
        return $null
    }

    $pattern = '^\s*(?:export\s+)?' + [Regex]::Escape($Name) + '\s*=(.*)$'
    foreach ($line in [System.IO.File]::ReadAllLines($Path)) {
        if ($line -match $pattern) {
            $value = $Matches[1].Trim()
            if ($value.Length -ge 2 -and (
                    ($value.StartsWith('"') -and $value.EndsWith('"')) -or
                    ($value.StartsWith("'") -and $value.EndsWith("'")))) {
                $value = $value.Substring(1, $value.Length - 2)
            }
            return $value
        }
    }
    return $null
}

function Resolve-VenvPython {
    $scripts = if ($isWindows) { 'Scripts' } else { 'bin' }
    $candidate = Join-Path $RepoRoot "ClipsEngine\.venv\$scripts\python.exe"
    if (-not (Test-Path -LiteralPath $candidate)) {
        $candidate = Join-Path $RepoRoot "ClipsEngine\.venv\$scripts\python"
    }
    if (-not (Test-Path -LiteralPath $candidate)) {
        $shared = Join-Path $RepoRoot ".venv\$scripts\python.exe"
        if (Test-Path -LiteralPath $shared) {
            & $shared -c 'import clips' 2>$null
            if ($LASTEXITCODE -eq 0) { return $shared }
        }
    }
    return $candidate
}

function Ensure-ClipsEnvironment {
    $venvDir = Join-Path $RepoRoot 'ClipsEngine\.venv'
    $venvPython = Resolve-VenvPython

    if (-not (Test-Path -LiteralPath $venvPython)) {
        Write-Warn 'Виртуальное окружение ClipsEngine\.venv не найдено — создаю (нужен Python 3.11 x64).'
        $created = $false

        $py = Get-Command py -ErrorAction SilentlyContinue
        if ($null -ne $py) {
            & $py.Source -3.11 -m venv $venvDir
            $created = ($LASTEXITCODE -eq 0)
        }

        if (-not $created) {
            foreach ($name in @('python3.11', 'python3', 'python')) {
                $cmd = Get-Command $name -ErrorAction SilentlyContinue
                if ($null -eq $cmd) {
                    continue
                }
                & $cmd.Source -m venv $venvDir
                if ($LASTEXITCODE -eq 0) {
                    $created = $true
                    break
                }
            }
        }

        if (-not $created) {
            throw 'Не удалось создать ClipsEngine\.venv. Установите Python 3.11 x64 и повторите запуск.'
        }
        $venvPython = Resolve-VenvPython
    }

    & $venvPython -c 'import clips'
    if ($LASTEXITCODE -ne 0) {
        Write-Host '  В окружении нет clipspy — устанавливаю зависимости из ClipsEngine\requirements.txt.' -ForegroundColor DarkGray
        Invoke-Native -FilePath $venvPython -Arguments @(
            '-m', 'pip', 'install', '--disable-pip-version-check',
            '-r', (Join-Path $RepoRoot 'ClipsEngine\requirements.txt')
        )
    }

    return $venvPython
}

function Invoke-PythonTests {
    param([Parameter(Mandatory = $true)][string]$Python)
    Write-Host "  > $Python -m unittest discover -s ClipsEngine\tests -v" -ForegroundColor DarkGray
    # unittest пишет прогресс в stderr; при ErrorActionPreference=Stop
    # перенаправление stderr в PowerShell 5.1 может стать завершающей ошибкой.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $Python -X utf8 -m unittest discover -s ClipsEngine\tests -v 2>&1 | ForEach-Object {
            if ($_ -is [System.Management.Automation.ErrorRecord]) {
                Write-Host "  $($_.Exception.Message)"
            }
            else {
                Write-Host "  $_"
            }
        }
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previous
    }

    if ($code -ne 0) {
        throw "Тесты CLIPS завершились с кодом $code."
    }
}

function Get-BlockingPublishedProcesses {
    $result = @()
    $prefix = $publishDir.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    foreach ($process in @(Get-Process -Name 'TelegramMailMcp' -ErrorAction SilentlyContinue)) {
        try {
            $path = $process.Path
        }
        catch {
            continue
        }
        if ($null -ne $path -and $path.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            $result += $process
        }
    }
    return $result
}

function Get-CapturedOutput {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$Arguments = @()
    )
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $FilePath @Arguments 2>&1 | Out-String
    }
    catch {
        $output = ''
    }
    finally {
        $ErrorActionPreference = $previous
    }
    return $output
}

function Test-PlaceholderToken {
    param([string]$Token)
    if ([string]::IsNullOrWhiteSpace($Token)) {
        return $true
    }
    return ($Token -match 'replace_with|your_bot_token|123456789:')
}

function Start-TelegramAssistant {
    $hermesCommand = Get-Command hermes -ErrorAction SilentlyContinue
    $localHermes = Join-Path $RepoRoot '.pulse\agent314\Scripts\hermes.exe'
    $localHome = Join-Path $RepoRoot 'artifacts\pulse-home'
    if (($Mode -eq 'polling' -or $null -eq $hermesCommand) -and (Test-Path -LiteralPath $localHermes)) {
        $hermesCommand = Get-Command $localHermes
        if (-not $env:HERMES_HOME -and (Test-Path (Join-Path $localHome 'config.yaml'))) {
            $env:HERMES_HOME = $localHome
            $SkipHermesSetup = $true
        }
    }
    $env:PYTHONUTF8 = '1'
    if ($null -eq $hermesCommand) {
        throw 'Команда hermes не найдена. Установите Hermes Agent, выполните scripts\setup_hermes.py и hermes model. Для запуска только MCP-сервера используйте -Mode mcp.'
    }

    $token = Get-DotEnvValue -Path $envFile -Name 'TELEGRAM_BOT_TOKEN'
    if (Test-PlaceholderToken -Token $token) {
        throw 'В .env не задан настоящий TELEGRAM_BOT_TOKEN. Заполните .env (токен от @BotFather) и повторите запуск. Для запуска без Telegram используйте -Mode mcp.'
    }

    if (-not $SkipHermesSetup) {
        Write-Step 'Настройка подключения Hermes к MCP-серверу'
        $setupArgs = @((Join-Path $RepoRoot 'scripts\setup_hermes.py'))
        if ($Mode -eq 'polling') { $setupArgs += '--skip-telegram-env' }
        Invoke-Native -FilePath $venvPython -Arguments $setupArgs
    }
    else {
        Write-Warn 'Настройка Hermes пропущена (-SkipHermesSetup); используется существующая конфигурация.'
    }

    Write-Step 'Проверка: Hermes видит MCP-сервер'
    $previousAutomation = $env:AUTOMATION_ENABLED
    try {
        $env:AUTOMATION_ENABLED = 'false'
        if ($hermesCommand.Source -eq $localHermes) {
            # Pulse's bundled CLI needs the stdio SDK loaded before its dependency probe.
            $python = Join-Path (Split-Path $localHermes) 'python.exe'
            Invoke-Native -FilePath $python -Arguments @(
                '-c', 'import mcp.client.stdio; from hermes_cli.main import main; main()', 'mcp', 'test', 'it_support'
            )
        }
        else {
            Invoke-Native -FilePath $hermesCommand.Source -Arguments @('mcp', 'test', 'it_support')
        }
    }
    finally {
        $env:AUTOMATION_ENABLED = $previousAutomation
    }

    Write-Step 'Проверка готовности Hermes'
    $statusText = Get-CapturedOutput -FilePath $hermesCommand.Source -Arguments @('status')
    if ($statusText -match 'Providers:\s*none connected' -or $statusText -match 'Model:\s*\(not set\)') {
        Write-Warn 'В Hermes не подключён LLM-провайдер или не выбрана модель. Бот не сможет отвечать, пока вы не выполните "hermes model" в другом терминале и не перезапустите start.ps1.'
    }

    $supportChat = Get-DotEnvValue -Path $envFile -Name 'SUPPORT_TELEGRAM_CHAT_ID'
    if ([string]::IsNullOrWhiteSpace($supportChat)) {
        Write-Warn 'SUPPORT_TELEGRAM_CHAT_ID не задан в .env: уведомления ответственным и ежедневный отчёт отправляться не будут.'
    }

    if ($Mode -eq 'polling') {
        $env:HERMES_EXE = $hermesCommand.Source
        Write-Step 'Запуск бота и мини-приложения «Заявки». Ctrl+C — остановить'
        Invoke-Native -FilePath $venvPython -Arguments @(
            '-X', 'utf8', (Join-Path $RepoRoot 'scripts\pulse_start.py')
        )
        return
    }

    $hermesEnvPath = (Get-CapturedOutput -FilePath $hermesCommand.Source -Arguments @('config', 'env-path')).Trim()
    if ([string]::IsNullOrWhiteSpace($hermesEnvPath) -or -not (Test-Path -LiteralPath $hermesEnvPath)) {
        if ($isWindows -and -not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
            $hermesEnvPath = Join-Path $env:LOCALAPPDATA 'hermes\.env'
        }
        else {
            $hermesEnvPath = Join-Path $HOME '.hermes\.env'
        }
    }
    $allowedUsers = Get-DotEnvValue -Path $hermesEnvPath -Name 'TELEGRAM_ALLOWED_USERS'
    if ([string]::IsNullOrWhiteSpace($allowedUsers)) {
        Write-Warn "В $hermesEnvPath не задан TELEGRAM_ALLOWED_USERS. Укажите свой числовой Telegram user id, иначе Hermes применит pairing/allowlist и будет отклонять незнакомые сообщения."
    }

    if ($SkipLaunch) {
        return
    }

    Write-Host ''
    Write-Host 'Запуск Hermes Gateway (Telegram long polling). Ctrl+C — остановить.' -ForegroundColor Green
    Write-Host ''
    & $hermesCommand.Source gateway run
    $gatewayExit = $LASTEXITCODE
    if ($gatewayExit -ne 0) {
        Write-Warn "Hermes Gateway завершился с кодом $gatewayExit."
    }
    exit $gatewayExit
}

try {
    Write-Host 'IT Support Assistant: сборка, тесты и запуск' -ForegroundColor Green
    Write-Host "Каталог проекта: $RepoRoot"
    Write-Host "Режим запуска:   $Mode"

    Write-Step 'Проверка окружения'
    if ($null -eq (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'Команда dotnet не найдена. Установите .NET SDK 11 или новее.'
    }
    $sdkVersion = & dotnet --version
    if ($LASTEXITCODE -ne 0 -or $sdkVersion -notmatch '^(\d+)\.' -or [int]$Matches[1] -lt 11) {
        throw "Для net11.0 нужен .NET SDK 11 или новее. Обнаружен $sdkVersion."
    }
    if (-not (Test-Path -LiteralPath $slnx)) {
        throw "Не найдено решение: $slnx"
    }

    $venvPython = Ensure-ClipsEnvironment
    Write-Host "  Python CLIPS: $venvPython" -ForegroundColor DarkGray

    if (-not (Test-Path -LiteralPath $envFile)) {
        Copy-Item -LiteralPath (Join-Path $RepoRoot '.env.example') -Destination $envFile
        Write-Warn 'Файл .env отсутствовал и создан из .env.example. Заполните TELEGRAM_BOT_TOKEN, SUPPORT_TELEGRAM_CHAT_ID и остальные настройки.'
    }

    $blocking = @(Get-BlockingPublishedProcesses)
    if ($blocking.Count -gt 0) {
        $ids = ($blocking | ForEach-Object { $_.Id }) -join ', '
        throw "Опубликованный MCP-сервер уже запущен (PID: $ids). Остановите Hermes Gateway командой 'hermes gateway stop' или завершите эти процессы, затем повторите запуск."
    }

    Write-Step 'Сборка проекта (Release)'
    Invoke-Native -FilePath 'dotnet' -Arguments @('build', $slnx, '-c', 'Release', '-v', 'minimal')

    if ($SkipTests) {
        Write-Step 'Тесты пропущены (-SkipTests)'
        Write-Warn 'Тесты не запускались по явному запросу.'
    }
    else {
        Write-Step 'Тесты CLIPS (Python + clipspy)'
        Invoke-PythonTests -Python $venvPython

        Write-Step 'Тесты .NET (xUnit: MCP-сервисы, SQLite, CLIPS, Telegram-двойник, автоматизация)'
        $previousPython = $env:CLIPS_PYTHON_PATH
        try {
            if (-not $previousPython) { $env:CLIPS_PYTHON_PATH = $venvPython }
            Invoke-Native -FilePath 'dotnet' -Arguments @('test', $slnx, '-c', 'Release', '--no-build', '-v', 'minimal')
        }
        finally {
            $env:CLIPS_PYTHON_PATH = $previousPython
        }
    }

    if ($Mode -eq 'polling') {
        Write-Step 'Сборка интерфейса и сервера Telegram Mini App'
        & (Join-Path $RepoRoot 'TelegramMiniApp\start.ps1') -Mode build
    }

    Write-Step 'Публикация MCP-сервера'
    Invoke-Native -FilePath 'dotnet' -Arguments @(
        'publish', $project, '-c', 'Release', '--no-build', '-o', $publishDir, '-v', 'minimal'
    )
    if (-not (Test-Path -LiteralPath $publishedExe)) {
        throw "После публикации не найден исполняемый файл: $publishedExe"
    }
    Write-Host "  Опубликовано: $publishedExe" -ForegroundColor DarkGray

    if ($SkipLaunch) {
        Write-Host ''
        Write-Host 'ГОТОВО: сборка, тесты и публикация выполнены. Запуск приложения пропущен (-SkipLaunch).' -ForegroundColor Green
        exit 0
    }

    if ($Mode -eq 'mcp') {
        Write-Host ''
        Write-Host 'Запуск MCP-сервера по stdio. stdout зарезервирован под JSON-RPC, журналы — в stderr. Ctrl+C — остановить.' -ForegroundColor Green
        Write-Host ''
        & $publishedExe --env-file $envFile
        exit $LASTEXITCODE
    }

    Write-Host ''
    Write-Host 'ГОТОВО: сборка, тесты и публикация успешно выполнены.' -ForegroundColor Green
    Start-TelegramAssistant
}
catch {
    Write-Host ''
    Write-Host "ОШИБКА: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

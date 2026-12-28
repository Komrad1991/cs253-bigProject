#!/usr/bin/env bash
#
# check_linux.sh — диагностика окружения для запуска IT Support Assistant
# на Linux/macOS. Скрипт ничего не устанавливает и не меняет: он только
# проверяет предварительные условия и коротко проверяет CLIPS-воркер.
#
# Использование:
#   bash scripts/check_linux.sh
#
# Коды возврата:
#   0 — всё готово (предупреждения допустимы);
#   1 — не выполнены обязательные условия, см. строки FAIL.

set -uo pipefail

REPO_ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT" || exit 1

if [[ -t 1 ]]; then
    C_RESET=$'\033[0m'
    C_GREEN=$'\033[32m'
    C_RED=$'\033[31m'
    C_YELLOW=$'\033[33m'
    C_CYAN=$'\033[36m'
    C_GRAY=$'\033[90m'
else
    C_RESET='' C_GREEN='' C_RED='' C_YELLOW='' C_CYAN='' C_GRAY=''
fi

FAILURES=0
WARNINGS=0

section() {
    printf '\n%s=== %s ===%s\n' "$C_CYAN" "$1" "$C_RESET"
}

ok() {
    printf '  %sOK%s   %s\n' "$C_GREEN" "$C_RESET" "$1"
}

warn() {
    WARNINGS=$((WARNINGS + 1))
    printf '  %sWARN%s %s\n' "$C_YELLOW" "$C_RESET" "$1"
}

fail() {
    FAILURES=$((FAILURES + 1))
    printf '  %sFAIL%s %s\n' "$C_RED" "$C_RESET" "$1"
}

info() {
    printf '  %s     %s%s\n' "$C_GRAY" "$1" "$C_RESET"
}

version_at_least() {
    # version_at_least <actual> <required>: сравнивает major.minor.
    local actual_major actual_minor required_major required_minor
    actual_major="${1%%.*}"
    actual_minor="${1#*.}"
    actual_minor="${actual_minor%%.*}"
    required_major="${2%%.*}"
    required_minor="${2#*.}"
    required_minor="${required_minor%%.*}"
    [[ "$actual_major" =~ ^[0-9]+$ ]] || return 1
    [[ "$actual_minor" =~ ^[0-9]+$ ]] || actual_minor=0
    (( actual_major > required_major )) && return 0
    (( actual_major == required_major && actual_minor >= required_minor ))
}

printf '%sIT Support Assistant: проверка окружения Linux/macOS%s\n' "$C_CYAN" "$C_RESET"
info "uname:    $(uname -srm 2>/dev/null || echo неизвестно)"
if [[ -f /etc/os-release ]]; then
    info "система:  $(. /etc/os-release 2>/dev/null && echo "${PRETTY_NAME:-неизвестно}")"
fi
info "проект:   $REPO_ROOT"

section 'файлы проекта'
for path in \
    "cs253-bigProject.slnx" \
    "cs253-bigProject/cs253-bigProject.csproj" \
    "ClipsEngine/clips_worker.py" \
    "ClipsEngine/requirements.txt" \
    "ClipsEngine/rules/templates.clp" \
    "scripts/pulse_start.py" \
    "miniapp/index.html" \
    "miniapp/admin.html" \
    "miniapp/desk-login.html" \
    "miniapp/style.css" \
    "frontend/package-lock.json" \
    "TelegramMiniApp/TelegramMiniApp.csproj" \
    "scripts/setup_hermes.py" \
    "start.sh"; do
    if [[ -f "$REPO_ROOT/$path" ]]; then
        ok "$path"
    else
        fail "не найден $path"
    fi
done

section '.NET SDK'
if ! command -v dotnet >/dev/null 2>&1; then
    fail 'команда dotnet не найдена. Установите .NET SDK 11: https://dotnet.microsoft.com/download'
else
    dotnet_version="$(dotnet --version 2>/dev/null | tr -d '\r\n ')"
    if version_at_least "$dotnet_version" "11.0"; then
        ok "dotnet $dotnet_version"
    else
        fail "нужен .NET SDK 11+, найден '$dotnet_version'"
    fi
    runtimes="$(dotnet --list-runtimes 2>/dev/null)"
    for runtime in Microsoft.NETCore.App Microsoft.AspNetCore.App; do
        if grep -Fq "$runtime 11." <<< "$runtimes"; then
            ok "$runtime 11 найден"
        else
            fail "Не найден $runtime 11. Установите .NET SDK 11."
        fi
    done
fi

section 'Python и clipspy'
PYTHON_CANDIDATE=''
for candidate in \
    "$REPO_ROOT/ClipsEngine/.venv/bin/python3" \
    "$REPO_ROOT/ClipsEngine/.venv/bin/python" \
    "$(command -v python3.11 || true)" \
    "$(command -v python3 || true)" \
    "$(command -v python || true)"; do
    if [[ -n "$candidate" && -x "$candidate" ]] && "$candidate" -c 'import os, sys; sys.exit(0 if os.name == "posix" else 1)' >/dev/null 2>&1; then
        PYTHON_CANDIDATE="$candidate"
        break
    fi
done

if [[ -z "$PYTHON_CANDIDATE" ]]; then
    fail 'Python 3 не найден. Установите python3 с модулем venv (например: apt install python3 python3-venv).'
else
    python_version="$("$PYTHON_CANDIDATE" -c 'import sys; print("%d.%d" % sys.version_info[:2])' 2>/dev/null)"
    if version_at_least "$python_version" "3.9"; then
        ok "Python $python_version ($PYTHON_CANDIDATE)"
    else
        fail "clipspy требует Python 3.9+, найден $python_version ($PYTHON_CANDIDATE)"
    fi

    if [[ "$PYTHON_CANDIDATE" == *"/.venv/"* ]]; then
        ok 'используется виртуальное окружение ClipsEngine/.venv'
    elif "$PYTHON_CANDIDATE" -m venv --help >/dev/null 2>&1; then
        ok 'модуль venv доступен — start.sh сможет создать ClipsEngine/.venv'
    else
        warn 'модуль venv недоступен; установите пакет python3-venv или задайте CLIPS_PYTHON_PATH'
    fi

    # Общий с Windows репозиторий (WSL, /mnt/c): .venv принадлежит Windows.
    if [[ -e "$REPO_ROOT/ClipsEngine/.venv/Scripts/python.exe" ]]; then
        warn 'ClipsEngine/.venv создан под Windows — здесь он непригоден; start.sh создаст окружение в ~/.cache/cs253-venv (или в CLIPS_VENV_DIR), не изменяя .venv'
    fi

    if "$PYTHON_CANDIDATE" -c 'import clips' >/dev/null 2>&1; then
        clips_version="$("$PYTHON_CANDIDATE" -c 'import clips; print(getattr(clips, "__version__", "unknown"))' 2>/dev/null)"
        ok "clipspy загружается (версия ${clips_version:-unknown})"
    else
        warn 'модуль clips не установлен — выполните: ./start.sh (создаст .venv) или pip install -r ClipsEngine/requirements.txt'
    fi
fi

section 'CLIPS-воркер'
if [[ -n "$PYTHON_CANDIDATE" && -f "$REPO_ROOT/ClipsEngine/clips_worker.py" ]]; then
    worker_output="$(printf '%s\n' '{"id":"check","method":"ping"}' \
        | "$PYTHON_CANDIDATE" -X utf8 "$REPO_ROOT/ClipsEngine/clips_worker.py" --rules "$REPO_ROOT/ClipsEngine/rules" 2>&1 || true)"
    if [[ "$worker_output" == *'"ready"'* ]]; then
        ok 'воркер загрузил правила и ответил на ping'
        if [[ "$worker_output" == *'"pong": true'* || "$worker_output" == *'"pong":true'* ]]; then
            ok 'протокол JSON Lines работает'
        else
            warn 'воркер запустился, но ответ на ping не получен'
        fi
    else
        fail 'воркер не запустился:'
        printf '%s\n' "$worker_output" | sed 's/^/       /'
    fi
else
    fail 'проверка воркера невозможна: нет Python или ClipsEngine/clips_worker.py'
fi

section 'Telegram Mini App'
if command -v node >/dev/null && version_at_least "$(node -p process.versions.node)" 22.12; then
    ok "Node.js $(node -v)"
else
    fail 'Для сборки интерфейса нужен Node.js 22.12+'
fi
for tool in npm ssh ssh-keygen; do
    if command -v "$tool" >/dev/null; then
        ok "$tool найден"
    else
        fail "Не найдена команда $tool"
    fi
done

section 'конфигурация и Hermes'
if [[ -f "$REPO_ROOT/.env" ]]; then
    ok '.env найден'
    if grep -qE '^[[:space:]]*TELEGRAM_BOT_TOKEN=[^[:space:]]' "$REPO_ROOT/.env" 2>/dev/null; then
        ok 'TELEGRAM_BOT_TOKEN задан (значение не выводится)'
    else
        warn 'TELEGRAM_BOT_TOKEN пуст: Telegram-инструменты вернут понятную ошибку'
    fi
else
    warn '.env отсутствует — start.sh создаст его из .env.example'
fi

if command -v hermes >/dev/null 2>&1; then
    ok "Hermes Agent найден: $(command -v hermes)"
else
    warn 'Hermes Agent не установлен — доступен только режим ./start.sh --mode mcp'
fi

if [[ -x "$REPO_ROOT/dist/ItSupportMcp/TelegramMailMcp" ]]; then
    ok 'опубликованный MCP-сервер: dist/ItSupportMcp/TelegramMailMcp'
else
    info 'MCP-сервер ещё не опубликован — его создаст ./start.sh'
fi

printf '\n'
if (( FAILURES > 0 )); then
    printf '%sИТОГ: %d ошибок, %d предупреждений — окружение не готово.%s\n' "$C_RED" "$FAILURES" "$WARNINGS" "$C_RESET"
    exit 1
fi

printf '%sИТОГ: окружение готово (%d предупреждений). Запуск: ./start.sh%s\n' "$C_GREEN" "$WARNINGS" "$C_RESET"

#!/usr/bin/env bash
#
# start.sh — сборка, тесты и запуск IT Support Assistant на Linux/macOS.
#
# Последовательность (как в start.ps1):
#   1. проверяет окружение и при необходимости создаёт ClipsEngine/.venv;
#   2. собирает решение в конфигурации Release;
#   3. запускает тесты CLIPS (Python) и .NET (xUnit);
#   4. публикует MCP-сервер в dist/ItSupportMcp;
#   5. запускает приложение:
#        polling (по умолчанию) — настраивает MCP в Hermes, проверяет
#            подключение и запускает бота и Telegram Mini App;
#        mcp — запускает опубликованный MCP-сервер по stdio как отдельный
#            процесс (stdout занят JSON-RPC).
#
# При ошибке сборки или тестов запуск не выполняется.
#
# Использование:
#   ./start.sh                          # сборка, тесты, публикация, бот и Mini App
#   ./start.sh --mode hermes            # прежний Hermes Gateway
#   ./start.sh --mode mcp               # запуск только MCP-сервера по stdio
#   ./start.sh --skip-launch            # только сборка, тесты и публикация (CI)
#   ./start.sh --skip-tests             # быстрый перезапуск без тестов
#   ./start.sh --skip-hermes-setup      # не вызывать scripts/setup_hermes.py
#   ./start.sh --help
#
# Переменные окружения (необязательно):
#   CLIPS_PYTHON_PATH — готовый интерпретатор с clipspy (venv не создаётся);
#   CLIPS_VENV_DIR    — куда создавать виртуальное окружение. По умолчанию
#                       ClipsEngine/.venv, а если там лежит venv от Windows
#                       (общий каталог с WSL), используется ~/.cache/cs253-venv.

set -euo pipefail

REPO_ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
cd "$REPO_ROOT"

MODE="polling"
SKIP_TESTS=0
SKIP_HERMES_SETUP=0
SKIP_LAUNCH=0

SLNX="$REPO_ROOT/cs253-bigProject.slnx"
PROJECT="$REPO_ROOT/cs253-bigProject/cs253-bigProject.csproj"
ENV_FILE="$REPO_ROOT/.env"
ENV_EXAMPLE="$REPO_ROOT/.env.example"
PUBLISH_DIR="$REPO_ROOT/dist/ItSupportMcp"
PUBLISHED_EXE="$PUBLISH_DIR/TelegramMailMcp"
REPO_VENV_DIR="$REPO_ROOT/ClipsEngine/.venv"
VENV_DIR="$REPO_VENV_DIR"
VENV_PYTHON=""
HERMES_ENV_PATH=""

usage() {
    sed -n '2,30p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --mode)
            [[ $# -ge 2 ]] || { echo 'Укажите режим после --mode.' >&2; exit 2; }
            MODE="$2"
            shift 2
            ;;
        --mode=*)
            MODE="${1#*=}"
            shift
            ;;
        --skip-tests)
            SKIP_TESTS=1
            shift
            ;;
        --skip-hermes-setup)
            SKIP_HERMES_SETUP=1
            shift
            ;;
        --skip-launch)
            SKIP_LAUNCH=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Неизвестный параметр: $1" >&2
            echo "Запустите './start.sh --help'." >&2
            exit 2
            ;;
    esac
done

if [[ "$MODE" != "polling" && "$MODE" != "hermes" && "$MODE" != "mcp" ]]; then
    echo "ОШИБКА: --mode принимает значения polling, hermes или mcp (получено: '$MODE')." >&2
    exit 2
fi

if [[ -t 1 ]]; then
    C_RESET=$'\033[0m'
    C_CYAN=$'\033[36m'
    C_GREEN=$'\033[32m'
    C_RED=$'\033[31m'
    C_YELLOW=$'\033[33m'
    C_GRAY=$'\033[90m'
else
    C_RESET='' C_CYAN='' C_GREEN='' C_RED='' C_YELLOW='' C_GRAY=''
fi

step() {
    printf '\n%s=== %s ===%s\n' "$C_CYAN" "$1" "$C_RESET"
}

warn() {
    printf '  %sПРЕДУПРЕЖДЕНИЕ: %s%s\n' "$C_YELLOW" "$1" "$C_RESET"
}

die() {
    printf '\n%sОШИБКА: %s%s\n' "$C_RED" "$1" "$C_RESET" >&2
    exit 1
}

run() {
    printf '  %s> %s%s\n' "$C_GRAY" "$*" "$C_RESET"
    "$@"
}

# Значение переменной из .env без запуска подоболочки, которая изменила бы
# глобальные переменные. Пустое имя/файл не являются ошибкой.
dotenv_get() {
    local file="$1"
    local name="$2"
    local line value
    [[ -f "$file" ]] || return 0

    while IFS= read -r line || [[ -n "$line" ]]; do
        line="${line%$'\r'}"
        if [[ "$line" =~ ^[[:space:]]*(export[[:space:]]+)?${name}[[:space:]]*=(.*)$ ]]; then
            value="${BASH_REMATCH[2]}"
            value="${value#"${value%%[![:space:]]*}"}"
            value="${value%"${value##*[![:space:]]}"}"
            if [[ ${#value} -ge 2 ]]; then
                if [[ "$value" == \"*\" || "$value" == \'*\' ]]; then
                    value="${value:1:${#value}-2}"
                fi
            fi
            printf '%s' "$value"
            return 0
        fi
    done < "$file"
}

is_placeholder_token() {
    local token="${1:-}"
    [[ -z "$token" || "$token" =~ replace_with|your_bot_token|123456789: ]]
}

# Возвращает рабочий интерпретатор внутри каталога venv. Нужен именно
# нативный для этой ОС python: в WSL windows-venv формально запускается через
# interop, но путями и процессами управляет уже другая ОС.
find_venv_python() {
    local dir="$1"
    local candidate
    for candidate in \
        "$dir/bin/python3" \
        "$dir/bin/python" \
        "$dir/Scripts/python.exe"; do
        if [[ -x "$candidate" ]] && "$candidate" -c 'import os, sys; sys.exit(0 if os.name == "posix" else 1)' >/dev/null 2>&1; then
            printf '%s' "$candidate"
            return 0
        fi
    done
    return 1
}

# Выбирает каталог окружения до его создания или проверки.
resolve_venv_dir() {
    if [[ -n "${CLIPS_PYTHON_PATH:-}" ]]; then
        VENV_PYTHON="$CLIPS_PYTHON_PATH"
        return 0
    fi

    if [[ -n "${CLIPS_VENV_DIR:-}" ]]; then
        case "$CLIPS_VENV_DIR" in
            /*) VENV_DIR="$CLIPS_VENV_DIR" ;;
            *) VENV_DIR="$REPO_ROOT/$CLIPS_VENV_DIR" ;;
        esac
        return 0
    fi

    # Общий с Windows каталог (например, репозиторий на /mnt/c в WSL):
    # ClipsEngine/.venv принадлежит Windows, поэтому не трогаем его.
    if [[ -e "$REPO_VENV_DIR/Scripts/python.exe" ]] && ! find_venv_python "$REPO_VENV_DIR" >/dev/null; then
        VENV_DIR="${XDG_CACHE_HOME:-$HOME/.cache}/cs253-venv"
        warn "ClipsEngine/.venv создан другой ОС (Windows) — используется $VENV_DIR, каталог ClipsEngine/.venv не изменяется."
    fi
}

ensure_clips_environment() {
    if [[ -n "$VENV_PYTHON" ]]; then
        if ! "$VENV_PYTHON" -c 'import clips' >/dev/null 2>&1; then
            die "В CLIPS_PYTHON_PATH ($VENV_PYTHON) нет clipspy. Установите его или уберите переменную, чтобы start.sh создал окружение."
        fi
        export CLIPS_PYTHON_PATH="$VENV_PYTHON"
        return 0
    fi

    if ! VENV_PYTHON="$(find_venv_python "$VENV_DIR")"; then
        warn "Виртуальное окружение $VENV_DIR не найдено — создаю (нужен Python 3.9+)."
        local created=0 bootstrap
        for bootstrap in python3.11 python3.12 python3 python; do
            command -v "$bootstrap" >/dev/null 2>&1 || continue
            printf '  %s> %s -m venv %s%s\n' "$C_GRAY" "$bootstrap" "$VENV_DIR" "$C_RESET"
            mkdir -p "$(dirname "$VENV_DIR")"
            if "$bootstrap" -m venv "$VENV_DIR" 2>/dev/null; then
                created=1
                break
            fi
        done

        if [[ "$created" -ne 1 ]]; then
            die "Не удалось создать $VENV_DIR. Установите Python 3.9+ с модулем venv (python3-venv) и повторите запуск."
        fi
        if ! VENV_PYTHON="$(find_venv_python "$VENV_DIR")"; then
            die "Каталог $VENV_DIR создан, но интерпретатор не запускается. Проверьте установку python3-venv."
        fi
    fi

    if ! "$VENV_PYTHON" -c 'import clips' >/dev/null 2>&1; then
        printf '  %sВ окружении нет clipspy — устанавливаю зависимости из ClipsEngine/requirements.txt.%s\n' "$C_GRAY" "$C_RESET"
        run "$VENV_PYTHON" -m pip install --disable-pip-version-check -r "$REPO_ROOT/ClipsEngine/requirements.txt"
    fi

    # Экспорт нужен, чтобы MCP-сервер и xUnit-тесты взяли тот же интерпретатор,
    # даже если окружение лежит вне ClipsEngine/.venv (например, в WSL).
    export CLIPS_PYTHON_PATH="$VENV_PYTHON"
}

run_python_tests() {
    printf '  %s> %s -m unittest discover -s ClipsEngine/tests -v%s\n' "$C_GRAY" "$VENV_PYTHON" "$C_RESET"
    # unittest пишет прогресс в stderr, поэтому объединяем потоки. Вывод
    # сохраняется, чтобы отличить реальный прогон от пропущенного набора.
    local output status=0
    output="$("$VENV_PYTHON" -X utf8 -m unittest discover -s ClipsEngine/tests -v 2>&1)" || status=$?
    printf '%s\n' "$output" | sed 's/^/  /'
    if [[ "$status" -ne 0 ]]; then
        die "Тесты CLIPS завершились с кодом $status."
    fi
    if [[ "$output" == *"Ran 0 tests"* ]]; then
        die 'Тесты CLIPS не выполнились: unittest пропустил набор. Проверьте CLIPS_PYTHON_PATH и установку clipspy.'
    fi
}

ensure_env_file() {
    if [[ ! -f "$ENV_FILE" ]]; then
        (umask 077; cp "$ENV_EXAMPLE" "$ENV_FILE")
        warn 'Файл .env отсутствовал и создан из .env.example. Заполните TELEGRAM_BOT_TOKEN, SUPPORT_TELEGRAM_CHAT_ID и остальные настройки.'
    fi
}

start_telegram_assistant() {
    local hermes
    hermes="$(command -v hermes || true)"
    if [[ -z "$hermes" ]]; then
        die 'Команда hermes не найдена. Установите Hermes Agent, выполните scripts/setup_hermes.py и hermes model. Для запуска только MCP-сервера используйте --mode mcp.'
    fi

    local token
    token="${TELEGRAM_BOT_TOKEN:-$(dotenv_get "$ENV_FILE" TELEGRAM_BOT_TOKEN)}"
    if is_placeholder_token "$token"; then
        die 'В .env не задан настоящий TELEGRAM_BOT_TOKEN. Заполните .env (токен от @BotFather) и повторите запуск. Для запуска без Telegram используйте --mode mcp.'
    fi

    if [[ "$SKIP_HERMES_SETUP" -eq 0 ]]; then
        step 'Настройка подключения Hermes к MCP-серверу'
        local setup_args=("$REPO_ROOT/scripts/setup_hermes.py")
        if [[ "$MODE" == "polling" ]]; then setup_args+=(--skip-telegram-env); fi
        run "$VENV_PYTHON" "${setup_args[@]}"
    else
        warn 'Настройка Hermes пропущена (--skip-hermes-setup); используется существующая конфигурация.'
    fi

    step 'Проверка: Hermes видит MCP-сервер'
    AUTOMATION_ENABLED=false run "$hermes" mcp test it_support

    step 'Проверка готовности Hermes'
    local status_text
    status_text="$("$hermes" status 2>&1 || true)"
    if [[ "$status_text" == *"Providers: none connected"* || "$status_text" == *"Model: (not set)"* ]]; then
        warn 'В Hermes не подключён LLM-провайдер или не выбрана модель. Бот не сможет отвечать, пока вы не выполните "hermes model" в другом терминале и не перезапустите start.sh.'
    fi

    local support_chat
    support_chat="$(dotenv_get "$ENV_FILE" SUPPORT_TELEGRAM_CHAT_ID)"
    if [[ -z "$support_chat" ]]; then
        warn 'SUPPORT_TELEGRAM_CHAT_ID не задан в .env: уведомления ответственным и ежедневный отчёт отправляться не будут.'
    fi

    if [[ "$MODE" == "polling" ]]; then
        echo 'Запуск бота и мини-приложения «Заявки». Ctrl+C — остановить.'
        export HERMES_EXE="$hermes"
        exec "$VENV_PYTHON" -X utf8 "$REPO_ROOT/scripts/pulse_start.py"
    fi

    HERMES_ENV_PATH="$("$hermes" config env-path 2>/dev/null | tr -d '\r' | tr -d '\n' || true)"
    if [[ -z "$HERMES_ENV_PATH" || ! -f "$HERMES_ENV_PATH" ]]; then
        if [[ -n "${HERMES_HOME:-}" ]]; then
            HERMES_ENV_PATH="$HERMES_HOME/.env"
        else
            HERMES_ENV_PATH="$HOME/.hermes/.env"
        fi
    fi
    if [[ -z "$(dotenv_get "$HERMES_ENV_PATH" TELEGRAM_ALLOWED_USERS)" ]]; then
        warn "В $HERMES_ENV_PATH не задан TELEGRAM_ALLOWED_USERS. Укажите свой числовой Telegram user id, иначе Hermes применит pairing/allowlist и будет отклонять незнакомые сообщения."
    fi

    if [[ "$SKIP_LAUNCH" -eq 1 ]]; then
        return 0
    fi

    printf '\n%sЗапуск Hermes Gateway (Telegram long polling). Ctrl+C — остановить.%s\n\n' "$C_GREEN" "$C_RESET"
    local gateway_exit=0
    "$hermes" gateway run || gateway_exit=$?
    if [[ "$gateway_exit" -ne 0 ]]; then
        warn "Hermes Gateway завершился с кодом $gateway_exit."
    fi
    exit "$gateway_exit"
}

printf '%sIT Support Assistant: сборка, тесты и запуск%s\n' "$C_GREEN" "$C_RESET"
printf 'Каталог проекта: %s\n' "$REPO_ROOT"
printf 'Режим запуска:   %s\n' "$MODE"

step 'Проверка окружения'
if ! command -v dotnet >/dev/null 2>&1; then
    die 'Команда dotnet не найдена. Установите .NET SDK 11 или новее.'
fi
sdk_version="$(dotnet --version)" || die 'Не удалось определить версию .NET SDK.'
if [[ ! "$sdk_version" =~ ^([0-9]+)\. ]] || (( BASH_REMATCH[1] < 11 )); then
    die "Для net11.0 нужен .NET SDK 11 или новее. Обнаружен $sdk_version."
fi
if [[ ! -f "$SLNX" ]]; then
    die "Не найдено решение: $SLNX"
fi

if [[ "$MODE" == "polling" ]]; then
    command -v npm >/dev/null || die 'Установите Node.js 22.12+ и npm для сборки Telegram Mini App.'
    node -e 'const [major, minor] = process.versions.node.split(".").map(Number); process.exit(major > 22 || (major === 22 && minor >= 12) ? 0 : 1)' ||
        die 'Для сборки Telegram Mini App нужен Node.js 22.12 или новее.'
    if [[ "$SKIP_LAUNCH" == 0 ]]; then
        command -v ssh >/dev/null && command -v ssh-keygen >/dev/null ||
            die 'Установите openssh-client для HTTPS-туннеля.'
    fi
fi

resolve_venv_dir
ensure_clips_environment
printf '  %sPython CLIPS: %s%s\n' "$C_GRAY" "$VENV_PYTHON" "$C_RESET"
if [[ "$VENV_DIR" != "$REPO_VENV_DIR" ]]; then
    printf '  %svenv:          %s%s\n' "$C_GRAY" "$VENV_DIR" "$C_RESET"
fi
ensure_env_file

step 'Сборка проекта (Release)'
run dotnet build "$SLNX" -c Release -v minimal

if [[ "$SKIP_TESTS" -eq 1 ]]; then
    step 'Тесты пропущены (--skip-tests)'
    warn 'Тесты не запускались по явному запросу.'
else
    step 'Тесты CLIPS (Python + clipspy)'
    run_python_tests

    step 'Тесты .NET (xUnit: MCP-сервисы, SQLite, CLIPS, Telegram-двойник, автоматизация)'
    run dotnet test "$SLNX" -c Release --no-build -v minimal
fi

if [[ "$MODE" == "polling" ]]; then
    step 'Сборка интерфейса и сервера Telegram Mini App'
    (
        cd "$REPO_ROOT/frontend"
        if [[ ! -x node_modules/.bin/vite || ! -x node_modules/.bin/tsc ||
              package-lock.json -nt node_modules/.package-lock.json ||
              -f node_modules/.bin/vite.cmd ]]; then
            run npm ci --no-audit --no-fund
        fi
        run npm run typecheck
        run npm run build
    )
    run dotnet build "$REPO_ROOT/TelegramMiniApp/TelegramMiniApp.csproj" -c Release -v minimal
fi

step 'Публикация MCP-сервера'
run dotnet publish "$PROJECT" -c Release --no-build -o "$PUBLISH_DIR" -v minimal
if [[ ! -x "$PUBLISHED_EXE" ]]; then
    die "После публикации не найден исполняемый файл: $PUBLISHED_EXE"
fi
printf '  %sОпубликовано: %s%s\n' "$C_GRAY" "$PUBLISHED_EXE" "$C_RESET"

if [[ "$SKIP_LAUNCH" -eq 1 ]]; then
    printf '\n%sГОТОВО: сборка, тесты и публикация выполнены. Запуск приложения пропущен (--skip-launch).%s\n' "$C_GREEN" "$C_RESET"
    exit 0
fi

if [[ "$MODE" == "mcp" ]]; then
    printf '\n%sЗапуск MCP-сервера по stdio. stdout зарезервирован под JSON-RPC, журналы — в stderr. Ctrl+C — остановить.%s\n\n' "$C_GREEN" "$C_RESET"
    set +e
    "$PUBLISHED_EXE" --env-file "$ENV_FILE"
    exit $?
fi

printf '\n%sГОТОВО: сборка, тесты и публикация успешно выполнены.%s\n' "$C_GREEN" "$C_RESET"
start_telegram_assistant

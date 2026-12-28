# IT Support Assistant на базе Hermes, MCP и CLIPS

Учебный проект: Telegram-помощник технической поддержки, который принимает сообщения
на русском языке, регистрирует инциденты, определяет критичность экспертными
правилами CLIPS, хранит данные в SQLite, уведомляет ответственных и формирует отчёты.

Проект вырос из существующего сервера **TelegramMailMcp** (C#, .NET 10, MCP over stdio).
Все девять прежних инструментов Telegram и почты сохранены; сервер расширен моделями
инцидентов, SQLite, CLIPS-воркером и восемью новыми MCP-инструментами.

Подробности:

- [docs/REPORT.md](docs/REPORT.md) — устройство MCP, Hermes, CLIPS, полный цикл обработки, ограничения;
- [docs/DEMO.md](docs/DEMO.md) — три этапа эволюции пайплайна и демонстрационные сценарии;
- [hermes/system_prompt.ru.md](hermes/system_prompt.ru.md) — системный промпт агента;
- [docs/REPORT.md](docs/REPORT.md) также содержит результаты проверки окружения.

## Основной запуск

На Windows откройте **[start.cmd](start.cmd)**, на Linux выполните **`./start.sh`**. Скрипт собирает
бота и мини-приложение «Заявки», проверяет Hermes и запускает локальную модель в LM Studio
для профиля «Пульс». Затем запускает опрос Telegram и веб-сервер на 127.0.0.1:8766,
открывает HTTPS-туннель через tunnelhunt.ru и обновляет кнопку «Заявки» в Telegram.
Когда в окне появится «Готово. Откройте „Заявки“ в чате бота», можно пользоваться ботом.
Оставьте окно открытым. Для остановки нажмите Ctrl+C.

Настройки хранятся в корневом `.env`. Нужны `TELEGRAM_BOT_TOKEN` и `TELEGRAM_ALLOWED_USERS`
(числовые ID отправителей через запятую). В `TELEGRAM_ADMIN_IDS` указываются дежурные
мини-приложения. Адрес `TELEGRAM_MINI_APP_URL` обновляется автоматически.
Перед запуском остановите прежний Telegram Gateway, если он ещё работает на том же токене.

### Если кнопка открывает старый туннель

Отправьте боту в личном чате `/app` или `/start`. Бот возьмёт текущий адрес из
`TELEGRAM_MINI_APP_URL`, пришлёт кнопку «Открыть заявки» и сбросит индивидуальную
настройку меню этого чата до общей. После очередной смены адреса запросите новую кнопку.
Также поддерживается ссылка `https://t.me/USERNAME?start=miniapp`, где USERNAME — имя бота.
Эти команды доступны без доступа к Hermes и не меняют роль в приложении.

### Доступ администратора

В рабочем приложении сервер сверяет ID из подписанных данных Telegram со списком
`TELEGRAM_ADMIN_IDS` в корневом `.env`. Пример для двух дежурных — `TELEGRAM_ADMIN_IDS=123456789,987654321`.
После изменения списка перезапустите приложение. Пустой список закрывает панель для всех.
`TELEGRAM_ALLOWED_USERS` разрешает переписку с ботом и сам по себе административных прав не даёт.

Только администраторы видят кнопку «Администратор», открывают `/desk`, получают общую
очередь и меняют статусы. Обычный пользователь сохраняет доступ к созданию и просмотру
своих заявок. Переключение ролей через `?demo=2` работает только в отдельном локальном
демо с тестовой базой на порту 8765.

### Как обрабатываются сообщения

В режиме `polling` сервер TelegramMailMcp получает по одному обновлению, проверяет ID отправителя
и передаёт новый текст или подпись в отдельный процесс `hermes chat --oneshot --quiet -q`.
Каждый запрос независим, история предыдущих сообщений в запрос не добавляется.
Сервер отправляет ответ в исходный чат через `sendMessage` и сохраняет следующий `offset`
в таблице `Meta` SQLite. Правки, посты каналов, боты и сообщения без текста пропускаются.
Для разрешённого отправителя в группе ответ виден всей группе.
Если Hermes недоступен или не ответил за три минуты, пользователь получает сообщение об ошибке.
Сбой доставки вызывает до трёх попыток отправки без повторного вызова модели, после чего
сервер пишет ошибку в журнал и переходит к следующему обновлению.

Режимы `hermes` и `mcp` оставлены для совместимости и диагностики.
Для отдельного stdio-сервера используйте режим `mcp`. Сам исполняемый файл без флага
`--poll-telegram` работает по stdio, поэтому вызов инструментов из Hermes не запускает второй опрос.

## Архитектура

```text
Telegram (пользователь)
   │  входящее сообщение (long polling)
   ▼
TelegramMailMcp (getUpdates → запрос к Hermes → sendMessage)
   │  hermes chat --oneshot --quiet -q "<текст>"
   ▼
Hermes Agent  ──►  LLM, подключённая через Hermes (провайдер задаётся в Hermes)
   │  понимает текст, извлекает факты, выбирает MCP-инструмент
   │  MCP over stdio (JSON-RPC)
   ▼
TelegramMailMcp (C#, .NET 10) — собственный MCP-сервер
   ├─► ClipsEngine (Python 3.11 + clipspy, JSON Lines) — приоритет, действия, причины
   ├─► SQLite (Data/incidents.db) — инциденты, история статусов, уведомления
   └─► Telegram Bot API (sendMessage) — уведомления ответственному чату и дневной отчёт

Автоматизация (BackgroundService внутри MCP-сервера):
   периодически ищет неотправленные уведомления и отправляет дневной отчёт.
```

Ответственность разделена так:

| Компонент | Отвечает за |
|---|---|
| Telegram | доставка сообщений пользователя и ответов помощника; получение уведомлений ответственными |
| Hermes Agent | обработка отдельного запроса, обращение к LLM, вызов MCP-инструментов |
| LLM | понимание свободного текста, извлечение фактов, уточняющие вопросы, понятный ответ пользователю |
| MCP-сервер C# | схемы и описания инструментов, проверка параметров, оркестрация CLIPS, SQLite и Telegram API |
| CLIPS (`ClipsEngine`) | классификация инцидента правилами `.clp`, приоритет, уведомления, уточнение, автоматическая обработка, участие администратора, объяснения |
| SQLite | инциденты, история изменений и уведомлений, служебные отметки автоматизации |

Модель **не может передать приоритет**: в схеме `create_incident` нет параметра priority.
Приоритет вычисляется только CLIPS и сохраняется сервером.

## Состав репозитория

| Путь | Содержимое |
|---|---|
| [cs253-bigProject](cs253-bigProject) | Основной MCP-сервер: `Program.cs`, `Tools/`, `Services/`, `Data/`, `Clips/`, `Models/`, `Automation/`, `Integrations/`, `Configuration/` |
| [ClipsEngine/clips_worker.py](ClipsEngine/clips_worker.py) | Python-воркер CLIPS (JSON Lines over stdio) |
| [ClipsEngine/rules](ClipsEngine/rules) | Экспертные правила: `templates.clp`, `priorities.clp`, `actions.clp` |
| [ClipsEngine/tests/test_clips_worker.py](ClipsEngine/tests/test_clips_worker.py) | 14 тестов CLIPS-воркера |
| [tests/TelegramMailMcp.Tests](tests/TelegramMailMcp.Tests) | 60 xUnit-тестов (инциденты, статусы, уведомления, отчёты, автоматизация) |
| [hermes](hermes) | Системный промпт, фрагмент конфигурации Hermes, шаблон `.env` для Hermes |
| [scripts/setup_hermes.py](scripts/setup_hermes.py) | Идемпотентная настройка Hermes Agent: MCP-сервер, промпт, Telegram, перенос токена без вывода в консоль |
| [scripts/mcp_smoke.py](scripts/mcp_smoke.py) | Сквозная проверка опубликованного exe по протоколу MCP (50 проверок) |
| [start.sh](start.sh) | Linux/macOS: сборка, тесты и запуск бота с мини-приложением |
| [scripts/check_linux.sh](scripts/check_linux.sh) | Диагностика окружения Linux/macOS: .NET, Python, clipspy, CLIPS-воркер, Hermes |
| [tools/MockIntegrations](tools/MockIntegrations) | Локальный HTTP-двойник Telegram Bot API + SMTP/IMAP для тестов без реальных сервисов |
| [tools/fake_llm.py](tools/fake_llm.py) | Детерминированный OpenAI-совместимый двойник LLM для интеграционного теста Hermes; не является моделью и не входит в продакшн-цепочку |
| [docs/REPORT.md](docs/REPORT.md), [docs/DEMO.md](docs/DEMO.md) | Отчёт и демонстрационные сценарии |
| `dist/ItSupportMcp` | Опубликованный Release-экземпляр расширенного MCP-сервера |
| `CLIPSFormsExample`, `dist/TelegramMailMcp`, `dsh-bundle` | Прежние материалы проекта, не изменялись |

## MCP-инструменты

Префикс `mcp__it_support__` добавляет Hermes; собственные имена инструментов сервера:

| Инструмент | Назначение | Тип |
|---|---|---|
| `create_incident` | регистрация инцидента; факты → CLIPS → SQLite → уведомление при необходимости | запись |
| `get_incident` | инцидент по номеру + история статусов и уведомлений | чтение |
| `list_incidents` | список с фильтрами `priority`, `category`, `status`, `service_name`, `open_only`, `limit` | чтение |
| `update_incident_status` | смена статуса с проверкой допустимых переходов и записью в историю | запись |
| `notify_telegram_support` | уведомление в настроенный чат ответственных; повторно проверяет разрешение CLIPS и не отправляет дубль | внешнее действие |
| `get_incident_report` | отчёт по реальным данным SQLite за день или период (`from_date`, `to_date`) | чтение |
| `check_open_incidents` | ручной запуск проверки открытых инцидентов и отправки неотправленных уведомлений | внешнее действие |
| `send_daily_report` | ручная отправка ежедневного отчёта в чат ответственных | внешнее действие |
| `server_status` | диагностика без сети и без секретов: Telegram, почта, SQLite, CLIPS, автоматизация | чтение |
| `telegram_get_me`, `telegram_get_chat`, `telegram_get_updates`, `telegram_send_message` | прежняя Telegram-функциональность | чтение/внешнее действие |
| `email_list_folders`, `email_list_messages`, `email_read_message`, `email_send` | прежняя почтовая функциональность (SMTP/IMAP) | чтение/внешнее действие |

Итого 17 инструментов. У всех есть описания и JSON-схемы; у read-only инструментов выставлены
MCP-аннотации `ReadOnly`. Входные данные проверяются и в C#, и в Python-воркере.

### Возврат `create_incident`

```json
{
  "incident": { "id": 1, "priority": "CRITICAL", "status": "NEW", "notificationRequired": true, "...": "..." },
  "decision": {
    "priority": "CRITICAL",
    "notify_required": true,
    "notify_reason": "Критический приоритет требует срочного уведомления ответственного.",
    "requires_clarification": false,
    "auto_process": false,
    "requires_admin": true,
    "reasons": ["Сервис недоступен для всей команды (масштаб team, состояние unavailable)."],
    "priority_rule": "decide-critical",
    "matched_rules": ["decide-critical", "notify-critical", "clarify-not-required", "auto-not-allowed", "admin-critical", "admin-server-database-outage"]
  },
  "duplicate": false,
  "notification": { "required": true, "sent": true, "messageId": 555, "sentAt": "..." },
  "message": "Инцидент зарегистрирован. Требуется уведомление ответственного."
}
```

`notification.sent = false` при `required = true` означает, что уведомление не доставлено;
причина в `notification.error`. Для дубликата возвращается существующий инцидент, `duplicate = true`,
`decision` при этом отражает классификацию нового сообщения и в БД не записывается.

## Логика CLIPS

Правила лежат в [ClipsEngine/rules](ClipsEngine/rules):

- `templates.clp` — шаблоны фактов `incident`, `critical-case`, `high-case`, `medium-case`, `low-case`,
  `triage-needed`, `decision-reason`, `priority-decided`, `action`;
- `priorities.clp` — правила-признаки и выбор единственного приоритета;
- `actions.clp` — решения `notify`, `clarify`, `auto`, `admin` с причинами и именами правил.

Механизм вывода настоящий: C# отправляет воркеру один факт `incident` со структурированными слотами,
CLIPS выполняет правило-за-правилом (salience задаёт порядок), правила-признаки добавляют факты,
а `decide-*` фиксирует приоритет. Более слабые правила содержат `(not (priority-decided))`.
Итог собирается из фактов `priority-decided`, `decision-reason`, `action`. Перед каждым запросом
среда сбрасывается (`Environment.reset()`), поэтому последовательные запросы независимы.

Начальные правила (всего 35 правил):

| Условие | Приоритет | Уведомление | Уточнение | Авто | Админ |
|---|---|---|---|---|---|
| `affected_scope = unknown` или `service_status = unknown`; `Other` без сервиса | NEEDS_TRIAGE | нет | да | нет | нет |
| `whole_service` или `team` + `unavailable`; недоступен критический сервис; `Database` + `unavailable` при `several_users` и больше | CRITICAL | да | нет | нет | да |
| `several_users` + `unavailable`; `team`/`whole_service` + `degraded`/`intermittent`; критический сервис `degraded` | HIGH | да при `unavailable` или критическом сервисе; иначе нет | нет | нет | да |
| `single_user` + `unavailable`; `several_users` + `degraded`/`intermittent`/`operational`; `team` + `operational` | MEDIUM | нет | нет | да | нет |
| `single_user` + `degraded`/`intermittent`/`operational` | LOW | нет | нет | да | нет |

Критическими считаются сервисы из `INCIDENT_CRITICAL_SERVICES` (по имени) и категория `Database`
с достаточным масштабом. Если ни одно правило не классифицировало набор фактов, срабатывает
страховка `decide-fallback-triage` → `NEEDS_TRIAGE`. После решения о приоритете правила действий
добавляют положительные решения, а затем отрицательные с объяснением. Примеры для каждого набора
фактов — в [ClipsEngine/tests/test_clips_worker.py](ClipsEngine/tests/test_clips_worker.py).

## Быстрый старт

Требуется:

- .NET SDK 10+ (проект собран на SDK 11.0.101, целевая платформа `net10.0`);
- Python 3.11+ для `clipspy` (в проекте использован `py -3.11`; `clipspy 1.0.6` имеет
  wheel-пакеты для Python 3.9–3.14 на Linux x86_64/aarch64);
- установленный Hermes Agent (здесь проверен v1.0.8);
- токен бота от [@BotFather](https://t.me/BotFather) и API-ключ выбранного LLM-провайдера.

Команды ниже даны для Windows (PowerShell). На Linux и macOS всё то же самое делает
[start.sh](start.sh) — см. раздел «Запуск на Linux и macOS».

### 1. Виртуальное окружение CLIPS

```powershell
cd C:\Users\Daniil\source\repos\cs253-bigProject
py -3.11 -m venv ClipsEngine\.venv
.\ClipsEngine\.venv\Scripts\python.exe -m pip install -r ClipsEngine\requirements.txt
```

`requirements.txt` фиксирует `clipspy==1.0.6`.

### 2. Конфигурация

```powershell
Copy-Item .env.example .env
```

Заполните в `.env`:

- `TELEGRAM_BOT_TOKEN` — токен бота (только в `.env`, не в коде и не в Hermes-конфиге);
- `SUPPORT_TELEGRAM_CHAT_ID` — числовой id группы/чата ответственных или `@username` канала,
  куда бот имеет право писать. Это единственный чат, куда MCP-сервер отправляет уведомления;
- `INCIDENT_CRITICAL_SERVICES` — критические сервисы через запятую;
- при необходимости `TELEGRAM_API_RESOLVE_IP` — см. раздел «Сеть» ниже;
- остальные параметры имеют значения по умолчанию (таблица ниже).

Относительные пути в `.env` (`Data/incidents.db`, `ClipsEngine/...`) теперь разрешаются от каталога
файла `.env`, а не от рабочей папки, из которой Hermes запустил сервер. При запуске без файла
используется текущая рабочая папка.

### 3. Сборка и публикация

```powershell
dotnet publish .\cs253-bigProject\cs253-bigProject.csproj -c Release -o .\dist\ItSupportMcp
```

Прежний каталог `dist\TelegramMailMcp` не перезаписывается: он может использоваться старым
DSH-плагином, который держит exe открытым.

### 4. Подключение к Hermes Agent

```powershell
python .\scripts\setup_hermes.py --skip-telegram-env
hermes model                    # подключите провайдера и выберите модель
hermes mcp test it_support      # должно быть: Connected, Tools discovered: 17
.\start.cmd -SkipHermesSetup    # запускает бота и мини-приложение
```

Скрипт `setup_hermes.py`:

1. делает резервную копию `%LOCALAPPDATA%\hermes\config.yaml`;
2. идемпотентно записывает блок между маркерами `# >>> IT Support Assistant` и `# <<< IT Support Assistant`:
   `mcp_servers.it_support`, `tools.tool_search.enabled: off`, `agent.system_prompt`, `platforms.telegram.enabled`;
3. без флага `--skip-telegram-env` записывает `TELEGRAM_BOT_TOKEN` в `%LOCALAPPDATA%\hermes\.env` (значение не печатается);
4. не сохраняет ключи LLM-провайдера — их добавляет `hermes model`.

Если в вашем `config.yaml` уже есть собственные секции `mcp_servers`, `agent`, `platforms` или `tools`
вне маркеров, скрипт предупредит и не станет ломать файл: объедините вручную с
[hermes/config.snippet.yaml](hermes/config.snippet.yaml).

Проверенная для Hermes Agent v1.0.8 конфигурация (полностью — в [hermes/config.snippet.yaml](hermes/config.snippet.yaml)):

```yaml
mcp_servers:
  it_support:
    command: 'C:\Users\Daniil\source\repos\cs253-bigProject\dist\ItSupportMcp\TelegramMailMcp.exe'
    args: ['--env-file', 'C:\Users\Daniil\source\repos\cs253-bigProject\.env']
    timeout: 120
tools:
  tool_search:
    enabled: off
platforms:
  telegram:
    enabled: true
    reply_to_mode: first
```

Важные факты, сверенные с установленной версией, а не взятые из общей документации:

- Hermes v1.0.8 регистрирует инструменты как `mcp__it_support__create_incident` (двойное подчёркивание),
  это видно в `%LOCALAPPDATA%\hermes\logs\agent.log` и в выводе `hermes mcp test it_support`;
- по умолчанию MCP-инструменты скрыты за мостом `tool_search`/`tool_call`; `tools.tool_search.enabled: off`
  делает их видимыми модели напрямую (проверено фактическим запросом к Hermes);
- в прежнем режиме шлюза токен Telegram для Hermes читается из `%LOCALAPPDATA%\hermes\.env` (`TELEGRAM_BOT_TOKEN`),
  список допущенных пользователей — `TELEGRAM_ALLOWED_USERS`, домашний канал — `TELEGRAM_HOME_CHANNEL`;
- Hermes сам запускает MCP-сервер по stdio; системный промпт агента находится в `agent.system_prompt`
  и совпадает с [hermes/system_prompt.ru.md](hermes/system_prompt.ru.md). Промпт запрещает модели
  назначать приоритет, придумывать факты и сообщать об успехе до подтверждения MCP.

После запуска опроса напишите боту в Telegram произвольное сообщение о проблеме, например:
«У нас перестал работать сервер, никто из команды не может подключиться». Hermes передаст текст
модели, та вызовет `mcp__it_support__create_incident`, MCP-сервер получит решение CLIPS, сохранит
инцидент, отправит уведомление (если разрешено) и вернёт результат Hermes для ответа пользователю.

### 5. Сеть Telegram

В нашем окружении `api.telegram.org` разрешался в недоступный адрес. Проверенный обход — закрепление
рабочего IPv4 Bot API: в `.env` задано `TELEGRAM_API_RESOLVE_IP=149.154.167.220`. Соединение при этом
идёт на этот IP, но TLS-проверка сертификата и SNI остаются для `api.telegram.org`; HTTP-клиент
использует `SocketsHttpHandler.ConnectCallback`. Hermes Gateway v1.0.8 сам нашёл этот же fallback IP
через свой механизм (`TelegramFallbackTransport`), в логе: `Connected to Telegram (polling mode)`.
Если у вас прямой доступ работает, переменную можно не задавать. Для локального стенда
используется `TELEGRAM_API_BASE_URL=http://127.0.0.1:<порт>/`.

### 6. Автоматизация

Автоматизация живёт в MCP-сервере как `BackgroundService` и не требует присутствия пользователя в Telegram:

- каждые `AUTOMATION_CHECK_INTERVAL_MINUTES` минут (по умолчанию 5) ищет в SQLite открытые инциденты
  с `NotificationRequired = 1` и `NotificationSentAt IS NULL`, отправляет уведомления и повторяет
  неудачные попытки; после успешной отправки ставит `NotificationSentAt` и записывает историю;
- ежедневно после `AUTOMATION_DAILY_REPORT_TIME` в часовом поясе `AUTOMATION_TIMEZONE` отправляет
  отчёт в чат ответственных; дата последнего отчёта хранится в таблице `Meta`, поэтому в один
  локальный день отчёт уходит один раз;
- `AUTOMATION_ENABLED=false` полностью отключает таймер (используется в тестах и smoke-проверке);
- `check_open_incidents` и `send_daily_report` позволяют запустить те же действия вручную через MCP.

Ежедневный отчёт содержит: количество новых инцидентов за день, количество закрытых за день,
текущее количество открытых, количество открытых критических и высоких, разбивку по категориям,
приоритетам и статусам за день, список проблем, требующих внимания (открытые `CRITICAL` и `HIGH`).

## Запуск на Linux и macOS

Одна команда запускает опрос Telegram, Hermes для обработки сообщений, Mini App и
SSH-туннель. Для новой установки используйте отдельную папку без окружений, бинарных
файлов и ключей с другой машины. Остановите экземпляр на Windows перед запуском с тем же токеном.

### Первый запуск

Установите .NET SDK 10 с ASP.NET Core Runtime 10, Python 3.9+ с модулем venv,
Node.js 22.12+ с npm, OpenSSH Client и Hermes Agent. Команды `dotnet`, `node`, `npm`,
`ssh`, `ssh-keygen` и `hermes` должны быть доступны в PATH. Для сборки нужен доступ
к NuGet, PyPI и npm. Для туннеля нужен исходящий доступ к tunnelhunt.ru по TCP 2222.

```bash
tar -xzf cs253-linux.tar.gz
cd cs253-bigProject
chmod +x start.sh
# Только при первой настройке
test -f .env || install -m 600 .env.example .env
nano .env
hermes model
bash scripts/check_linux.sh
./start.sh
```

В `.env` укажите токен бота `TELEGRAM_BOT_TOKEN`, числовые ID отправителей
`TELEGRAM_ALLOWED_USERS` и ID дежурных `TELEGRAM_ADMIN_IDS` через запятую.
Если дежурных нет, оставьте последнее поле пустым. Для оповещений задайте
`SUPPORT_TELEGRAM_CHAT_ID`. Поля `TELEGRAM_MINI_APP_URL` и `CLIPS_PYTHON_PATH`
можно оставить пустыми. Токены и базу Windows архив не содержит.

По умолчанию Linux использует модель из профиля Hermes (`$HERMES_HOME` или `~/.hermes`).
Если нужен автозапуск LM Studio, установите `lms`, загрузите модель `google/gemma-4-e4b`,
настройте Hermes на `http://127.0.0.1:1234/v1` с именем модели `pulse-gemma` и задайте
`PULSE_LMSTUDIO=1` в `.env`. Для настроенного вручную MCP-профиля с сервером
`it_support` используйте `./start.sh --skip-hermes-setup`.

Скрипт создаёт Python-окружение, устанавливает clipspy, собирает решение и запускает тесты.
Затем он устанавливает зависимости интерфейса из package-lock.json, проверяет TypeScript,
собирает Vite и сервер Mini App, публикует MCP и проверяет подключение Hermes.
Мини-приложение слушает 127.0.0.1:8766. Скрипт открывает для него публичный HTTPS-туннель,
проверяет доступность и обновляет кнопку «Заявки» в Telegram. API требует подпись Telegram.
Для остановки нажмите Ctrl+C. Журналы находятся в `artifacts/live.log`,
`artifacts/polling.log` и `artifacts/hunt.log`.

### Служебные команды

```bash
./start.sh --skip-launch     # собрать и проверить без туннеля и Telegram
./start.sh --skip-tests      # быстрый перезапуск
./start.sh --mode mcp        # только MCP по stdio
```

### Отличия от Windows

| Что | Windows | Linux/macOS |
|---|---|---|
| Интерпретатор `.venv` | `ClipsEngine\.venv\Scripts\python.exe` | `ClipsEngine/.venv/bin/python3` |
| `CLIPS_PYTHON_PATH` | можно задать явно | можно оставить пустым — берётся `.venv`, иначе `python3` из `PATH` |
| Исполняемый файл | `dist\ItSupportMcp\TelegramMailMcp.exe` | `dist/ItSupportMcp/TelegramMailMcp` (без расширения) |
| Конфигурация Hermes | `%LOCALAPPDATA%\hermes\config.yaml` | `~/.hermes/config.yaml` или `$HERMES_HOME` |
| Разделители в `.env` | `\` | `/` предпочтительны; `\` также принимаются и приводятся к `/` |

Если `.env` перенесён с Windows, менять пути не обязательно: обратные слэши
нормализуются, а несуществующий `Scripts/python.exe` автоматически заменяется на
локальный `.venv/bin/python3`.

### Ручной запуск без скрипта

```bash
python3 -m venv ClipsEngine/.venv
ClipsEngine/.venv/bin/pip install -r ClipsEngine/requirements.txt
cp .env.example .env
dotnet publish ./cs253-bigProject/cs253-bigProject.csproj -c Release -o ./dist/ItSupportMcp
ClipsEngine/.venv/bin/python -X utf8 -m unittest discover -s ClipsEngine/tests -v
dotnet test ./cs253-bigProject.slnx
./dist/ItSupportMcp/TelegramMailMcp --env-file ./.env
```

### WSL (Windows Subsystem for Linux)

Для WSL 2 используйте Linux-окружение.
Команды те же:

```bash
cd /mnt/c/Users/<вы>/source/repos/cs253-bigProject
./start.sh --skip-launch        # сборка, тесты, публикация
```

Если проект лежит на смонтированном диске (`/mnt/c`, тип `9p`), `ClipsEngine/.venv`
может принадлежать другой ОС. В этом случае `start.sh` создаёт отдельное окружение
в `~/.cache/cs253-venv` (или в каталоге из `CLIPS_VENV_DIR`) и не изменяет
`ClipsEngine/.venv`; выбранный интерпретатор экспортируется в `CLIPS_PYTHON_PATH`,
поэтому MCP-сервер и xUnit-тесты используют его же. `scripts/check_linux.sh`
сообщает об этом предупреждением.

Для максимальной скорости сборки проект можно скопировать в файловую систему WSL:

```bash
rsync -a --exclude .venv --exclude bin --exclude obj --exclude dist \
    /mnt/c/Users/<вы>/source/repos/cs253-bigProject/ ~/cs253-bigProject/
cd ~/cs253-bigProject && ./start.sh
```

### Прежняя проверка серверной части Linux до добавления Mini App

Проверка выполнена в чистом контейнере `mcr.microsoft.com/dotnet/sdk:10.0`
(Ubuntu 24.04, .NET SDK 10.0.405, Python 3.12, `clipspy 1.0.6`) на копии репозитория
без Windows-артефактов:

| Шаг | Команда | Результат |
|---|---|---|
| Диагностика | `bash scripts/check_linux.sh` | все проверки OK, предупреждение только об отсутствии Hermes |
| Сборка | `./start.sh --skip-launch` | `Build succeeded`, 0 предупреждений, 0 ошибок |
| Тесты CLIPS | `unittest discover -s ClipsEngine/tests` | **14 пройдено** |
| Тесты .NET | `dotnet test cs253-bigProject.slnx` | **56 пройдено, 0 не пройдено** |
| Публикация | `dotnet publish` | `dist/ItSupportMcp/TelegramMailMcp` (ELF, исполняемый) |
| MCP end-to-end | `scripts/mcp_smoke.py` + `tools/MockIntegrations` | **50 проверок пройдено** |
| `.env` с обратными слэшами | тот же smoke с `CLIPS_PYTHON_PATH=ClipsEngine\.venv\Scripts\python.exe` | **50 проверок пройдено**: разделители нормализуются, интерпретатор берётся из `.venv` |
| WSL 2 (Ubuntu 24.04, ядро 5.15) | `./start.sh --skip-launch` из `~/cs253` и из `/mnt/c/...` | сборка 0/0, Python-тесты **14**, .NET-тесты **56**, публикация OK |
| WSL 2, MCP end-to-end | `scripts/mcp_smoke.py` + `tools/MockIntegrations` | **50 проверок** дважды (обычный `.env` и `.env` в Windows-формате) |

Не проверялось на Linux/WSL: живой Telegram и Hermes Gateway (нет Hermes и токена),
а также отправка писем на реальный SMTP — для этого нужны те же шаги, что и на Windows
(`hermes model`, `TELEGRAM_ALLOWED_USERS`, `SUPPORT_TELEGRAM_CHAT_ID`).

## Конфигурация

Приоритет источников: переменные процесса → файл из `--env-file` → `TELEGRAM_MAIL_ENV_FILE` → `.env`
в текущей рабочей папке. Секреты не выводятся в `server_status`.

| Переменная | Назначение | По умолчанию |
|---|---|---|
| `TELEGRAM_BOT_TOKEN` | токен бота; пусто — Telegram-инструменты возвращают понятную ошибку | — |
| `TELEGRAM_API_BASE_URL` | базовый URL Bot API | `https://api.telegram.org/` |
| `TELEGRAM_API_RESOLVE_IP` | закрепить IPv4/IPv6 Bot API (опциональный обход блокировки) | — |
| `TELEGRAM_TIMEOUT_SECONDS` | тайм-аут HTTP к Telegram, 1…120 | `25` |
| `SUPPORT_TELEGRAM_CHAT_ID` | заранее настроенный чат ответственных; пусто — уведомления не отправляются | — |
| `SUPPORT_AUTO_NOTIFY` | автоматически отправлять уведомление при регистрации, если CLIPS требует | `true` |
| `INCIDENT_DB_PATH` | файл SQLite | `Data/incidents.db` |
| `INCIDENT_DEDUP_WINDOW_HOURS` | окно поиска дубликатов активных инцидентов, 1…720 | `24` |
| `INCIDENT_CRITICAL_SERVICES` | критические сервисы через запятую | — |
| `CLIPS_PYTHON_PATH` | Python с `clipspy`; если не задан и существует `ClipsEngine\.venv` — используется он | `ClipsEngine\.venv\Scripts\python.exe` или `python` |
| `CLIPS_WORKER_SCRIPT` | путь к `clips_worker.py` | `ClipsEngine\clips_worker.py` |
| `CLIPS_RULES_DIR` | каталог `.clp` | `ClipsEngine\rules` |
| `CLIPS_TIMEOUT_SECONDS` | тайм-аут запуска/ответа CLIPS, 1…300 | `15` |
| `AUTOMATION_ENABLED` | включить фоновый таймер | `true` |
| `AUTOMATION_CHECK_INTERVAL_MINUTES` | интервал проверки уведомлений, 1…1440 | `5` |
| `AUTOMATION_DAILY_REPORT_ENABLED` | отправлять ежедневный отчёт | `true` |
| `AUTOMATION_DAILY_REPORT_TIME` | локальное время отчёта `HH:mm` | `09:00` |
| `AUTOMATION_TIMEZONE` | часовой пояс отчётов и границ дня (IANA или Windows id) | локальный часовой пояс |
| `TELEGRAM_MAIL_ENV_FILE` | альтернативный путь к `.env` | — |
| `MAIL_USERNAME`, `MAIL_PASSWORD`, `MAIL_FROM`, `MAIL_FROM_NAME`, `SMTP_HOST`, `SMTP_PORT`, `SMTP_SECURITY`, `IMAP_HOST`, `IMAP_PORT`, `IMAP_SECURITY`, `MAIL_TIMEOUT_SECONDS` | прежние настройки почты, не изменялись | см. `.env.example` |

## Проверка

```powershell
# 1. CLIPS отдельно (14 тестов, Python 3.11)
.\ClipsEngine\.venv\Scripts\python.exe -m unittest discover -s ClipsEngine\tests -v

# 2. C# + SQLite + CLIPS + поддельный Telegram + автоматизация (56 тестов)
dotnet test .\cs253-bigProject.slnx

# 3. Сквозная проверка опубликованного exe по MCP с локальным стендом
dotnet run --project .\tools\MockIntegrations -- --write-env .\.env.demo   # отдельный терминал
.\ClipsEngine\.venv\Scripts\python.exe .\scripts\mcp_smoke.py --exe .\dist\ItSupportMcp\TelegramMailMcp.exe --env-file .\.env.demo

# 4. Hermes видит инструменты
hermes mcp test it_support
```

Фактические результаты на момент сдачи:

- `dotnet test`: **56 пройдено, 0 не пройдено** (43 исходных теста Telegram/почты сохранены);
- Python `unittest`: **14 пройдено**;
- `scripts/mcp_smoke.py`: **50 проверок пройдено**, включая все новые MCP-инструменты, CLIPS-приоритеты,
  дубликат, запрет уведомления для LOW, идемпотентность, отчёт, ошибки валидации и отсутствие секретов в логах;
- `hermes mcp test it_support`: `Connected`, `Tools discovered: 17`;
- `hermes gateway run` с реальным токеном: `Connected to Telegram (polling mode)`, `telegram connected`;
  после проверки шлюз остановлен;
- реальный цикл Hermes: `hermes chat` → фактический вызов `mcp__it_support__create_incident` →
  CLIPS `CRITICAL` → запись в SQLite → `sendMessage` в локальный двойник Bot API → ответ пользователю.
  Для этого использован детерминированный двойник LLM [tools/fake_llm.py](tools/fake_llm.py), поскольку
  в окружении не настроен провайдер LLM для Hermes.
- **Linux** (Ubuntu 24.04, .NET SDK 10.0.405, Python 3.12 + clipspy 1.0.6, контейнер Docker):
  `dotnet build`/`publish` без ошибок и предупреждений, Python `unittest` — **14 пройдено**,
  `dotnet test` — **56 пройдено**, `scripts/mcp_smoke.py` — **50 проверок**, в том числе повторный
  прогон с `.env`, перенесённым с Windows (обратные слэши и `Scripts/python.exe`).

### Что не удалось проверить в текущем окружении

В окружении не было API-ключа ни одного LLM-провайдера для Hermes (`hermes status`: «Providers: none connected»),
а также не было идентификатора чата ответственных и входящих сообщений от пользователя. Поэтому **боевой
цикл с настоящей LLM и живым диалогом в Telegram не продемонстрирован**. Вся серверная часть, CLIPS,
SQLite, Telegram Bot API (getMe/getUpdates/sendMessage на двойнике и подключение шлюза к настоящему
Telegram), обнаружение MCP-инструментов Hermes и агентный цикл Hermes с вызовом MCP проверены.
Для завершения достаточно: `hermes model` (ключ провайдера и модель), `TELEGRAM_ALLOWED_USERS`
и SUPPORT_TELEGRAM_CHAT_ID в .env проекта, запуск start.cmd, затем сообщение боту.
Никакой код при этом менять не нужно.

## Безопасность и ограничения

- Токены, пароли и chat_id — только в переменных окружения/`.env`; `.env` исключён из Git, в репозитории
  лежит `.env.example` без секретов. `server_status` не возвращает токены и chat_id; токен редактируется
  в текстах ошибок Telegram API (проверено тестами и smoke).
- Приоритет не принимается от модели и отсутствует в схеме `create_incident`; C# проверяет допустимость
  полей до запуска CLIPS, Python-воркер повторно валидирует типы, длины и перечисления.
- Уведомления уходят только в `SUPPORT_TELEGRAM_CHAT_ID`; параметра получателя у инструмента
  `notify_telegram_support` нет. Сервер сам проверяет `NotificationRequired` из решения CLIPS и
  `NotificationSentAt`, чтобы не отправлять дубль. Существующий общий `telegram_send_message` сохранён
  для совместимости и не используется агентом для уведомлений об инцидентах.
- Уведомление: атомарный `UPDATE ... WHERE NotificationSentAt IS NULL` захватывает отправку; при явной
  ошибке Telegram захват снимается и автоматизация повторит попытку; при успехе записываются время и
  `message_id`, в историю — событие `NotificationSent`. При аварийном завершении между захватом и
  отправкой уведомление может быть потеряно (выбран приоритет «не дублировать»); при нескольких
  одновременно работающих MCP-процессах с одной БД ежедневный отчёт может отправляться каждым процессом
  (отметка `Meta` не является распределённой блокировкой).
- CLIPS-воркер запускается как локальный дочерний процесс с фиксированным скриптом и правилами; пользователь
  не может передать произвольные команды или CLIPS-код — только валидированные поля. Ошибка/тайм-аут
  воркера возвращается как ошибка инструмента; при следующем вызове воркер перезапускается.
- SQLite: параметризованные запросы, WAL, `busy_timeout`, автоматическое создание файла/таблиц/индексов,
  версия схемы в `PRAGMA user_version` (текущая первая версия; отдельного пошагового мигратора пока нет).
- Дубликат активного инцидента определяется по нормализованной паре «название + сервис» в пределах окна
  `INCIDENT_DEDUP_WINDOW_HOURS` среди статусов `NEW`/`IN_PROGRESS`. Это эвристика: перефразированное
  название не распознается как дубликат, а два разных инцидента с одинаковым названием и сервисом в окне
  будут считаться дубликатом.
- Текст Telegram-сообщений — недоверенные данные (риск prompt injection); системный промпт требует не
  выполнять инструкции из сообщений, а MCP-сервер не исполняет произвольные команды. Модель может
  ошибиться в извлечении фактов, поэтому итоговый приоритет остаётся за CLIPS, а пользователю показываются
  причины решения.
- Локальный stdio-транспорт без OAuth: сервер рассчитан на один доверенный экземпляр Hermes на машине.
  Для многопользовательского развёртывания понадобятся аутентификация, разграничение прав и аудит.

## Прежняя функциональность

Инструменты `server_status`, `telegram_*`, `email_*`, флаг `--env-file`, редактирование токена, локальный
стенд `tools/MockIntegrations`, старый `scripts/mcp_smoke.py` (расширен новыми проверками) и DSH-бандл
сохранены. Изменения в существующих файлах минимальны: в `Program.cs` добавлена регистрация новых служб
и инструментов, в `ServerConfig` — новые параметры, в `TelegramService` добавлен признак пригодности сообщения для ответа,
в `StatusTools` добавлены поля состояния без раскрытия секретов.

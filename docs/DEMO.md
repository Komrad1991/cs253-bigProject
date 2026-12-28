# Демонстрационные сценарии и эволюция пайплайна

Документ показывает, как один и тот же инцидент обрабатывается на трёх этапах развития системы.
Итоговая конфигурация в репозитории — **этап 3**. Ниже явно указано, что можно воспроизвести
командами прямо сейчас, а что является учебной реконструкцией раннего этапа или требует
недостающих в окружении учётных данных.

Контрольный сценарий:

> Пользователь пишет: **«У нас перестал работать сервер, никто из команды не может подключиться»**.

## Этап 1. Базовый Telegram-диспетчер

**Возможности:** приём сообщения, регистрация инцидента по заранее определённому формату,
хранение информации, просмотр заявок.

**Архитектура:**

```text
Telegram → простой бот/диспетчер → SQLite
                         ├─ команда /new с готовыми полями
                         └─ команда /list, /get <id>
```

**Что происходит с контрольным сценарием.** Свободный текст не распознаётся: пользователю нужно
заполнить форму или отправить команду с готовыми полями, например:

```text
/new_incident
Название: Сервер Git недоступен
Описание: Никто из команды не может подключиться
Категория: Server
Сервис: git-server
Масштаб: team
Состояние: unavailable
```

Бот проверяет формат, сохраняет строку в SQLite со статусом `NEW` и отвечает:

```text
Заявка №1 сохранена. Статус: NEW.
```

Пользователь может запросить `/list` или `/get 1`. **Приоритет не рассчитывается** — его определяет
дежурный вручную либо поле остаётся пустым; уведомления и отчёты не автоматизированы. Пользователь
должен сам правильно выбрать категорию, масштаб и состояние.

> Это учебная реконструкция раннего этапа. В конечном коде отдельного режима «без CLIPS» нет:
> система всегда использует экспертную систему. Этап 1 показывает исходный уровень возможностей
> до её подключения.

## Этап 2. Интеграция экспертной системы CLIPS

**Добавлено:** правила классификации в `.clp`, автоматическое определение приоритета, необходимости
уведомления и уточнения, объяснение решения.

**Архитектура:**

```text
Структурированные факты (из формы, другого бота или MCP-вызова без LLM)
        │
        ▼
C# MCP-сервер ──JSON Lines──► Python + clipspy (CLIPS) ──► priority, actions, reasons
        │
        ├─► SQLite: инцидент с приоритетом CLIPS, история
        └─► Telegram Bot API: уведомление ответственных (если разрешено)
```

На этом этапе текст по-прежнему должен быть заранее структурирован (человеком или формой);
исчезает ручное назначение критичности и появляется воспроизводимое объяснение.

### Пример 2.1. Вызов CLIPS напрямую (без LLM, без MCP)

Запрос воркеру `clips_worker.py` (одна строка JSON Lines):

```json
{
  "id": "demo-1",
  "method": "classify",
  "params": {
    "title": "Сервер Git недоступен",
    "description": "Никто из команды не может подключиться",
    "category": "Server",
    "service_name": "git-server",
    "affected_scope": "team",
    "service_status": "unavailable",
    "critical_service": true
  }
}
```

Фактический результат (сокращённо):

```json
{
  "priority": "CRITICAL",
  "notify_required": true,
  "notify_reason": "Критический приоритет требует срочного уведомления ответственного.",
  "requires_clarification": false,
  "auto_process": false,
  "requires_admin": true,
  "reasons": [
    "Сервис недоступен для всей команды (масштаб team, состояние unavailable).",
    "Недоступен критически важный сервис из списка критических."
  ],
  "priority_rule": "decide-critical",
  "matched_rules": ["decide-critical", "notify-critical", "clarify-not-required", "auto-not-allowed", "admin-critical", "admin-server-database-outage"]
}
```

`critical_service: true` здесь потому, что `git-server` перечислен в `INCIDENT_CRITICAL_SERVICES`;
первую причину даёт правило `critical-team-unavailable`, вторую — `critical-service-unavailable`.
Оба правила независимо добавили объяснения, а `decide-critical` выбрал итоговый приоритет.

Воспроизведение CLIPS отдельно:

```powershell
.\ClipsEngine\.venv\Scripts\python.exe -m unittest discover -s ClipsEngine\tests -v
```

### Пример 2.2. Вызов MCP-инструмента напрямую, без LLM и Hermes

```powershell
# терминал A: локальный двойник Telegram Bot API + SMTP/IMAP
dotnet run --project .\tools\MockIntegrations -- --write-env .\.env.demo

# терминал B: MCP-клиент по stdio, 50 проверок
.\ClipsEngine\.venv\Scripts\python.exe .\scripts\mcp_smoke.py --exe .\dist\ItSupportMcp\TelegramMailMcp.exe --env-file .\.env.demo
```

На Linux/macOS то же самое:

```bash
dotnet run --project ./tools/MockIntegrations -- --write-env ./.env.demo
ClipsEngine/.venv/bin/python ./scripts/mcp_smoke.py --env-file ./.env.demo
```

`mcp_smoke.py` сам подставляет путь к опубликованному серверу под текущую платформу
(`dist/ItSupportMcp/TelegramMailMcp` на Linux/macOS, `.../TelegramMailMcp.exe` на Windows).

`mcp_smoke.py` вызывает `create_incident` с уже готовыми полями. Фактический итог последнего прогона
(сохранён в `artifacts/mcp-smoke-final.log`):

- `create_incident` LOW для «Мерцает монитор» (`single_user`, `degraded`) → `LOW`, уведомление не требуется;
- `create_incident` CRITICAL для «Сервер Git недоступен» (`team`, `unavailable`) → `CRITICAL`,
  уведомление отправлено автоматически;
- повторная регистрация той же проблемы → `duplicate = true`, возвращён существующий инцидент;
- `get_incident` → детали и история, включая `NotificationSent`;
- `update_incident_status` NEW → IN_PROGRESS успешен, IN_PROGRESS → NEW отклонён;
- `notify_telegram_support` для LOW отклонён сервером; для CRITICAL повторный вызов не отправил дубль;
- `get_incident_report` построил отчёт по реальным строкам SQLite;
- `check_open_incidents` не нашёл неотправленных уведомлений;
- `send_daily_report` отправил отчёт; `NEEDS_TRIAGE` запросил уточнение; недопустимая категория отклонена;
- все 50 проверок пройдены, токен в логах отсутствует.

## Этап 3. Интеграция Hermes и LLM

**Добавлено:** понимание произвольных сообщений, извлечение структурированных фактов языковой моделью,
выбор и вызов MCP-инструментов агентом, уточняющие вопросы, понятный ответ пользователю, автоматические
уведомления и ежедневный отчёт, автоматизация рутины.

**Архитектура (итоговая, реализована):**

```text
Пользователь в Telegram
   │  произвольный русский текст
   ▼
TelegramMailMcp (getUpdates, проверка отправителя, sendMessage)
   │
   ▼
Hermes Agent (chat --oneshot) ──► LLM (провайдер и модель задаются в Hermes)
   │  MCP over stdio, инструменты mcp__it_support__*
   ▼
TelegramMailMcp.exe (C# / .NET 11)
   ├─ проверка аргументов
   ├─ ClipsEngine: clipspy → ClipsEngine/rules/*.clp → приоритет, действия, причины
   ├─ SQLite: инцидент, история, отметки уведомлений
   ├─ SupportNotifier: Telegram Bot API sendMessage только в SUPPORT_TELEGRAM_CHAT_ID
   └─ IncidentAutomationService: повтор уведомлений, ежедневный отчёт
   │
   ▼
JSON-результат → Hermes → LLM → ответ пользователю в Telegram
```

### Фактическая демонстрация агентного цикла Hermes

В окружении не настроен API-ключ LLM-провайдера для Hermes, поэтому для проверки самого агентного
цикла использован **детерминированный OpenAI-совместимый двойник** [tools/fake_llm.py](../tools/fake_llm.py).
Он **не является языковой моделью** и не входит в продакшн-цепочку: его задача — вернуть Hermes заранее
известные `tool_calls` для демо-фраз и показать, что Hermes реально передаёт их MCP-серверу, получает
результат и возвращает его в следующем запросе. MCP-сервер, CLIPS, SQLite и локальный Telegram-двойник —
настоящие; Hermes — установленный Hermes Agent v1.0.8. Для боевого режима достаточно выполнить
`hermes model` и подключить реального провайдера; промпт, инструменты и сервер не меняются.

Команды воспроизведения (из корня репозитория):

```powershell
# 1. Локальный стенд Telegram/SMTP/IMAP (он же генерирует .env.demo)
dotnet run --project .\tools\MockIntegrations -- --write-env .\.env.demo

# 2. Двойник LLM (только для теста)
python .\tools\fake_llm.py --port 8765 --log .\artifacts\fake-llm-requests.jsonl

# 3. Изолированный HERMES_HOME для демо (не трогает основную конфигурацию Hermes)
python .\scripts\setup_hermes.py --home .\artifacts\hermes-demo-home --mcp-env-file .\.env.demo --skip-telegram-env
# добавьте в artifacts\hermes-demo-home\config.yaml:
# model: { default: fake-it-support, provider: custom, base_url: "http://127.0.0.1:8765/v1", streaming: true }
# и в artifacts\hermes-demo-home\.env: OPENAI_API_KEY=local-test-double

$env:HERMES_HOME = (Resolve-Path .\artifacts\hermes-demo-home).Path
hermes chat -q "У нас перестал работать сервер, никто из команды не может подключиться" --oneshot -Q --format text --yolo
```

Далее приведены **фактические ответы Hermes** из сохранённых стенограмм `artifacts/hermes-demo-*.txt`.
В каждом запросе к двойнику LLM Hermes предлагал 17 MCP-инструментов; в журнале
`artifacts/fake-llm-requests.jsonl` видно реальные вызовы `mcp__it_support__create_incident`,
`mcp__it_support__list_incidents`, `mcp__it_support__get_incident_report`.

#### Сценарий 3.1. Критическая недоступность сервера

Сообщение пользователя:

> У нас перестал работать сервер, никто из команды не может подключиться

Фактический ответ Hermes пользователю:

> Инцидент #1 зарегистрирован. Приоритет: CRITICAL (решение CLIPS). Причины: Сервис недоступен для всей команды (масштаб team, состояние unavailable).; Недоступен критически важный сервис из списка критических. Ответственные уведомлены в Telegram.

Что подтверждено в SQLite (`Data/mcp-smoke.db`, копия `artifacts/demo-incidents.db`):

- `Id=1`, `Title='Сервер Git недоступен'`, `Category='Server'`, `ServiceName='git-server'`,
  `AffectedScope='team'`, `ServiceStatus='unavailable'`, `Priority='CRITICAL'`, `Status='NEW'`;
- `NotificationRequired=1`, `NotificationSentAt=2026-12-25T08:28:31.3272787+00:00`, `NotificationMessageId=555`
  (идентификатор сообщения, который вернул локальный HTTP-двойник Bot API);
- история: `Status: → NEW` (system) и `NotificationSent: → 555` (system).

#### Сценарий 3.2. Незначительная проблема у одного пользователя

> У одного сотрудника мерцает монитор, работает медленно

Фактический ответ Hermes:

> Инцидент #2 зарегистрирован. Приоритет: LOW (решение CLIPS). Причины: Один пользователь испытывает незначительные проблемы, сервис доступен.

SQLite: `Priority='LOW'`, `NotificationRequired=0`, `NotificationSentAt IS NULL`, истории уведомления нет.

#### Сценарий 3.3. Несколько пользователей не могут войти в CRM

> Несколько сотрудников не могут войти в CRM

Фактический ответ Hermes:

> Инцидент #3 зарегистрирован. Приоритет: HIGH (решение CLIPS). Причины: Несколько пользователей не могут пользоваться сервисом (several_users, unavailable). Ответственные уведомлены в Telegram.

SQLite: `Priority='HIGH'`, `NotificationRequired=1`, `NotificationMessageId=555`, история `NotificationSent`.

#### Сценарий 3.4. Недостаточно информации → уточняющий вопрос

> Что-то сломалось, не знаю что

Фактический ответ Hermes (инструмент регистрации не вызывался):

> Уточните, пожалуйста: какой сервис или устройство затронуто, сколько пользователей испытывают проблему и сервис полностью недоступен или работает с ограничениями?

(Если модель всё же вызывает `create_incident` с `affected_scope=unknown` или `service_status=unknown`,
CLIPS вернёт `NEEDS_TRIAGE` и `requires_clarification=true`; это проверено smoke-тестом и Python-тестами.)

#### Сценарий 3.5. Повторное сообщение о той же проблеме

Снова текст из сценария 3.1. Фактический ответ Hermes:

> Похожий инцидент уже зарегистрирован под номером #1; новый инцидент не создавался.

В БД по-прежнему три инцидента; дубликат не вставлен и повторное уведомление не отправлено.

#### Сценарий 3.6. Список открытых инцидентов

> Покажи список открытых инцидентов

Фактический ответ Hermes:

```text
Открытые инциденты:
#3 [HIGH] Не работает CRM — NEW
#2 [LOW] Мерцает монитор — NEW
#1 [CRITICAL] Сервер Git недоступен — NEW
```

#### Сценарий 3.7. Отчёт за сегодня

> Сформируй отчёт за сегодня

Фактический ответ Hermes:

> Отчёт за 25.12.2026: новых 3, закрытых 0, открытых 3, критических 1.

Числа взяты из реального ответа `get_incident_report` по SQLite.

## Сводная эволюция возможностей

| Возможность | Этап 1. Базовый диспетчер | Этап 2. CLIPS | Этап 3. Hermes + LLM |
|---|---|---|---|
| Приём входящих | команда/форма | структурированный ввод | произвольный русский текст в Telegram |
| Понимание формулировки | нет | нет | LLM извлекает факты, задаёт вопросы |
| Приоритет | вручную | правила CLIPS, детерминированно | правила CLIPS; LLM не может его назначить |
| Объяснение | нет | причины и сработавшие правила | причины CLIPS пересказывает пользователю |
| Уведомления | вручную/нет | по решению CLIPS | автоматически при регистрации + повтор + защита от дублей |
| Хранение | SQLite, простая таблица | SQLite + история | SQLite + история + аудит уведомлений |
| Дубликаты | не проверяются | эвристика по ключу | эвристика по ключу, модель сообщает пользователю |
| Отчёты | простая выборка | SQLite-отчёт | отчёт по запросу на естественном языке + ежедневная отправка |
| Автоматизация | нет | ручной запуск | фоновая проверка уведомлений и дневной отчёт без участия пользователя |
| Замена LLM | не применимо | не применимо | провайдер/модель настраиваются в Hermes |

## Проверка реального Telegram и что осталось для эксплуатации

- `hermes mcp test it_support` с рабочей конфигурацией Hermes: `Connected (4097ms)`, `Tools discovered: 17`.
- `hermes gateway run` с реальным токеном бота: в журнале Hermes
  `Telegram API transport recovered via 149.154.167.220`, `Connected to Telegram (polling mode)`,
  `telegram connected`. Шлюз был остановлен после проверки (`hermes gateway stop`).
- MCP-сервер не запускает собственный `getUpdates`; в коде обработки входящих нет. Поэтому активен
  только один получатель обновлений — Hermes.
- Боевой чат ответственных `SUPPORT_TELEGRAM_CHAT_ID` не задан: в окружении нет его идентификатора.
  При пустом значении сервер честно возвращает `notification.required=true, sent=false` с ошибкой
  «SUPPORT_TELEGRAM_CHAT_ID не настроен», а не подменяет чат.
- Для полноценной живой демонстрации пользователю нужно: получить API-ключ LLM-провайдера и выполнить
  `hermes model`; указать `TELEGRAM_ALLOWED_USERS` (свой Telegram user id) и `SUPPORT_TELEGRAM_CHAT_ID` в `.env` проекта; запустить
  `start.cmd`; написать боту `@mmcscs253bot`. После этого тот же сценарий 3.1 пройдёт
  через настоящую LLM и реальные Telegram-чаты без изменения кода.

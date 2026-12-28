# Пульс — Telegram Mini App и MCP на Python

Ветка `feature/python-only` содержит сервер FastAPI, Telegram-бота, 17 инструментов
FastMCP и автоматизацию на Python. SQLite хранит заявки и историю, CLIPS через
clipspy определяет приоритет. Браузерные страницы в `miniapp/` готовы к работе.
Для запуска не нужны .NET, Node.js и отдельный сервер базы данных.

## Запуск

Нужны Python 3.11–3.14 с venv и pip, настроенный Hermes Agent и клиент выбранного туннеля.
Для Tunnelhunt нужны `ssh` и `ssh-keygen` из OpenSSH. Для Cloudflare нужен `cloudflared`.
Для Cloudflare установите [cloudflared для Linux или Windows](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/downloads/).
Проверьте `cloudflared --version`. Если программа вне PATH, задайте переменную окружения
`CLOUDFLARED_BIN` с полным путём к исполняемому файлу перед запуском. Для локального
демо, тестов и режима MCP туннель не нужен.

При первом запуске нужен доступ к PyPI. На Windows используйте `python` вместо `python3`.

```bash
git clone -b feature/python-only https://github.com/Komrad1991/cs253-bigProject.git cs253-python
cd cs253-python
install -m 600 .env.example .env
nano .env
hermes model
./start.sh
```

В Windows скопируйте `.env.example` в `.env`, заполните его и откройте `start.cmd`.
Обе команды вызывают `start.py`, который создаёт .venv, устанавливает зависимости,
запускает тесты и подключает Python-сервер к Hermes. Если уже активно другое виртуальное
окружение, скрипт использует его. Для остановки нажмите Ctrl+C.

| Настройка в .env | Назначение |
|---|---|
| TELEGRAM_BOT_TOKEN | Токен бота из BotFather |
| TELEGRAM_ALLOWED_USERS | Числовые Telegram ID через запятую или `*` для всех пользователей |
| TELEGRAM_ADMIN_IDS | ID администраторов Mini App. Пустое значение закрывает панель для всех |
| TELEGRAM_NOTIFY_USER | 1 включает сообщения о смене статуса автору заявки |
| SUPPORT_TELEGRAM_CHAT_ID | Чат ответственных для уведомлений и отчётов |
| INCIDENT_DB_PATH | По умолчанию Data/incidents.db, путь относительно .env |
| PULSE_LMSTUDIO | 1 запускает LM Studio при наличии lms и модели google/gemma-4-e4b. В Hermes выберите pulse-gemma на http://127.0.0.1:1234/v1 |

Бот получает сообщения через getUpdates и хранит offset в SQLite. Команды
`/app` и `/start` в личных чатах выдают кнопку приложения независимо от допуска к Hermes.
Остальные сообщения разрешённых пользователей передаются в `hermes chat --oneshot --quiet`.
Каждый запрос обрабатывается отдельно. При `TELEGRAM_ALLOWED_USERS=*` любой пользователь
может обратиться к Hermes, в том числе в группах, и использовать доступные агенту
инструменты, включая работу с чужими заявками. Права администратора Mini App
по-прежнему задаются только через `TELEGRAM_ADMIN_IDS`. Для закрытого бота укажите
список доверенных ID. После изменения .env перезапустите бота.

### Выбор туннеля Mini App

Задайте в `.env` значение `PULSE_TUNNEL=tunnelhunt`, `PULSE_TUNNEL=cloudflare` (по умолчанию) или `PULSE_TUNNEL=tuna`.
Для смены туннеля остановите «Пульс» через Ctrl+C и запустите снова.
Разовый параметр `--tunnel` имеет приоритет над переменной окружения и файлом `.env`.

| Система | Tunnelhunt | Cloudflare | Tuna |
| --- | --- | --- |
| Linux / macOS | `./start.sh --tunnel tunnelhunt` | `./start.sh --tunnel cloudflare` | `./start.sh --tunnel tuna` |
| Windows | `.\start.cmd --tunnel tunnelhunt` | `.\start.cmd --tunnel cloudflare` | `.\start.cmd --tunnel tuna` |

Tunnelhunt подключается к `guest@tunnelhunt.ru` по SSH на порту 2222.
При первом запуске скрипт создаёт отдельный ключ `artifacts/tunnel_key`.
Журнал подключения сохраняется в `artifacts/hunt.log` или `artifacts/tuna.log`. Cloudflared для этого режима не нужен.

### Tuna

Установите [клиент Tuna](https://tuna.am/en/docs/tunnels/http/) и авторизуйте его командой `tuna login`.
В `.env` задайте `PULSE_TUNNEL=tuna`. Для запуска скрипт вызывает `tuna http http://127.0.0.1:8766 --inspect=false`, читает HTTPS-адрес из журнала `artifacts/tuna.log` и автоматически обновляет кнопку Mini App.
Tuna предоставляет бесплатный постоянный поддомен. Чтобы его использовать, задайте имя, выданное вашему аккаунту, в `TUNA_SUBDOMAIN`.

### Cloudflare Quick Tunnel

Скрипт сам запускает `cloudflared tunnel --url http://127.0.0.1:8766`.
[Quick Tunnel](https://developers.cloudflare.com/tunnel/get-started/quick-tunnels/)
выдаёт временную общедоступную ссылку HTTPS на trycloudflare.com без аккаунта и домена.
Режим предназначен для разработки и тестирования. Доступ к данным защищён авторизацией Telegram.

### Оба режима

После проверки адреса скрипт сохраняет его в TELEGRAM_MINI_APP_URL и обновляет кнопку
«Заявки». При ошибке Telegram повторяет обновление через 15 секунд. Если процесс туннеля
завершился, за 5 минут не выдал адрес или выданный адрес недоступен 5 минут подряд,
скрипт перезапускает туннель. При смене адреса запросите свежую кнопку через /app.
После остановки туннеля старая ссылка перестаёт работать.

Журналы находятся в `artifacts/live.log`, `artifacts/polling.log` и `artifacts/cloudflared.log` либо `artifacts/hunt.log` или `artifacts/tuna.log`.
На Linux журнал туннеля можно посмотреть командой `tail -F artifacts/cloudflared.log`.

Администратор определяется по ID из подписанного Telegram initData. Сервер
защищает /desk, /api/admin/panel, общую очередь и смену статусов. Пользователь
может читать только свои заявки. Заявки без привязки владельца видны дежурным.

## Переход с предыдущей версии

Остановите прежний процесс и Telegram Gateway перед подключением того же бота.
Сохраните резервную копию базы. Перенесите .env и каталог Data в новую папку
или задайте абсолютный INCIDENT_DB_PATH. Схема версии 1, привязки владельцев,
история и offset сохраняются. Не переносите .venv, bin, dist и obj.
Старый экспериментальный файл backend/pulse.db имеет другую схему.

При настройке Hermes создаётся резервная копия config.yaml. Если существующие
разделы конфликтуют, объедините их с it_support.generated.yaml в каталоге Hermes
и используйте `./start.sh --skip-hermes-setup`. Вручную можно зарегистрировать
`it_support` с командой абсолютного пути к Python из .venv и аргументами
`/путь/mcp_server.py --env-file /путь/.env`. Не запускайте второй getUpdates.

## Режимы и проверки

```bash
./start.sh --skip-launch   # установка зависимостей и тесты без подключения бота
./start.sh --mode demo     # локальная демонстрация, отдельная Data/demo.db
./start.sh --mode mcp      # только локальный MCP через stdio
.venv/bin/python check_app.py
```

В демо откройте http://127.0.0.1:8765/ или http://127.0.0.1:8765/?demo=2
для роли администратора. Демо предназначено только для локального использования.
Проверка check_app.py требует свободный порт 8766 и использует временную БД,
тестовую подпись и локальный имитатор Telegram. В Windows используйте
`.venv\Scripts\python.exe check_app.py`.

Почта настраивается через MAIL_USERNAME, MAIL_PASSWORD, IMAP_HOST и SMTP_HOST.
Используйте TLS или STARTTLS. Для ограничения адресатов задайте MAIL_ALLOWED_TO
через запятую. Автоматические уведомления и время отчётов задаются в .env.example.

## Разработка

- backend/core.py и schema.sql — данные, CLIPS, история, отчёты и уведомления.
- backend/server.py и channels.py — MCP, Telegram, IMAP и SMTP.
- backend/polling.py — единственный цикл получения сообщений и автоматизация.
- backend/api.py — авторизация и HTTP API приложения.
- miniapp/index.html и admin.html — основное приложение и панель дежурного.
- frontend/ — исходники дополнительного интерфейса /desk. Только для его изменения
  нужны Node.js 22.12+ и npm. Выполните в frontend команду `npm ci && npm run build`,
  затем скопируйте dist/index.html в miniapp/desk.html.
- Тесты CLIPS находятся в ClipsEngine/tests, проверки сервера — в tests.

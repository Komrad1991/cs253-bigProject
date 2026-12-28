"""The single Telegram consumer. Hermes runs independent stdio MCP sessions."""

import hashlib
import os
import subprocess
import time
import threading
from urllib.parse import urlparse
from dotenv import dotenv_values
from . import core as s
from .access import parse_allowed_users
from .channels import telegram
from .server import telegram_get_updates, check_open_incidents, send_daily_report


def answer(text):
    command = [
        os.getenv("HERMES_EXE", "hermes"),
        "chat",
        "--oneshot",
        "--quiet",
        "--query=" + text,
    ]
    try:
        result = subprocess.run(
            command,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            timeout=180,
            check=True,
            encoding="utf-8",
            env=dict(os.environ, IT_SUPPORT_ONESHOT="1", PYTHONUTF8="1"),
        )
        if result.stdout.strip():
            return result.stdout.strip()
    except (OSError, ValueError, subprocess.SubprocessError) as exc:
        print("Hermes:", type(exc).__name__, flush=True)
    return "Не удалось получить ответ от Hermes. Попробуйте позже."


def reply(chat, text, **options):
    for pos in range(0, len(text), 4000):
        for attempt in range(3):
            try:
                telegram(
                    "sendMessage", chat_id=chat, text=text[pos : pos + 4000], **options
                )
                break
            except RuntimeError:
                if attempt == 2:
                    print("Не удалось доставить ответ", flush=True)
                    return
                time.sleep(2**attempt)


def handle(update, allowed):
    msg = update.get("message", {})
    sender = msg.get("from", {})
    user = sender.get("id")
    chat = msg.get("chat", {})
    text = (msg.get("text") or msg.get("caption") or "").strip()
    if not text or not user or sender.get("is_bot") or not chat.get("id"):
        return
    if (
        chat.get("type") == "private"
        and chat["id"] == user
        and text in ("/app", "/start", "/start miniapp")
    ):
        url = (
            dotenv_values(s.SETTINGS).get(
                "TELEGRAM_MINI_APP_URL", s.env("TELEGRAM_MINI_APP_URL", "")
            )
            or ""
        )
        if urlparse(url).scheme != "https" or not urlparse(url).hostname:
            reply(user, "Приложение пока недоступно. Повторите /app через минуту.")
            return
        button = {"text": "Открыть заявки", "web_app": {"url": url}}
        reply(
            user,
            "Откройте приложение кнопкой ниже. Для обновления ссылки отправьте /app.",
            reply_markup={"inline_keyboard": [[button]]},
        )
        try:
            telegram("setChatMenuButton", chat_id=user, menu_button={"type": "default"})
        except RuntimeError:
            print("Меню не обновлено", flush=True)
    elif allowed is None or user in allowed:
        reply(chat["id"], answer(text))


def automate():
    while True:
        try:
            if s.env("SUPPORT_AUTO_NOTIFY", "true").lower() == "true":
                check_open_incidents()
            today = s.now()[:10]
            with s.db() as c:
                last = s.meta(c, "LastDailyReportDate")
            if (
                s.env("AUTOMATION_DAILY_REPORT_ENABLED", "true").lower() == "true"
                and last != today
                and s.now()[11:16] >= s.env("AUTOMATION_DAILY_REPORT_TIME", "09:00")
                and send_daily_report(today)["sent"]
            ):
                with s.db() as c:
                    s.save(c, "LastDailyReportDate", today)
        except Exception as exc:
            print("Ошибка автоматизации:", type(exc).__name__, flush=True)
        time.sleep(60 * max(1, int(s.env("AUTOMATION_CHECK_INTERVAL_MINUTES", "5"))))


def main():
    try:
        allowed = parse_allowed_users(s.env("TELEGRAM_ALLOWED_USERS", ""))
    except ValueError as exc:
        print(exc, flush=True)
        raise SystemExit(2)
    token = s.env("TELEGRAM_BOT_TOKEN", "")
    if not token:
        raise SystemExit(2)
    key = "telegram.offset." + hashlib.sha256(token.encode()).hexdigest()[:16].upper()
    with s.db() as c:
        offset = int(s.meta(c, key) or 0)
    if s.env("AUTOMATION_ENABLED", "true").lower() == "true" and s.env(
        "SUPPORT_TELEGRAM_CHAT_ID"
    ):
        threading.Thread(target=automate, daemon=True).start()
    while True:
        try:
            for update in telegram_get_updates(offset or None, 1, 20)["updates"]:
                handle(update, allowed)
                offset = update["update_id"] + 1
                with s.db() as c:
                    s.save(c, key, offset)
        except RuntimeError:
            print("Нет связи с Telegram. Повтор через 5 секунд.", flush=True)
            time.sleep(5)


if __name__ == "__main__":
    main()

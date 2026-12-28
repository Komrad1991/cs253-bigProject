"""Local privileged MCP for the operator and the trusted channel worker."""

import json
from mcp.server.fastmcp import FastMCP

from . import channels as ch
from . import core as s
from .core import env

mcp = FastMCP("pulse")
for fn in [
    ch.email_list_folders,
    ch.email_list_messages,
    ch.email_read_message,
    ch.email_send,
]:
    mcp.tool()(fn)


@mcp.tool()
def telegram_get_me():
    """Проверить авторизацию Telegram-бота и вернуть его профиль."""
    return ch.telegram("getMe")


@mcp.tool()
def telegram_get_chat(chat_id: str):
    """Получить сведения о чате по идентификатору."""
    return ch.telegram("getChat", chat_id=chat_id)


@mcp.tool()
def telegram_get_updates(
    offset: int | None = None, limit: int = 20, poll_timeout_seconds: int = 0
):
    """Получить входящие события Telegram. Вызывает один обработчик, offset равен последнему update_id плюс один."""
    if env("IT_SUPPORT_ONESHOT") == "1":
        raise ValueError("Опрос уже выполняется")
    updates = ch.telegram(
        "getUpdates",
        offset=offset,
        limit=max(1, min(100, limit)),
        timeout=max(0, min(45, poll_timeout_seconds)),
        allowed_updates=["message"],
    )
    return {
        "updates": updates,
        "update_count": len(updates),
        "next_offset": max((u["update_id"] + 1 for u in updates), default=None),
    }


@mcp.tool()
def telegram_send_message(
    chat_id: str,
    text: str,
    parse_mode: str | None = None,
    disable_notification: bool = False,
    disable_web_page_preview: bool = False,
    open_app: bool = False,
):
    """Отправить текст в подтверждённый чат Telegram. open_app добавляет кнопку Mini App в личном чате."""
    if not chat_id or not text.strip() or len(text) > 4096:
        raise ValueError("Проверьте чат и текст")
    markup = None
    url = env("TELEGRAM_MINI_APP_URL", "")
    if open_app and url.startswith("https://") and chat_id.isdigit():
        markup = {
            "inline_keyboard": [[{"text": "Открыть Пульс", "web_app": {"url": url}}]]
        }
    return ch.telegram(
        "sendMessage",
        reply_markup=markup,
        chat_id=chat_id,
        text=text,
        parse_mode=parse_mode,
        disable_notification=disable_notification,
        disable_web_page_preview=disable_web_page_preview,
    )


@mcp.tool()
def server_status():
    """Проверить настройки без сетевых вызовов и раскрытия секретов."""
    return dict(
        telegram=bool(env("TELEGRAM_BOT_TOKEN")),
        mail=all(
            env(k) for k in ["MAIL_USERNAME", "MAIL_PASSWORD", "IMAP_HOST", "SMTP_HOST"]
        ),
        openrouter=bool(env("OPENROUTER_API_KEY")),
        database=s.DB.exists(),
        rules=len(list((s.ROOT / "ClipsEngine/rules").glob("*.clp"))),
    )


@mcp.tool()
def create_incident(
    title: str,
    description: str,
    category: str,
    service_name: str,
    affected_scope: str,
    service_status: str,
    reported_by: str | None = None,
):
    """Регистрирует инцидент. Приоритет вычисляется только CLIPS."""
    f = s.Facts(**{k: v for k, v in locals().items() if k in s.Facts.model_fields})
    i, duplicate = s.create(f, reported_by or "MCP")
    item = s.get(i)
    return dict(
        incident=item,
        decision=item["decision"],
        duplicate=duplicate,
        notification=dict(
            sent=bool(item["notification_sent_at"]),
            required=item["decision"]["notify_required"],
        ),
    )


@mcp.tool()
def get_incident(incident_id: int):
    """Получить карточку заявки, причины решения CLIPS и историю статусов."""
    return s.get(incident_id)


@mcp.tool()
def list_incidents(
    priority: str | None = None,
    category: str | None = None,
    status: str | None = None,
    service_name: str | None = None,
    open_only: bool = False,
    limit: int = 20,
):
    """Найти заявки по приоритету, категории, статусу, сервису. open_only исключает закрытые."""
    rows = s.listing(
        priority=priority, category=category, status=status, service_name=service_name
    )
    selected = [r for r in rows if not open_only or r["status"] != "CLOSED"][
        : max(1, min(limit, 200))
    ]
    return json.dumps(selected, ensure_ascii=False)


@mcp.tool()
def update_incident_status(
    incident_id: int,
    status: str,
    comment: str | None = None,
    changed_by: str | None = None,
):
    """Изменить статус с проверкой перехода. Значения NEW, IN_PROGRESS, RESOLVED, CLOSED."""
    return s.change(incident_id, status.upper(), changed_by or "MCP", comment)


@mcp.tool()
def notify_telegram_support(incident_id: int):
    """Отправить уведомление дежурному, если это разрешили правила CLIPS."""
    return s.notify(incident_id)


@mcp.tool()
def get_incident_report(from_date: str | None = None, to_date: str | None = None):
    """Сводка по заявкам за включительный период в формате YYYY-MM-DD. По умолчанию за сегодня."""
    report = s.report(from_date, to_date)
    return {"period": report["start"] + " — " + report["end"], "report": report}


@mcp.tool()
def check_open_incidents():
    """Проверить незакрытые заявки и поставить недостающие уведомления в очередь."""
    return [
        notify_telegram_support(t["id"])
        for t in s.listing()
        if t["status"] in ("NEW", "IN_PROGRESS")
        and t["decision"]["notify_required"]
        and not t["notification_sent_at"]
    ]


@mcp.tool()
def send_daily_report(date: str | None = None):
    """Отправить отчёт за указанную дату YYYY-MM-DD или за сегодня."""
    r = s.report(date, date)
    text = f"Отчёт за {r['end']} · новых {r['total']} · открыто {r['open_count']}\nСрочные: {r['urgent']}"
    return {**r, "sent": bool(s.send(env("SUPPORT_TELEGRAM_CHAT_ID"), text))}


if __name__ == "__main__":
    mcp.run()

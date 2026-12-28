import imaplib
import logging
import smtplib
import ssl
from contextlib import contextmanager
from email import message_from_bytes, policy
from email.message import EmailMessage
from email.utils import make_msgid, parseaddr, formataddr

import httpx

from .core import env

# Telegram includes the bot token in the URL. Keep request URLs out of stdio logs.
logging.getLogger("httpx").setLevel(logging.WARNING)


def required(key):
    if not env(key):
        raise ValueError(f"Не настроен {key}")
    return env(key)


def telegram(method, **data):
    token = required("TELEGRAM_BOT_TOKEN")
    try:
        r = httpx.post(
            env("TELEGRAM_API_BASE_URL", "https://api.telegram.org").rstrip("/")
            + f"/bot{token}/{method}",
            json={k: v for k, v in data.items() if v is not None},
            timeout=max(
                int(env("TELEGRAM_TIMEOUT_SECONDS", "25")), data.get("timeout", 0) + 5
            ),
        )
        if r.is_success:
            return r.json()["result"]
    except (httpx.HTTPError, ValueError, KeyError):
        pass
    raise RuntimeError("Telegram недоступен или отклонил запрос")


@contextmanager
def mailbox(folder=None):
    secure = env("IMAP_SECURITY", "SslOnConnect").lower()
    client = imaplib.IMAP4_SSL if secure == "sslonconnect" else imaplib.IMAP4
    with client(
        required("IMAP_HOST"),
        int(env("IMAP_PORT", "993")),
        timeout=int(env("MAIL_TIMEOUT_SECONDS", "30")),
    ) as m:
        if secure != "sslonconnect":
            m.starttls(ssl_context=ssl.create_default_context())
        m.login(required("MAIL_USERNAME"), required("MAIL_PASSWORD"))
        if folder and m.select(folder, readonly=True)[0] != "OK":
            raise ValueError("Нет такой папки")
        yield m


def email_list_folders():
    """Получить список папок почтового ящика поддержки по IMAP."""
    with mailbox() as m:
        return [s.decode(errors="replace") for s in m.list()[1]]


def email_list_messages(
    folder: str = "INBOX",
    limit: int = 10,
    unread_only: bool = False,
    after_uid: int | None = None,
):
    """Получить заголовки писем с UID. Для чтения тела вызвать email_read_message."""
    with mailbox(folder) as m:
        ids = m.uid("search", None, "UNSEEN" if unread_only else "ALL")[1][0].split()
        out = []
        size = max(1, min(100, limit))
        page = (
            ids[-size:]
            if after_uid is None
            else [x for x in ids if int(x) > after_uid][:size]
        )
        for uid in reversed(page):
            header = m.uid(
                "fetch",
                uid,
                "(BODY.PEEK[HEADER.FIELDS (FROM SUBJECT DATE MESSAGE-ID)])",
            )[1][0][1]
            msg = message_from_bytes(header, policy=policy.default)
            out.append(
                dict(
                    uid=int(uid),
                    sender=str(msg["From"]),
                    subject=str(msg["Subject"]),
                    date=str(msg["Date"]),
                    message_id=msg["Message-ID"],
                )
            )
        return out


def email_read_message(uid: int, folder: str = "INBOX", max_body_chars: int = 4000):
    """Прочитать текст сообщения в выбранной папке по UID без изменения флага прочтения."""
    with mailbox(folder) as m:
        raw = m.uid("fetch", str(int(uid)), "(BODY.PEEK[])")[1]
        if not raw or not isinstance(raw[0], tuple):
            raise ValueError("Письмо не найдено")
        msg = message_from_bytes(raw[0][1], policy=policy.default)
        part = msg.get_body(preferencelist=("plain", "html"))
        text = part.get_content() if part else ""
        if part and part.get_content_type() == "text/html":
            import re

            text = re.sub("<[^>]+>", " ", text)
        return dict(
            uid=uid,
            sender=parseaddr(str(msg["From"]))[1].lower(),
            subject=str(msg["Subject"] or ""),
            body=text[: max(1, min(max_body_chars, 16000))],
            message_id=msg["Message-ID"],
            references=str(msg["References"] or msg["In-Reply-To"] or ""),
            auto=msg.get("Auto-Submitted", "no") != "no",
            attachments=[p.get_filename() for p in msg.iter_attachments()],
        )


def send(to, subject, body, cc=None, bcc=None, is_html=False, thread=None):
    msg = EmailMessage()
    username = required("MAIL_USERNAME")
    msg["From"] = formataddr((env("MAIL_FROM_NAME", ""), env("MAIL_FROM") or username))
    msg["To"] = ", ".join(to)
    msg["Subject"] = subject
    msg["Message-ID"] = make_msgid()
    msg["Auto-Submitted"] = "auto-generated"
    if thread:
        msg["References"] = msg["In-Reply-To"] = thread
    if cc:
        msg["Cc"] = ", ".join(cc)
    msg.set_content(body, subtype="html" if is_html else "plain")
    port = int(env("SMTP_PORT", "465"))
    implicit = (
        env("SMTP_SECURITY", "SslOnConnect" if port == 465 else "StartTls").lower()
        == "sslonconnect"
    )
    ctx = ssl.create_default_context()
    host = required("SMTP_HOST")
    with (
        smtplib.SMTP_SSL(
            host, port, context=ctx, timeout=int(env("MAIL_TIMEOUT_SECONDS", "30"))
        )
        if implicit
        else smtplib.SMTP(host, port, timeout=int(env("MAIL_TIMEOUT_SECONDS", "30")))
    ) as client:
        if not implicit:
            client.starttls(context=ctx)
        client.login(username, required("MAIL_PASSWORD"))
        refused = client.send_message(msg, to_addrs=to + (cc or []) + (bcc or []))
    return dict(message_id=msg["Message-ID"], refused=len(refused))


def email_send(
    to: list[str],
    subject: str,
    body: str,
    cc: list[str] | None = None,
    bcc: list[str] | None = None,
    is_html: bool = False,
):
    """Отправить письмо по SMTP. Если задан MAIL_ALLOWED_TO, разрешены только адреса из списка."""
    allowed = {
        v.strip().lower() for v in env("MAIL_ALLOWED_TO", "").split(",") if v.strip()
    }
    if (
        not to
        or allowed
        and any(addr.lower() not in allowed for addr in to + (cc or []) + (bcc or []))
    ):
        raise ValueError("Адресат отсутствует в MAIL_ALLOWED_TO")
    return send(to, subject, body, cc, bcc, is_html)

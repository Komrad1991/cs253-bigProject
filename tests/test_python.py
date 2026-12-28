import asyncio
import os
import sys
import tempfile
from pathlib import Path
import pytest
from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client

work = tempfile.TemporaryDirectory()
os.environ.update(
    INCIDENT_DB_PATH=str(Path(work.name) / "test.db"),
    SUPPORT_AUTO_NOTIFY="false",
    TELEGRAM_NOTIFY_USER="0",
    TELEGRAM_BOT_TOKEN="test",
    SUPPORT_TELEGRAM_CHAT_ID="",
    INCIDENT_CRITICAL_SERVICES="Git",
)
from backend import core as s, polling, server

facts = dict(
    title="Git недоступен",
    description="Ошибка 503 у всей команды",
    service_name="Git",
    category="Server",
    affected_scope="team",
    service_status="unavailable",
)


def test_incident():
    item = server.create_incident(**facts)["incident"]
    assert item["priority"] == "CRITICAL"
    assert server.create_incident(**facts)["duplicate"]
    assert s.listing("123") == []
    assert server.list_incidents(priority="critical")
    assert server.get_incident_report()["report"]["total"] == 1
    with pytest.raises(ValueError):
        s.change(item["id"], "RESOLVED", "agent")
    assert (
        s.change(item["id"], "IN_PROGRESS", "agent")["history"][-1]["status"]
        == "IN_PROGRESS"
    )


def test_commands(monkeypatch):
    calls = []
    monkeypatch.setattr(
        polling, "telegram", lambda method, **p: calls.append((method, p))
    )
    monkeypatch.setattr(polling, "answer", lambda text: "ok")
    monkeypatch.setattr(
        polling,
        "dotenv_values",
        lambda p: {"TELEGRAM_MINI_APP_URL": "https://app.test"},
    )

    def ask(text, allowed=()):
        polling.handle(
            {
                "message": {
                    "from": {"id": 12},
                    "chat": {"id": 12, "type": "private"},
                    "text": text,
                }
            },
            allowed,
        )

    ask("private")
    assert not calls
    ask("/app")
    assert (
        calls[0][1]["reply_markup"]["inline_keyboard"][0][0]["web_app"]["url"]
        == "https://app.test"
    )
    assert calls[1][0] == "setChatMenuButton"
    ask("blocked", polling.parse_allowed_users("11, 13"))
    assert len(calls) == 2
    ask("hello", polling.parse_allowed_users("11, 12"))
    ask("public", polling.parse_allowed_users(" * "))
    assert len(calls) == 4
    assert calls[-1][1]["text"] == "ok"


def test_stdio(tmp_path):
    async def check():
        params = StdioServerParameters(
            command=sys.executable,
            args=["mcp_server.py"],
            env=dict(os.environ, INCIDENT_DB_PATH=str(tmp_path / "mcp.db")),
        )
        async with stdio_client(params) as streams, ClientSession(*streams) as session:
            await session.initialize()
            assert len((await session.list_tools()).tools) == 17
            r = await session.call_tool("create_incident", facts)
            assert not r.isError and "CRITICAL" in str(r.content)
            assert not (await session.call_tool("list_incidents", {})).isError

    asyncio.run(check())


def test_mail(monkeypatch):
    from unittest.mock import MagicMock
    from backend import channels

    for name, value in dict(
        MAIL_USERNAME="sender@example.test",
        MAIL_PASSWORD="test",
        MAIL_ALLOWED_TO="allowed@example.test",
        SMTP_HOST="smtp.test",
        SMTP_SECURITY="SslOnConnect",
        IMAP_HOST="imap.test",
        IMAP_SECURITY="SslOnConnect",
    ).items():
        monkeypatch.setenv(name, value)
    smtp = MagicMock()
    monkeypatch.setattr(channels.smtplib, "SMTP_SSL", smtp)
    with pytest.raises(ValueError):
        channels.email_send(["wrong@example.test"], "test", "text")
    channels.email_send(["allowed@example.test"], "test", "text")
    smtp.return_value.__enter__.return_value.send_message.assert_called_once()
    imap = MagicMock()
    monkeypatch.setattr(channels.imaplib, "IMAP4_SSL", imap)
    box = imap.return_value.__enter__.return_value
    box.select.return_value = ("OK", [])
    box.uid.return_value = (
        "OK",
        [(b"1", b"From: a@example.test\r\nSubject: example\r\n\r\nhello")],
    )
    assert channels.email_read_message(1)["body"] == "hello"
    box.select.assert_called_once_with("INBOX", readonly=True)


def test_notification_retry(monkeypatch):
    from backend import channels

    monkeypatch.setenv("SUPPORT_TELEGRAM_CHAT_ID", "123")
    item = server.create_incident(**{**facts, "title": "Авария Git"})["incident"]
    sent = []

    def mock(method, **data):
        sent.append(data)
        if len(sent) == 1:
            raise RuntimeError()
        return {"message_id": 22}

    monkeypatch.setattr(channels, "telegram", mock)
    assert s.notify(item["id"])["state"] == "failed"
    assert s.notify(item["id"])["state"] == "sent"
    assert s.notify(item["id"])["state"] == "skipped"
    assert len(sent) == 2

@pytest.mark.parametrize("value", ["", " ", "12,*", "*,12", "0", "-1", "12,", "bad"])
def test_invalid_access(value):
    with pytest.raises(ValueError):
        polling.parse_allowed_users(value)

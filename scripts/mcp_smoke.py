"""End-to-end smoke test of the TelegramMailMcp stdio server.

By default it expects the local demo stand (tools/MockIntegrations) to be running
and its generated .env to be present in the repository root. It speaks raw MCP
JSON-RPC over stdin/stdout, so it verifies the protocol boundary as well as the
Telegram/email integrations behind it.
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parent.parent
IS_WINDOWS = sys.platform.startswith("win")
DEFAULT_EXE = ROOT / "dist" / "ItSupportMcp" / ("TelegramMailMcp.exe" if IS_WINDOWS else "TelegramMailMcp")
EXPECTED_TOOLS = {
    "server_status",
    "telegram_get_me",
    "telegram_get_chat",
    "telegram_get_updates",
    "telegram_send_message",
    "email_list_folders",
    "email_list_messages",
    "email_read_message",
    "email_send",
    "create_incident",
    "get_incident",
    "list_incidents",
    "update_incident_status",
    "notify_telegram_support",
    "get_incident_report",
    "check_open_incidents",
    "send_daily_report",
}


class McpProcess:
    def __init__(self, executable: Path, cwd: Path, server_args: list[str] | None = None):
        self.process = subprocess.Popen(
            [str(executable), *(server_args or [])],
            cwd=str(cwd),
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
        self.next_id = 0

    def notify(self, method: str, params: dict | None = None) -> None:
        message = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            message["params"] = params
        self._write(message)

    def request(self, method: str, params: dict | None = None) -> dict:
        self.next_id += 1
        request_id = self.next_id
        self._write({"jsonrpc": "2.0", "id": request_id, "method": method, "params": params or {}})
        while True:
            line = self.process.stdout.readline()
            if not line:
                stderr = self.process.stderr.read()
                raise RuntimeError(f"Server closed stdout while waiting for {method}. stderr: {stderr[:2000]}")
            message = json.loads(line)
            if message.get("id") == request_id:
                if "error" in message:
                    raise RuntimeError(f"JSON-RPC error for {method}: {message['error']}")
                return message["result"]

    def call(self, name: str, arguments: dict | None = None) -> tuple[bool, str]:
        result = self.request("tools/call", {"name": name, "arguments": arguments or {}})
        text = "\n".join(block.get("text", "") for block in result.get("content", []) if block.get("type") == "text")
        return bool(result.get("isError", False)), text

    def _write(self, message: dict) -> None:
        assert self.process.stdin is not None
        self.process.stdin.write(json.dumps(message, ensure_ascii=False) + "\n")
        self.process.stdin.flush()

    def close(self) -> tuple[int, str]:
        assert self.process.stdin is not None
        self.process.stdin.close()
        try:
            code = self.process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.process.kill()
            code = self.process.wait(timeout=5)
        stderr = self.process.stderr.read()
        return code, stderr


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", default=str(DEFAULT_EXE))
    parser.add_argument("--unconfigured", action="store_true", help="Verify graceful behaviour without .env")
    parser.add_argument("--env-file", default=None, help="Explicit .env file passed to the server")
    args = parser.parse_args()

    executable = Path(args.exe).resolve()
    if not executable.is_file():
        print(f"FAIL: executable not found: {executable}")
        return 2

    if not args.unconfigured:
        for suffix in ("", "-wal", "-shm"):
            (ROOT / "Data" / f"mcp-smoke.db{suffix}").unlink(missing_ok=True)

    cwd = ROOT
    temp: tempfile.TemporaryDirectory[str] | None = None
    if args.unconfigured:
        temp = tempfile.TemporaryDirectory(prefix="telegram-mail-mcp-unconfigured-")
        cwd = Path(temp.name)

    server_args = ["--env-file", str(Path(args.env_file).resolve())] if args.env_file else []
    mcp = McpProcess(executable, cwd, server_args)
    checks = 0

    def check(condition: bool, label: str) -> None:
        nonlocal checks
        checks += 1
        if not condition:
            raise AssertionError(label)
        print(f"PASS {checks:02d}: {label}")

    try:
        init = mcp.request(
            "initialize",
            {
                "protocolVersion": "2025-06-18",
                "capabilities": {},
                "clientInfo": {"name": "telegram-mail-smoke", "version": "1.0.0"},
            },
        )
        mcp.notify("notifications/initialized")
        check(init["serverInfo"]["name"] == "telegram-mail-mcp", "initialize: serverInfo.name")
        check("tools" in init["capabilities"], "initialize: tools capability advertised")
        check("Отправка необратима" in init.get("instructions", ""), "initialize: server instructions delivered")

        listed = mcp.request("tools/list")
        tools = {tool["name"]: tool for tool in listed["tools"]}
        check(set(tools) == EXPECTED_TOOLS, f"tools/list: exactly {len(EXPECTED_TOOLS)} expected tools")
        check(all(tool.get("description") for tool in tools.values()), "tools/list: every tool has a description")
        check(tools["email_send"]["inputSchema"]["required"] == ["to", "subject", "body"], "tools/list: email_send schema")
        check(tools["telegram_get_me"]["annotations"]["readOnlyHint"] is True, "tools/list: read-only annotation")
        check(tools["telegram_send_message"]["annotations"]["readOnlyHint"] is False, "tools/list: write annotation")

        is_error, status_text = mcp.call("server_status")
        status = json.loads(status_text)
        check(not is_error and status["server"] == "telegram-mail-mcp", "server_status: local diagnostics")
        check(status["telegram"]["isConfigured"] == (not args.unconfigured), "server_status: Telegram readiness")
        check(status["email"]["smtpConfigured"] == (not args.unconfigured), "server_status: SMTP readiness")
        check(status["email"]["imapConfigured"] == (not args.unconfigured), "server_status: IMAP readiness")
        if not args.unconfigured:
            check(status["support"]["isConfigured"] is True, "server_status: support chat configured")
            check(status["clips"]["rulesDirectoryExists"] is True, "server_status: CLIPS rules present")
            check(status["incidents"]["databaseExists"] is True, "server_status: SQLite database created")
        check("LOCAL_DEMO_TOKEN" not in status_text and "test-app-password" not in status_text, "server_status: secrets absent")

        if args.unconfigured:
            is_error, message = mcp.call("telegram_get_me")
            check(is_error and "TELEGRAM_BOT_TOKEN" in message, "unconfigured: actionable Telegram error")
            is_error, message = mcp.call("email_list_folders")
            check(is_error and "IMAP_HOST" in message, "unconfigured: actionable IMAP error")
            code, stderr = mcp.close()
            check(code == 0, "process exits cleanly on stdin EOF")
            check("LOCAL_DEMO_TOKEN" not in stderr and "test-app-password" not in stderr, "stderr diagnostics contain no demo secrets")
            print(f"OK: {checks} checks passed (unconfigured mode).")
            return 0

        is_error, text = mcp.call("telegram_get_me")
        bot = json.loads(text)
        check(not is_error and bot["username"] == "test_mail_mcp_bot", "telegram_get_me: bot identity")
        check(bot["isBot"] is True and bot["id"] == 987654321, "telegram_get_me: parsed id and is_bot")

        is_error, text = mcp.call("telegram_get_chat", {"chat_id": "@demo_channel"})
        chat = json.loads(text)
        check(not is_error and chat["type"] == "channel" and chat["username"] == "demo_channel", "telegram_get_chat: @username")

        is_error, text = mcp.call("telegram_get_updates", {"limit": 10})
        updates = json.loads(text)
        check(not is_error and updates["updateCount"] == 1 and updates["nextOffset"] == 502, "telegram_get_updates: update and next_offset")
        check(updates["updates"][0]["fromName"] == "Анна К." and "локальное тестовое" in updates["updates"][0]["text"], "telegram_get_updates: UTF-8 message projection")

        is_error, text = mcp.call("telegram_send_message", {"chat_id": "123456789", "text": "Проверка отправки из MCP"})
        sent = json.loads(text)
        check(not is_error and sent["messageId"] == 555 and sent["chatId"] == 123456789, "telegram_send_message: message accepted")

        is_error, text = mcp.call("email_list_folders")
        folders = [item["name"] for item in json.loads(text)["folders"]]
        check(not is_error and folders == ["Archive", "INBOX", "Sent"], "email_list_folders: IMAP folders")

        is_error, text = mcp.call("email_list_messages", {"folder": "INBOX", "limit": 10})
        listing = json.loads(text)
        check(not is_error and listing["totalMatched"] == 3 and listing["returned"] == 3, "email_list_messages: totals")
        check([item["uid"] for item in listing["messages"]] == [103, 102, 101], "email_list_messages: newest first")
        check(listing["messages"][1]["subject"] == "Отчёт за декабрь" and listing["messages"][1]["isSeen"] is True, "email_list_messages: subject and flags")

        is_error, text = mcp.call("email_read_message", {"uid": 102, "folder": "INBOX"})
        letter = json.loads(text)
        check(not is_error and letter["subject"] == "Отчёт за декабрь" and letter["uid"] == 102, "email_read_message: headers")
        check("Итоги декабря" in letter["body"] and "Продажи «выросли»." in letter["body"], "email_read_message: HTML converted to text")
        check("alert(" not in letter["body"] and "<h1>" not in letter["body"], "email_read_message: scripts and tags removed")

        is_error, text = mcp.call("email_read_message", {"uid": 103, "folder": "INBOX", "max_body_chars": 20})
        truncated = json.loads(text)
        check(not is_error and truncated["bodyTruncated"] is True and truncated["attachments"][0]["fileName"] == "report.txt", "email_read_message: truncation and attachment metadata")

        is_error, text = mcp.call("email_send", {
            "to": ["alice@example.test"],
            "cc": ["carol@example.test"],
            "subject": "Отчёт из MCP",
            "body": "Здравствуйте! Это письмо отправлено через MCP-сервер.",
        })
        delivery = json.loads(text)
        check(not is_error and delivery["status"] == "sent" and delivery["to"] == ["alice@example.test"], "email_send: SMTP accepted UTF-8 message")
        check(delivery["cc"] == ["carol@example.test"] and delivery["messageId"], "email_send: Cc and Message-ID returned")

        is_error, text = mcp.call("create_incident", {
            "title": "Мерцает монитор",
            "description": "У одного пользователя немного мерцает монитор",
            "category": "Hardware",
            "service_name": "pc-101",
            "affected_scope": "single_user",
            "service_status": "degraded",
        })
        low = json.loads(text)
        check(
            not is_error
            and low["decision"]["priority"] == "LOW"
            and low["incident"]["priority"] == "LOW"
            and low["notification"]["required"] is False,
            "create_incident: LOW computed by CLIPS",
        )
        low_id = low["incident"]["id"]

        is_error, text = mcp.call("create_incident", {
            "title": "Сервер Git недоступен",
            "description": "Никто из команды не может подключиться к серверу",
            "category": "Server",
            "service_name": "git-server",
            "affected_scope": "team",
            "service_status": "unavailable",
        })
        critical = json.loads(text)
        check(
            not is_error
            and critical["decision"]["priority"] == "CRITICAL"
            and critical["decision"]["notify_required"] is True
            and critical["notification"]["sent"] is True,
            "create_incident: CRITICAL and automatic support notification",
        )
        critical_id = critical["incident"]["id"]

        is_error, text = mcp.call("create_incident", {
            "title": "Сервер Git недоступен",
            "description": "Повторное сообщение о той же проблеме",
            "category": "Server",
            "service_name": "git-server",
            "affected_scope": "team",
            "service_status": "unavailable",
        })
        duplicate = json.loads(text)
        check(
            not is_error and duplicate["duplicate"] is True and duplicate["incident"]["id"] == critical_id,
            "create_incident: duplicate active incident is not inserted",
        )

        is_error, text = mcp.call("list_incidents", {"open_only": True, "limit": 20})
        listing = json.loads(text)
        check(
            not is_error and {item["id"] for item in listing} == {low_id, critical_id},
            "list_incidents: open incidents from SQLite",
        )

        is_error, text = mcp.call("get_incident", {"incident_id": critical_id})
        details = json.loads(text)
        check(
            not is_error
            and details["incident"]["priority"] == "CRITICAL"
            and any(entry["field"] == "NotificationSent" for entry in details["history"]),
            "get_incident: details and notification history",
        )

        is_error, text = mcp.call("update_incident_status", {
            "incident_id": low_id,
            "status": "IN_PROGRESS",
            "comment": "Взято в работу",
        })
        updated = json.loads(text)
        check(not is_error and updated["incident"]["status"] == "IN_PROGRESS", "update_incident_status: valid transition")

        is_error, text = mcp.call("update_incident_status", {"incident_id": low_id, "status": "NEW"})
        check(is_error and "Недопустимый переход" in text, "update_incident_status: invalid transition rejected")

        is_error, text = mcp.call("notify_telegram_support", {"incident_id": low_id})
        check(is_error and "CLIPS" in text, "notify_telegram_support: forbidden by CLIPS decision")

        is_error, text = mcp.call("notify_telegram_support", {"incident_id": critical_id})
        repeated = json.loads(text)
        check(
            not is_error and repeated["sent"] is True and "уже отправлено" in repeated.get("message", ""),
            "notify_telegram_support: idempotent repeated notification",
        )

        is_error, text = mcp.call("get_incident_report")
        report = json.loads(text)
        check(
            not is_error
            and report["report"]["counts"]["newCount"] == 2
            and report["report"]["counts"]["criticalCount"] == 1
            and any(item["id"] == critical_id for item in report["report"]["attention"]),
            "get_incident_report: real SQLite statistics and attention list",
        )

        is_error, text = mcp.call("check_open_incidents")
        pending = json.loads(text)
        check(not is_error and pending["checked"] == 0, "check_open_incidents: no duplicate notification")

        is_error, text = mcp.call("send_daily_report")
        daily = json.loads(text)
        check(not is_error and daily["sent"] is True and "Отчёт по инцидентам" in daily["text"], "send_daily_report: report delivered")

        is_error, text = mcp.call("create_incident", {
            "title": "Что-то не работает",
            "description": "Недостаточно сведений",
            "category": "Network",
            "service_name": "lan",
            "affected_scope": "unknown",
            "service_status": "unknown",
        })
        triage = json.loads(text)
        check(
            not is_error
            and triage["decision"]["priority"] == "NEEDS_TRIAGE"
            and triage["decision"]["requires_clarification"] is True,
            "create_incident: NEEDS_TRIAGE asks for clarification",
        )

        is_error, text = mcp.call("create_incident", {
            "title": "Некорректная категория",
            "description": "Проверка валидации входных данных",
            "category": "Magic",
            "service_name": "demo",
            "affected_scope": "single_user",
            "service_status": "degraded",
        })
        check(is_error and "категория" in text.lower(), "create_incident: invalid category rejected by MCP server")

        is_error, text = mcp.call("telegram_send_message", {"chat_id": "123", "text": "TEST_REJECT"})
        check(is_error and "код 400" in text, "error path: Telegram API rejection becomes MCP tool error")
        check("LOCAL_DEMO_TOKEN" not in text and "[скрыто]" in text, "error path: bot token redacted")

        code, stderr = mcp.close()
        check(code == 0, "process exits cleanly on stdin EOF")
        check("LOCAL_DEMO_TOKEN" not in stderr and "test-app-password" not in stderr, "stderr diagnostics contain no demo secrets")
        print(f"OK: {checks} checks passed.")
        return 0
    except Exception as exc:  # noqa: BLE001 - report any failed check as a test failure
        print(f"FAIL: {exc}")
        if mcp.process.poll() is None:
            mcp.process.kill()
            mcp.process.wait(timeout=5)
        return 1
    finally:
        if temp is not None:
            temp.cleanup()


if __name__ == "__main__":
    raise SystemExit(main())

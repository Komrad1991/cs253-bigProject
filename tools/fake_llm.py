#!/usr/bin/env python3
"""Local OpenAI-compatible TEST DOUBLE for Hermes integration tests.

This is NOT a language model and is not part of the production pipeline. It
exists only to exercise the real Hermes agent loop (tool discovery, tool-call
dispatch, returning the tool result to the model) without a paid provider key.

It understands a small set of Russian demo phrases and answers with either a
clarifying question or a tool call to ``mcp_it_support_*``. Every request is
appended to ``--log`` (JSON Lines) so tests can inspect which tools Hermes
actually offered and called.
"""

from __future__ import annotations

import argparse
import json
import re
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any


def last_user_index(messages: list[dict[str, Any]]) -> int:
    for index in range(len(messages) - 1, -1, -1):
        if messages[index].get("role") == "user":
            return index
    return -1


def text_of(content: Any) -> str:
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        parts = []
        for block in content:
            if isinstance(block, dict) and block.get("type") == "text":
                parts.append(str(block.get("text", "")))
        return "\n".join(parts)
    return ""


def extract_incident(text: str) -> dict[str, str] | None:
    lower = text.lower()
    if "отчёт" in lower or "отчет" in lower:
        return None
    if "открыт" in lower and ("список" in lower or "заявк" in lower or "инцидент" in lower):
        return None

    if "монитор" in lower or "мерца" in lower:
        return {
            "title": "Мерцает монитор",
            "description": text.strip(),
            "category": "Hardware",
            "service_name": "pc-101",
            "affected_scope": "single_user",
            "service_status": "degraded",
        }
    if "сервер" in lower and ("команд" in lower or "никто" in lower or "все" in lower):
        return {
            "title": "Сервер Git недоступен",
            "description": text.strip(),
            "category": "Server",
            "service_name": "git-server",
            "affected_scope": "team",
            "service_status": "unavailable",
        }
    if ("несколько" in lower or "сотрудник" in lower) and (
        "crm" in lower or "приложен" in lower or "не могут" in lower or "не работает" in lower
    ):
        return {
            "title": "Не работает CRM",
            "description": text.strip(),
            "category": "Application",
            "service_name": "crm",
            "affected_scope": "several_users",
            "service_status": "unavailable",
        }
    return None


def tool_choice(user_text: str) -> tuple[str, dict[str, Any]] | None:
    lower = user_text.lower()
    if "открыт" in lower and ("список" in lower or "заявк" in lower or "инцидент" in lower):
        return "list_incidents", {"open_only": True, "limit": 20}
    if "отчёт" in lower or "отчет" in lower:
        return "get_incident_report", {}
    incident = extract_incident(user_text)
    if incident is not None:
        return "create_incident", incident
    return None


def build_assistant(message: dict[str, Any]) -> dict[str, Any]:
    messages = message.get("messages") or []
    tools = {
        (tool.get("function") or {}).get("name")
        for tool in (message.get("tools") or [])
        if isinstance(tool, dict)
    }
    user_index = last_user_index(messages)
    user_text = text_of(messages[user_index].get("content")) if user_index >= 0 else ""
    after = messages[user_index + 1 :] if user_index >= 0 else []
    tool_results = [item for item in after if item.get("role") == "tool"]

    if tool_results:
        result_text = text_of(tool_results[-1].get("content"))
        data = parse_tool_result(result_text)
        return {"role": "assistant", "content": summarize_result(user_text, data, result_text)}

    if not tools:
        # Auxiliary calls (title generation, compression) receive no tool schema.
        return {"role": "assistant", "content": "IT Support: регистрация и сопровождение инцидентов."}

    choice = tool_choice(user_text)
    # Hermes 1.0.8 registers MCP tools as mcp__<server>__<tool>.
    direct_name = f"mcp__it_support__{choice[0]}" if choice else ""
    if choice is not None and direct_name in tools:
        name, arguments = direct_name, choice[1]
        call_id = "call_" + uuid.uuid4().hex[:12]
        return {
            "role": "assistant",
            "content": None,
            "tool_calls": [
                {
                    "id": call_id,
                    "type": "function",
                    "function": {"name": name, "arguments": json.dumps(arguments, ensure_ascii=False)},
                }
            ],
        }

    # Fallback: Hermes' progressive disclosure bridge (tool_search/tool_call).
    if choice is not None and "tool_call" in tools and direct_name not in tools:
        call_id = "call_" + uuid.uuid4().hex[:12]
        bridge_arguments = {"name": direct_name, "arguments": choice[1]}
        return {
            "role": "assistant",
            "content": None,
            "tool_calls": [
                {
                    "id": call_id,
                    "type": "function",
                    "function": {"name": "tool_call", "arguments": json.dumps(bridge_arguments, ensure_ascii=False)},
                }
            ],
        }

    return {
        "role": "assistant",
        "content": (
            "Уточните, пожалуйста: какой сервис или устройство затронуто, сколько пользователей "
            "испытывают проблему и сервис полностью недоступен или работает с ограничениями?"
        ),
    }


def summarize_result(user_text: str, data: Any, raw: str) -> str:
    if isinstance(data, dict) and "incident" in data and "decision" in data:
        incident = data["incident"]
        decision = data["decision"]
        if data.get("duplicate"):
            return (
                f"Похожий инцидент уже зарегистрирован под номером #{incident['id']}; "
                "новый инцидент не создавался."
            )
        lines = [
            f"Инцидент #{incident['id']} зарегистрирован.",
            f"Приоритет: {decision['priority']} (решение CLIPS).",
            "Причины: " + "; ".join(decision.get("reasons", [])),
        ]
        notification = data.get("notification") or {}
        if notification.get("sent"):
            lines.append("Ответственные уведомлены в Telegram.")
        elif decision.get("notify_required"):
            lines.append(
                "Требуется уведомление ответственных, но оно не отправлено: "
                + str(notification.get("error") or "причина не указана")
            )
        elif decision.get("requires_clarification"):
            lines.append("Для классификации нужны дополнительные сведения.")
        return " ".join(lines)

    if isinstance(data, list):
        if not data:
            return "Открытых инцидентов нет."
        rows = [f"#{item['id']} [{item['priority']}] {item['title']} — {item['status']}" for item in data[:10]]
        return "Открытые инциденты:\n" + "\n".join(rows)

    if isinstance(data, dict) and "report" in data:
        counts = data["report"]["counts"]
        return (
            f"Отчёт за {data.get('period')}: новых {counts['newCount']}, закрытых {counts['closedCount']}, "
            f"открытых {counts['openCount']}, критических {counts['criticalCount']}."
        )

    return f"Действие выполнено. Ответ MCP: {raw[:300]}"


def parse_tool_result(result_text: str) -> Any:
    """Hermes wraps MCP output in an <untrusted_tool_result> safety envelope."""
    candidates: list[str] = []
    match = re.search(r"<untrusted_tool_result[^>]*>(.*?)</untrusted_tool_result>", result_text, re.DOTALL)
    if match:
        candidates.append(match.group(1))
    candidates.append(result_text)
    for candidate in candidates:
        text = candidate.strip()
        # Drop leading metadata lines until the first JSON value starts.
        for index, symbol in enumerate(text):
            if symbol in "{[":
                try:
                    value = json.loads(text[index:])
                except json.JSONDecodeError:
                    break
                # Hermes wraps MCP text as {"result": "<tool text>"}.
                if isinstance(value, dict) and set(value.keys()) == {"result"} and isinstance(value["result"], str):
                    inner = parse_tool_result(value["result"])
                    if inner is not None:
                        return inner
                return value
        try:
            return json.loads(text)
        except json.JSONDecodeError:
            continue
    return None


class Handler(BaseHTTPRequestHandler):
    server_version = "FakeLlmTestDouble/1.0"

    def log_message(self, format: str, *args: Any) -> None:  # noqa: A003
        return

    def _send_json(self, payload: dict[str, Any]) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self) -> None:  # noqa: N802
        if self.path.rstrip("/") == "/v1/models":
            self._send_json(
                {"object": "list", "data": [{"id": "fake-it-support", "object": "model", "owned_by": "test-double"}]}
            )
            return
        self.send_response(404)
        self.end_headers()

    def do_POST(self) -> None:  # noqa: N802
        if not self.path.rstrip("/").endswith("/chat/completions"):
            self.send_response(404)
            self.end_headers()
            return

        length = int(self.headers.get("Content-Length", "0"))
        message = json.loads(self.rfile.read(length).decode("utf-8"))
        model = message.get("model", "fake-it-support")
        assistant = build_assistant(message)
        response_id = "chatcmpl-" + uuid.uuid4().hex[:16]
        created = int(time.time())

        log_path: Path | None = getattr(self.server, "log_path", None)
        if log_path is not None:
            tools = [(tool.get("function") or {}).get("name") for tool in (message.get("tools") or [])]
            last_tool = next(
                (text_of(item.get("content")) for item in reversed(message.get("messages") or []) if item.get("role") == "tool"),
                "",
            )
            entry = {
                "at": time.strftime("%Y-%m-%dT%H:%M:%S"),
                "model": model,
                "stream": bool(message.get("stream")),
                "messageRoles": [item.get("role") for item in (message.get("messages") or [])],
                "toolsOffered": tools,
                "lastToolResultPreview": last_tool[:700],
                "assistant": assistant,
            }
            with log_path.open("a", encoding="utf-8") as handle:
                handle.write(json.dumps(entry, ensure_ascii=False) + "\n")

        if not message.get("stream"):
            payload = {
                "id": response_id,
                "object": "chat.completion",
                "created": created,
                "model": model,
                "choices": [
                    {
                        "index": 0,
                        "message": assistant,
                        "finish_reason": "tool_calls" if assistant.get("tool_calls") else "stop",
                    }
                ],
                "usage": {"prompt_tokens": 10, "completion_tokens": 10, "total_tokens": 20},
            }
            self._send_json(payload)
            return

        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream; charset=utf-8")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Connection", "close")
        self.end_headers()

        def emit(chunk: dict[str, Any]) -> None:
            self.wfile.write(f"data: {json.dumps(chunk, ensure_ascii=False)}\n\n".encode("utf-8"))
            self.wfile.flush()

        def delta(delta: dict[str, Any], finish: str | None = None) -> dict[str, Any]:
            return {
                "id": response_id,
                "object": "chat.completion.chunk",
                "created": created,
                "model": model,
                "choices": [{"index": 0, "delta": delta, "finish_reason": finish}],
            }

        emit(delta({"role": "assistant"}))
        if assistant.get("tool_calls"):
            for index, call in enumerate(assistant["tool_calls"]):
                emit(
                    delta(
                        {
                            "tool_calls": [
                                {
                                    "index": index,
                                    "id": call["id"],
                                    "type": "function",
                                    "function": {
                                        "name": call["function"]["name"],
                                        "arguments": call["function"]["arguments"],
                                    },
                                }
                            ]
                        }
                    )
                )
            emit(delta({}, "tool_calls"))
        else:
            content = assistant.get("content") or ""
            step = max(1, len(content) // 4) or 1
            for start in range(0, len(content), step):
                emit(delta({"content": content[start : start + step]}))
            emit(delta({}, "stop"))
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, default=8765)
    parser.add_argument("--log", default=str(Path(__file__).resolve().parent.parent / "artifacts" / "fake-llm-requests.jsonl"))
    args = parser.parse_args()

    log_path = Path(args.log)
    log_path.parent.mkdir(parents=True, exist_ok=True)
    server = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    server.log_path = log_path  # type: ignore[attr-defined]
    print(f"Fake LLM test double listening on http://127.0.0.1:{args.port}/v1 (log: {log_path})", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

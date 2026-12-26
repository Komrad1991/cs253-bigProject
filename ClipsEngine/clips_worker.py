#!/usr/bin/env python3
"""CLIPS worker for the IT Support Assistant.

The C# MCP server starts this file as a child process and exchanges one JSON
object per line over stdin/stdout (JSON Lines). stdout is reserved for protocol
messages; diagnostics go to stderr.

Request:
    {"id": "1", "method": "classify", "params": {...}}

Successful response:
    {"id": "1", "ok": true, "result": {...}}

Error response:
    {"id": "1", "ok": false, "error": {"code": "...", "message": "..."}}

At startup the worker prints a single ready event:
    {"event": "ready", "protocol": 1, "rules": 27, "rulesDir": "..."}
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import traceback
from pathlib import Path
from typing import Any

from clips import CLIPSError, Environment

PROTOCOL_VERSION = 1

CATEGORIES = {"Network", "Server", "Database", "Application", "Hardware", "Access", "Other"}
SCOPES = {"single_user", "several_users", "team", "whole_service", "unknown"}
SERVICE_STATUSES = {"operational", "degraded", "unavailable", "intermittent", "unknown"}

MAX_TITLE = 200
MAX_DESCRIPTION = 4000
MAX_SERVICE_NAME = 200


class ProtocolError(Exception):
    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code
        self.message = message


def clips_string(value: str) -> str:
    """Quote an arbitrary Python string as a CLIPS string literal."""
    cleaned = value.replace("\r", " ").replace("\n", " ").replace("\t", " ")
    cleaned = cleaned.replace("\\", "\\\\").replace('"', '\\"')
    return f'"{cleaned}"'


def require_text(params: dict[str, Any], name: str, max_length: int, allow_empty: bool = False) -> str:
    value = params.get(name)
    if not isinstance(value, str):
        raise ProtocolError("validation_error", f"Поле {name} должно быть строкой.")
    value = value.strip()
    if not value and not allow_empty:
        raise ProtocolError("validation_error", f"Поле {name} не должно быть пустым.")
    if len(value) > max_length:
        raise ProtocolError("validation_error", f"Поле {name} длиннее {max_length} символов.")
    return value


def require_choice(params: dict[str, Any], name: str, allowed: set[str]) -> str:
    value = params.get(name)
    if not isinstance(value, str):
        raise ProtocolError("validation_error", f"Поле {name} должно быть строкой.")
    if value not in allowed:
        raise ProtocolError(
            "validation_error",
            f"Недопустимое значение {name}={value!r}. Допустимо: {', '.join(sorted(allowed))}.",
        )
    return value


class IncidentExpertSystem:
    def __init__(self, rules_dir: Path) -> None:
        self.rules_dir = rules_dir
        # Templates must exist before rules are compiled. The remaining files
        # load in a stable alphabetical order.
        files = sorted(
            rules_dir.glob("*.clp"),
            key=lambda path: (path.name != "templates.clp", path.name),
        )
        if not files:
            raise RuntimeError(f"В каталоге правил нет .clp-файлов: {rules_dir}")

        self.environment = Environment()
        for file_path in files:
            self.environment.load(str(file_path))

        # Keep rule order stable for diagnostics.
        self.rule_names = [rule.name for rule in self.environment.rules()]

    def classify(self, params: dict[str, Any]) -> dict[str, Any]:
        title = require_text(params, "title", MAX_TITLE)
        description = require_text(params, "description", MAX_DESCRIPTION)
        service_name = require_text(params, "service_name", MAX_SERVICE_NAME, allow_empty=True)
        category = require_choice(params, "category", CATEGORIES)
        scope = require_choice(params, "affected_scope", SCOPES)
        status = require_choice(params, "service_status", SERVICE_STATUSES)

        critical_service = params.get("critical_service", False)
        if isinstance(critical_service, str):
            critical_service = critical_service.strip().lower() in {"true", "1", "yes"}
        critical_service = bool(critical_service)
        reported_at = params.get("reported_at") or ""
        if not isinstance(reported_at, str):
            raise ProtocolError("validation_error", "Поле reported_at должно быть строкой.")

        # A fresh reset for every request makes sequential requests independent.
        self.environment.reset()
        incident = " ".join(
            [
                "(incident",
                f"(title {clips_string(title)})",
                f"(description {clips_string(description)})",
                f"(category {category})",
                f"(service-name {clips_string(service_name)})",
                f"(affected-scope {scope})",
                f"(service-status {status})",
                f"(critical-service {'TRUE' if critical_service else 'FALSE'})",
                f"(reported-at {clips_string(reported_at)}))",
            ]
        )
        self.environment.assert_string(incident)
        self.environment.run()

        return self._collect_result()

    def _collect_result(self) -> dict[str, Any]:
        priority: str | None = None
        priority_rule: str | None = None
        reason_facts: list[tuple[str, str]] = []
        actions: dict[str, dict[str, Any]] = {}
        action_rules: dict[str, list[str]] = {}
        matched_rules: list[str] = []

        for fact in self.environment.facts():
            template = fact.template.name
            if template == "priority-decided":
                priority = str(fact["level"])
                priority_rule = str(fact["rule"])
            elif template == "decision-reason":
                reason_facts.append((str(fact["level"]), str(fact["text"])))
            elif template == "action":
                kind = str(fact["kind"])
                rule_name = str(fact["rule"])
                actions[kind] = {
                    "value": str(fact["value"]).upper() == "TRUE",
                    "reason": str(fact["reason"]),
                    "rule": rule_name,
                }
                # Several rules of the same kind may confirm one decision (for
                # example admin-critical and admin-server-database-outage). Keep
                # every rule name for the explanation, not only the last fact.
                action_rules.setdefault(kind, []).append(rule_name)

        if priority is None:
            raise RuntimeError("CLIPS не сформировал факт priority-decided.")

        # Facts are unordered, so filter the collected reasons after the
        # priority is known. Only reasons of the selected level are returned.
        reasons = [text for level, text in reason_facts if level == priority]
        if not reasons:
            reasons = [f"Приоритет {priority} выбран правилом {priority_rule}."]

        def action(kind: str, default_reason: str) -> dict[str, Any]:
            return actions.get(kind, {"value": False, "reason": default_reason, "rule": None})

        notify = action("notify", "Уведомление не требуется.")
        clarify = action("clarify", "Уточнение не требуется.")
        auto = action("auto", "Автоматическая обработка не разрешена.")
        admin = action("admin", "Участие администратора не требуется.")

        for kind in ("notify", "clarify", "auto", "admin"):
            for rule_name in action_rules.get(kind, []):
                if rule_name not in matched_rules:
                    matched_rules.append(rule_name)
        if priority_rule:
            matched_rules.insert(0, priority_rule)

        return {
            "priority": priority,
            "notify_required": bool(notify["value"]),
            "notify_reason": notify["reason"],
            "requires_clarification": bool(clarify["value"]),
            "clarification_reason": clarify["reason"],
            "auto_process": bool(auto["value"]),
            "auto_process_reason": auto["reason"],
            "requires_admin": bool(admin["value"]),
            "admin_reason": admin["reason"],
            "reasons": reasons,
            "priority_rule": priority_rule,
            "matched_rules": matched_rules,
        }

    def describe(self) -> dict[str, Any]:
        return {
            "rulesDir": str(self.rules_dir),
            "ruleCount": len(self.rule_names),
            "rules": self.rule_names,
        }


def build_error(request_id: Any, code: str, message: str) -> dict[str, Any]:
    return {"id": request_id, "ok": False, "error": {"code": code, "message": message}}


def handle_request(expert: IncidentExpertSystem, request: Any) -> dict[str, Any]:
    if not isinstance(request, dict):
        return build_error(None, "bad_request", "Запрос должен быть JSON-объектом.")

    request_id = request.get("id")
    method = request.get("method")
    params = request.get("params") or {}

    try:
        if method == "ping":
            return {"id": request_id, "ok": True, "result": {"pong": True, "protocol": PROTOCOL_VERSION}}
        if method == "rules_info":
            return {"id": request_id, "ok": True, "result": expert.describe()}
        if method == "classify":
            if not isinstance(params, dict):
                raise ProtocolError("bad_request", "Поле params должно быть объектом.")
            return {"id": request_id, "ok": True, "result": expert.classify(params)}
        raise ProtocolError("unknown_method", f"Неизвестный метод: {method!r}.")
    except ProtocolError as error:
        return build_error(request_id, error.code, error.message)
    except CLIPSError as error:
        return build_error(request_id, "clips_error", f"Ошибка CLIPS: {error}")
    except Exception as error:  # noqa: BLE001 - the worker must keep serving requests
        traceback.print_exc(file=sys.stderr)
        return build_error(request_id, "internal_error", f"Внутренняя ошибка CLIPS-воркера: {error}")


def emit(payload: dict[str, Any]) -> None:
    sys.stdout.write(json.dumps(payload, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def main() -> int:
    if hasattr(sys.stdin, "reconfigure"):
        sys.stdin.reconfigure(encoding="utf-8")
        sys.stdout.reconfigure(encoding="utf-8")
        sys.stderr.reconfigure(encoding="utf-8")

    default_rules = Path(__file__).resolve().parent / "rules"
    parser = argparse.ArgumentParser(description="CLIPS worker for IT Support Assistant")
    parser.add_argument("--rules", default=str(default_rules), help="Каталог с .clp-файлами")
    arguments = parser.parse_args()

    rules_dir = Path(arguments.rules).resolve()
    try:
        expert = IncidentExpertSystem(rules_dir)
    except Exception as error:  # noqa: BLE001
        emit(
            {
                "event": "startup_error",
                "protocol": PROTOCOL_VERSION,
                "message": f"Не удалось загрузить правила CLIPS: {error}",
            }
        )
        traceback.print_exc(file=sys.stderr)
        return 1

    emit(
        {
            "event": "ready",
            "protocol": PROTOCOL_VERSION,
            "rules": len(expert.rule_names),
            "rulesDir": str(rules_dir),
            "pid": os.getpid(),
        }
    )

    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            request = json.loads(line)
        except json.JSONDecodeError as error:
            emit(build_error(None, "bad_json", f"Некорректный JSON: {error}"))
            continue
        emit(handle_request(expert, request))

    return 0


if __name__ == "__main__":
    raise SystemExit(main())

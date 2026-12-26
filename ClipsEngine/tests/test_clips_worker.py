"""Black-box tests for the CLIPS JSON Lines worker.

Run:
    Windows:     ClipsEngine\\.venv\\Scripts\\python.exe -m unittest discover -s ClipsEngine/tests -v
    Linux/macOS: ClipsEngine/.venv/bin/python3 -m unittest discover -s ClipsEngine/tests -v
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
VENV_DIR = ROOT / ".venv"
WORKER = ROOT / "clips_worker.py"


def resolve_python() -> Path | None:
    """Interpreter that runs the worker: the project venv, whatever the OS."""
    override = os.environ.get("CLIPS_PYTHON_PATH", "").strip()
    if override and Path(override).exists():
        return Path(override)

    for candidate in (
        VENV_DIR / "Scripts" / "python.exe",  # Windows
        VENV_DIR / "bin" / "python3",  # Linux/macOS
        VENV_DIR / "bin" / "python",
    ):
        if candidate.exists():
            return candidate

    # The tests are normally started with the venv interpreter, which already
    # has clipspy installed.
    return Path(sys.executable) if sys.executable else None


PYTHON = resolve_python()


def base_incident(**overrides):
    incident = {
        "title": "Проблема",
        "description": "Описание проблемы",
        "category": "Application",
        "service_name": "demo-service",
        "affected_scope": "single_user",
        "service_status": "degraded",
        "critical_service": False,
    }
    incident.update(overrides)
    return incident


class ClipsWorkerTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        if PYTHON is None or not Path(PYTHON).exists():
            raise unittest.SkipTest("Python with clipspy not found; set CLIPS_PYTHON_PATH")
        cls.process = subprocess.Popen(
            [str(PYTHON), str(WORKER)],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
        )
        assert cls.process.stdout is not None
        ready = json.loads(cls.process.stdout.readline())
        assert ready["event"] == "ready", ready
        cls.rule_count = ready["rules"]
        cls.next_id = 0

    @classmethod
    def tearDownClass(cls) -> None:
        if cls.process.stdin:
            cls.process.stdin.close()
        cls.process.wait(timeout=10)

    def classify(self, **overrides):
        type(self).next_id += 1
        request = {
            "id": str(type(self).next_id),
            "method": "classify",
            "params": base_incident(**overrides),
        }
        assert self.process.stdin is not None and self.process.stdout is not None
        self.process.stdin.write(json.dumps(request, ensure_ascii=False) + "\n")
        self.process.stdin.flush()
        response = json.loads(self.process.stdout.readline())
        self.assertTrue(response["ok"], response)
        return response["result"]

    def test_worker_loads_rules(self):
        self.assertGreaterEqual(self.rule_count, 20)

    def test_one_user_minor_problem_is_low(self):
        decision = self.classify(
            title="Мерцает монитор",
            description="У одного пользователя немного мерцает монитор",
            category="Hardware",
            affected_scope="single_user",
            service_status="degraded",
        )
        self.assertEqual(decision["priority"], "LOW")
        self.assertFalse(decision["notify_required"])
        self.assertTrue(decision["auto_process"])
        self.assertTrue(decision["reasons"])

    def test_one_user_application_down_is_medium(self):
        decision = self.classify(
            title="Приложение не запускается",
            description="У одного сотрудника полностью не открывается приложение",
            category="Application",
            affected_scope="single_user",
            service_status="unavailable",
        )
        self.assertEqual(decision["priority"], "MEDIUM")
        self.assertFalse(decision["notify_required"])

    def test_several_users_service_down_is_high(self):
        decision = self.classify(
            title="Не работает CRM",
            description="Несколько сотрудников не могут войти в CRM",
            category="Application",
            affected_scope="several_users",
            service_status="unavailable",
        )
        self.assertEqual(decision["priority"], "HIGH")
        self.assertTrue(decision["notify_required"])
        self.assertTrue(decision["requires_admin"])
        self.assertFalse(decision["auto_process"])

    def test_team_server_down_is_critical(self):
        decision = self.classify(
            title="Сервер недоступен",
            description="Никто из команды не может подключиться к серверу",
            category="Server",
            service_name="git-server",
            affected_scope="team",
            service_status="unavailable",
        )
        self.assertEqual(decision["priority"], "CRITICAL")
        self.assertTrue(decision["notify_required"])
        self.assertTrue(decision["requires_admin"])
        self.assertFalse(decision["auto_process"])
        self.assertTrue(any("команд" in reason.lower() for reason in decision["reasons"]))

    def test_critical_service_flag_escalates(self):
        decision = self.classify(
            title="Платёжный шлюз недоступен",
            description="Сервис не отвечает",
            category="Application",
            service_name="payments",
            affected_scope="single_user",
            service_status="unavailable",
            critical_service=True,
        )
        self.assertEqual(decision["priority"], "CRITICAL")
        self.assertTrue(decision["notify_required"])

    def test_insufficient_information_needs_triage(self):
        decision = self.classify(
            title="Что-то не работает",
            description="Не знаю, что именно",
            category="Other",
            service_name="",
            affected_scope="unknown",
            service_status="unknown",
        )
        self.assertEqual(decision["priority"], "NEEDS_TRIAGE")
        self.assertTrue(decision["requires_clarification"])
        self.assertFalse(decision["auto_process"])
        self.assertGreaterEqual(len(decision["reasons"]), 1)

    def test_unknown_status_needs_triage_even_for_one_user(self):
        decision = self.classify(affected_scope="single_user", service_status="unknown")
        self.assertEqual(decision["priority"], "NEEDS_TRIAGE")
        self.assertTrue(decision["requires_clarification"])

    def test_database_outage_for_several_users_is_critical(self):
        decision = self.classify(
            title="База данных недоступна",
            description="Ошибки подключения к БД",
            category="Database",
            service_name="postgres",
            affected_scope="several_users",
            service_status="unavailable",
        )
        self.assertEqual(decision["priority"], "CRITICAL")
        self.assertTrue(decision["notify_required"])

    def test_non_critical_incident_has_no_notification(self):
        decision = self.classify(
            title="Медленно открывается папка",
            description="У одного пользователя небольшая задержка",
            affected_scope="single_user",
            service_status="operational",
        )
        self.assertEqual(decision["priority"], "LOW")
        self.assertFalse(decision["notify_required"])

    def test_same_request_twice_is_deterministic(self):
        first = self.classify(
            title="Повтор",
            description="Одна и та же проблема",
            affected_scope="several_users",
            service_status="unavailable",
        )
        second = self.classify(
            title="Повтор",
            description="Одна и та же проблема",
            affected_scope="several_users",
            service_status="unavailable",
        )
        self.assertEqual(first["priority"], second["priority"])
        self.assertEqual(first["reasons"], second["reasons"])

    def test_many_sequential_requests(self):
        for index in range(30):
            decision = self.classify(
                title=f"Запрос {index}",
                description="Проверка последовательной обработки",
                affected_scope="single_user",
                service_status="degraded",
            )
            self.assertEqual(decision["priority"], "LOW")

    def test_invalid_category_returns_error(self):
        self.process.stdin.write(
            json.dumps(
                {
                    "id": "bad",
                    "method": "classify",
                    "params": base_incident(category="NotACategory"),
                },
                ensure_ascii=False,
            )
            + "\n"
        )
        self.process.stdin.flush()
        response = json.loads(self.process.stdout.readline())
        self.assertFalse(response["ok"])
        self.assertEqual(response["error"]["code"], "validation_error")

    def test_unknown_method_returns_error(self):
        self.process.stdin.write(json.dumps({"id": "m", "method": "nope"}) + "\n")
        self.process.stdin.flush()
        response = json.loads(self.process.stdout.readline())
        self.assertFalse(response["ok"])
        self.assertEqual(response["error"]["code"], "unknown_method")


if __name__ == "__main__":
    unittest.main()

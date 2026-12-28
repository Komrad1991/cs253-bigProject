"""Run against the Release build with a throwaway DB and local Telegram fixture."""

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import sys
import hashlib
import hmac
import json
import os
from pathlib import Path
import subprocess
import tempfile
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import Request, urlopen
import uuid

token = "12345:test_only"
calls = []


class Telegram(BaseHTTPRequestHandler):
    def do_POST(self):
        if self.headers.get("Transfer-Encoding") == "chunked":
            raw = bytearray()
            while size := int(self.rfile.readline().strip(), 16):
                raw.extend(self.rfile.read(size))
                self.rfile.readline()
            self.rfile.readline()
        else:
            raw = self.rfile.read(int(self.headers["content-length"]))
        data = json.loads(raw)
        calls.append((self.path.split("/")[-1], data))
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(b'{"ok":true,"result":{"message_id":10}}')


def signed(uid, age=0):
    fields = dict(
        user=json.dumps(dict(id=uid, first_name="Alex")),
        auth_date=str(int(time.time()) - age),
    )
    key = hmac.digest(b"WebAppData", token.encode(), "sha256")
    message = "\n".join(k + "=" + fields[k] for k in sorted(fields))
    fields["hash"] = hmac.new(key, message.encode(), hashlib.sha256).hexdigest()
    return urlencode(fields)


def check_admin_pages():
    with urlopen("http://127.0.0.1:8766/?demo=2") as response:
        assert b'id="adminOpen"' not in response.read()
    for path, marker in [
        ("/desk", b'id="root"'),
        ("/api/admin/panel", b'id="adminOpen"'),
    ]:
        for uid, expected in [
            (None, 401),
            (signed(2, 90000), 401),
            (1, 403),
            (2, 200),
            (42, 200),
        ]:
            headers = {"X-Demo": "2"}
            if uid is not None:
                headers["X-Telegram"] = signed(uid) if isinstance(uid, int) else uid
            req = Request(
                "http://127.0.0.1:8766" + path + "?demo=2&admin=true", headers=headers
            )
            try:
                response = urlopen(req, timeout=5)
            except HTTPError as error:
                response = error
            with response:
                assert response.status == expected, (path, response.status, expected)
                assert (marker in response.read()) == (expected == 200)
                assert response.headers.get("Cache-Control") == "no-store"


def request(user, route, body=None, status=200, key=None):
    headers = {
        "X-Telegram": signed(user) if isinstance(user, int) else user,
        "X-Demo": "2",
        "Content-Type": "application/json",
        "X-Request-Id": str(key or uuid.uuid4()),
    }
    req = Request(
        "http://127.0.0.1:8766/api/" + route,
        json.dumps(body).encode() if body is not None else None,
        headers,
    )
    try:
        with urlopen(req, timeout=15) as result:
            assert result.status == status
            return json.load(result)
    except HTTPError as exc:
        assert exc.code == status, (route, exc.code, exc.read())


with (
    tempfile.TemporaryDirectory() as work,
    ThreadingHTTPServer(("127.0.0.1", 0), Telegram) as api,
):
    threading.Thread(target=api.serve_forever, daemon=True).start()
    env = dict(
        os.environ,
        TELEGRAM_BOT_TOKEN=token,
        TELEGRAM_ADMIN_IDS="2, 42",
        TELEGRAM_ALLOWED_USERS="1,2",
        TELEGRAM_NOTIFY_USER="1",
        TELEGRAM_API_BASE_URL=f"http://127.0.0.1:{api.server_port}/",
        TELEGRAM_MINI_APP_URL="https://example.test/",
        INCIDENT_DB_PATH=str(Path(work) / "test.db"),
        SUPPORT_AUTO_NOTIFY="false",
        INCIDENT_CRITICAL_SERVICES="Git",
    )
    app = [sys.executable, "-m", "backend.api"]
    subprocess.run(app + ["--menu"], env=env, check=True)
    assert (
        calls[0][0] == "setChatMenuButton"
        and calls[0][1]["menu_button"]["type"] == "web_app"
    )
    proc = subprocess.Popen(app, env=env)
    try:
        for i in range(50):
            try:
                assert not request(1, "me")["admin"]
                break
            except URLError:
                time.sleep(0.2)
        assert proc.poll() is None
        check_admin_pages()
        assert request(2, "me")["admin"]
        assert not request(1, "me")["admin"]
        for invalid in ["", signed(2) + "x", signed(2, 90000)]:
            request(invalid, "me", status=401)
        body = dict(
            title="Ошибка 503",
            description="Git недоступен у команды",
            service_name="Git",
            category="Server",
            affected_scope="team",
            service_status="unavailable",
        )
        key = uuid.uuid4()
        t = request(1, "incidents", body, key=key)
        assert t["decision"]["priority"] == "CRITICAL"
        assert request(1, "incidents", body, key=key)["id"] == t["id"]
        request(3, "incidents", body, status=409)
        assert request(3, "incidents") == []
        route = "incidents/" + str(t["id"])
        request(3, route, status=404)
        request(1, route + "/status", {"status": "IN_PROGRESS"}, 403)
        assert len(request(2, "incidents")) == 1
        request(2, route + "/status", {"status": "IN_PROGRESS"})
        assert request(1, route)["history"][-1]["status"] == "IN_PROGRESS"
        assert calls[-1][0] == "sendMessage" and str(calls[-1][1]["chat_id"]) == "1"
        print(
            "OK: menu, admin pages, authentication, user isolation, deduplication, CLIPS, status, notification"
        )
    finally:
        proc.terminate()
        proc.wait(timeout=10)
        api.shutdown()

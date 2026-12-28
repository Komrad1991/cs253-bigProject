"""Start the bot and Mini App on Windows, Linux or macOS. Keep the tunnel and bot menu in sync."""

import sys
import json
import os
from pathlib import Path
import re
import shutil
import signal
import tempfile
import subprocess as sp
import time
from urllib.request import Request, urlopen
from urllib.error import HTTPError

EXE_SUFFIX = ".exe" if os.name == "nt" else ""
ROOT = Path(__file__).resolve().parents[1]
os.chdir(ROOT)
if not __package__:
    sys.path.insert(0, str(ROOT))

from backend.access import parse_allowed_users

OUT = ROOT / "artifacts"
OUT.mkdir(exist_ok=True)
HOME = OUT / "pulse-home"
ENV = ROOT / ".env"
LOCAL_URL = "http://127.0.0.1:8766"
TUNNEL_LOG = "cloudflared.log"
URL_TIMEOUT = 300
UNAVAILABLE_TIMEOUT = 300
QUICK_URL = re.compile(
    r"https://[a-z0-9][a-z0-9-]*\.trycloudflare\.com(?=[\s/|]|$)", re.I
)


def cloudflared_command():
    binary = shutil.which(os.environ.get("CLOUDFLARED_BIN") or "cloudflared")
    if not binary:
        raise SystemExit(
            "Не найден cloudflared. Установите его и добавьте в PATH: https://developers.cloudflare.com/cloudflare-one/connections/connect-networks/downloads/"
        )
    return [binary, "tunnel", "--url", LOCAL_URL]


HUNT_URL = re.compile(r"https://[a-z0-9][a-z0-9-]*\.tunnelhunt\.ru(?=[\s/|]|$)", re.I)
TUNA_URL = re.compile(r"https://[a-z0-9][a-z0-9.-]*\.a\.(?:2na\.am|tuna\.free)(?=[\s/|]|$)", re.I)


def tunnel_config(settings):
    provider = settings.get("PULSE_TUNNEL", "cloudflare").strip().lower()
    if provider == "cloudflare":
        return "Cloudflare Quick Tunnel", cloudflared_command(), TUNNEL_LOG, QUICK_URL
    if provider == "tuna":
        binary = shutil.which(os.environ.get("TUNA_BIN") or "tuna")
        if not binary:
            raise SystemExit("Не найден клиент Tuna. Установите его и выполните tuna login")
        subdomain = settings.get("TUNA_SUBDOMAIN", "").strip()
        command = [binary, "http", LOCAL_URL, "--inspect=false"]
        if subdomain:
            command.append(f"--subdomain={subdomain}")
        return "Tuna", command, "tuna.log", TUNA_URL
    if provider != "tunnelhunt":
        raise SystemExit("PULSE_TUNNEL должен быть cloudflare, tunnelhunt или tuna")
    ssh = shutil.which("ssh")
    if not ssh:
        raise SystemExit("Для Tunnelhunt нужен клиент OpenSSH (ssh)")
    key = OUT / "tunnel_key"
    if not key.exists():
        keygen = shutil.which("ssh-keygen")
        if not keygen:
            raise SystemExit("Для создания ключа Tunnelhunt нужен ssh-keygen")
        sp.run([keygen, "-q", "-t", "ed25519", "-N", "", "-C", "pulse", "-f", str(key)],
               check=True, stdin=sp.DEVNULL)
        key.chmod(0o600)
    command = [
        ssh, "-T", "-o", "BatchMode=yes", "-o", "IdentitiesOnly=yes",
        "-i", str(key), "-o", "StrictHostKeyChecking=accept-new",
        "-o", "UserKnownHostsFile=artifacts/hosts", "-o", "ServerAliveInterval=30",
        "-o", "ServerAliveCountMax=3", "-o", "ExitOnForwardFailure=yes",
        "-o", "ConnectTimeout=10", "-R", "80:127.0.0.1:8766",
        "-p", "2222", "guest@tunnelhunt.ru",
    ]
    return "Tunnelhunt", command, "hunt.log", HUNT_URL


def config():
    settings = {}
    for line in ENV.read_text(encoding="utf-8-sig").splitlines():
        key, sep, value = line.strip().removeprefix("export ").partition("=")
        if not sep or key.startswith("#"):
            continue
        value = value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in ("'", '"'):
            value = value[1:-1]
        settings[key.strip()] = value
    for key in (
        "TELEGRAM_BOT_TOKEN",
        "TELEGRAM_ALLOWED_USERS",
        "TELEGRAM_ADMIN_IDS",
        "PULSE_LMSTUDIO",
        "PULSE_TUNNEL",
        "TUNA_SUBDOMAIN",
    ):
        if os.environ.get(key):
            settings[key] = os.environ[key]
    return settings


def verify(url):
    with urlopen(url + "/", timeout=12) as r:
        if b"IT " not in r.read(1000):
            raise ValueError("Не найдена страница поддержки")
    try:
        urlopen(url + "/api/me", timeout=12)
    except HTTPError as e:
        if e.code == 401:
            return
    raise ValueError("Не подтверждена проверка Telegram")


def set_menu(url):
    settings = config()
    token = settings["TELEGRAM_BOT_TOKEN"]

    def call(method, **params):
        try:
            req = Request(
                "https://api.telegram.org/bot" + token + "/" + method,
                json.dumps(params).encode(),
                {"Content-Type": "application/json"},
            )
            with urlopen(req, timeout=20) as response:
                return json.load(response)["result"]
        except Exception:
            raise RuntimeError("Telegram API недоступен") from None

    button = dict(type="web_app", text="Заявки", web_app=dict(url=url + "/"))
    # The default menu may be cached by Telegram. Check the actual operator chat.
    admin = settings.get("TELEGRAM_ADMIN_IDS", "").split(",")[0].strip()
    uid = int(admin) if admin else None
    if not call("setChatMenuButton", menu_button=button):
        raise RuntimeError("Не обновлена общая кнопка")
    if uid and call("getChatMenuButton", chat_id=uid) != button:
        call("setChatMenuButton", menu_button=button, chat_id=uid)
        if call("getChatMenuButton", chat_id=uid) != button:
            raise RuntimeError("Не обновлена кнопка в чате")
    print("Кнопка «Заявки» проверена.", flush=True)


def save_url(url):
    if config().get("TELEGRAM_MINI_APP_URL", "") != url:
        data = ENV.read_text(encoding="utf-8-sig")
        line = "TELEGRAM_MINI_APP_URL=" + url
        data, count = re.subn(
            r"(?m)^[ \t]*(?:export[ \t]+)?TELEGRAM_MINI_APP_URL[ \t]*=.*$", line, data
        )
        if not count:
            data = data.rstrip() + "\n" + line + "\n"
        # A new file must not expose tokens through the default Linux umask.
        with tempfile.NamedTemporaryFile(
            mode="w", encoding="utf-8", dir=ENV.parent, prefix=".env.", delete=False
        ) as stream:
            tmp = Path(stream.name)
            stream.write(data)
        try:
            tmp.replace(ENV)
        finally:
            tmp.unlink(missing_ok=True)


def model():
    lms = shutil.which("lms") or str(
        Path.home() / ".lmstudio/bin" / ("lms" + EXE_SUFFIX)
    )
    try:
        urlopen("http://127.0.0.1:1234/v1/models", timeout=3).close()
    except OSError:
        sp.run([lms, "server", "start", "--port", "1234"], check=True)
    with urlopen("http://127.0.0.1:1234/v1/models", timeout=10) as r:
        if not any(m["id"] == "pulse-gemma" for m in json.load(r)["data"]):
            sp.run(
                [
                    lms,
                    "load",
                    "google/gemma-4-e4b",
                    "--context-length",
                    "32768",
                    "--identifier",
                    "pulse-gemma",
                ],
                check=True,
            )


def launch(cmd, name):
    with (OUT / name).open("wb") as log:
        return sp.Popen(cmd, stdout=log, stderr=sp.STDOUT, stdin=sp.DEVNULL)


def main(app=None, agent=None, tunnel=None):
    import socket

    with socket.socket() as lock:
        try:
            lock.bind(("127.0.0.1", 18766))
        except OSError:
            print("Пульс уже запущен.")
            return
        settings = config()
        token = settings.get("TELEGRAM_BOT_TOKEN", "")
        if not token or "replace_with" in token:
            raise SystemExit("Заполните TELEGRAM_BOT_TOKEN в .env")
        if os.getenv("PULSE_DEMO") == "1" or settings.get("PULSE_DEMO") == "1":
            raise SystemExit("Демо нельзя публиковать")
        try:
            allowed = parse_allowed_users(settings.get("TELEGRAM_ALLOWED_USERS", ""))
        except ValueError as exc:
            raise SystemExit(str(exc)) from exc
        if allowed is None:
            print(
                "Внимание! Все пользователи бота получат доступ к Hermes и его инструментам.",
                flush=True,
            )
        provider, command, log, pattern = tunnel_config(settings)
        local_profile = Path(os.environ.get("HERMES_HOME", "")).resolve() == HOME
        if settings.get("PULSE_LMSTUDIO", "1" if local_profile else "0") == "1":
            print("Проверка модели в LM Studio…", flush=True)
            try:
                model()
            except (OSError, sp.CalledProcessError) as error:
                raise SystemExit(
                    "Ошибка LM Studio. Проверьте lms и наличие google/gemma-4-e4b."
                ) from error
        save_url("")
        current = None
        unavailable_since = None
        next_check = 0
        menu_ready = False
        try:
            while True:
                if app is None or app.poll() is not None:
                    app = launch([sys.executable, "-m", "backend.api"], "live.log")
                    for _ in range(40):
                        if app.poll() is not None:
                            raise SystemExit(
                                "Ошибка мини-приложения. Проверьте artifacts/live.log."
                            )
                        try:
                            verify(LOCAL_URL)
                            break
                        except OSError:
                            time.sleep(0.5)
                    else:
                        raise SystemExit(
                            "Мини-приложение не отвечает. Проверьте artifacts/live.log."
                        )
                    print("Мини-приложение работает на порту 8766.", flush=True)
                if agent is None or agent.poll() is not None:
                    if agent is not None and agent.returncode == 2:
                        raise SystemExit(
                            "Ошибка конфигурации бота. Проверьте artifacts/polling.log."
                        )
                    print("Запуск опроса Telegram через MCP…", flush=True)
                    agent = launch(
                        [sys.executable, "-m", "backend.polling"], "polling.log"
                    )
                if tunnel is not None and tunnel.poll() is not None:
                    print(
                        f"{provider} завершился с кодом {tunnel.returncode}. См. artifacts/{log}",
                        flush=True,
                    )
                    save_url("")
                    tunnel = None
                    time.sleep(5)
                if tunnel is None:
                    print(f"Подключение {provider}…", flush=True)
                    tunnel = launch(command, log)
                    started = time.monotonic()
                    current = None
                    unavailable_since = None
                    next_check = 0
                    menu_ready = False
                if current is None:
                    text = (OUT / log).read_text(
                        encoding="utf8", errors="replace"
                    )
                    match = pattern.search(text)
                    if match:
                        current = match[0]
                        print(f"Проверяем адрес {current}", flush=True)
                    elif time.monotonic() - started >= URL_TIMEOUT:
                        print(
                            f"{provider} не выдал адрес за {URL_TIMEOUT} с. Перезапуск. См. artifacts/{log}",
                            flush=True,
                        )
                        stop(tunnel)
                if current and time.monotonic() >= next_check:
                    try:
                        verify(current)
                    except (OSError, ValueError) as error:
                        now = time.monotonic()
                        if unavailable_since is None:
                            unavailable_since = now
                        remaining = UNAVAILABLE_TIMEOUT - (now - unavailable_since)
                        print(
                            f"{current} пока недоступен ({error}). "
                            f"До перезапуска туннеля: {max(0, int(remaining))} с.",
                            flush=True,
                        )
                        next_check = now + min(10, remaining)
                        if remaining <= 0:
                            stop(tunnel)
                    else:
                        unavailable_since = None
                        if not menu_ready:
                            save_url(current)
                            try:
                                set_menu(current)
                            except (OSError, RuntimeError, ValueError) as error:
                                print(
                                    f"Не удалось обновить меню: {error}. Повтор через 15 с.",
                                    flush=True,
                                )
                            else:
                                menu_ready = True
                                print(
                                    f"Готово. Откройте «Заявки» в чате бота. {current}",
                                    flush=True,
                                )
                        next_check = time.monotonic() + (60 if menu_ready else 15)
                time.sleep(2)
        finally:
            for proc in (tunnel, agent, app):
                stop(proc)
            save_url("")


def stop(proc):
    if proc and proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except sp.TimeoutExpired:
            proc.kill()
            proc.wait()


if __name__ == "__main__":
    # A service manager may stop only the supervisor. Run the same cleanup as Ctrl+C.
    signal.signal(signal.SIGTERM, signal.default_int_handler)
    try:
        main()
    except KeyboardInterrupt:
        print("Пульс остановлен.")

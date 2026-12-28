"""Cross-platform bootstrap. No build step required."""

import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys
import venv

ROOT = Path(__file__).resolve().parent
os.chdir(ROOT)


def run(*args):
    subprocess.run([sys.executable, "-X", "utf8", *args], check=True)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--mode", choices=["polling", "mcp", "demo"], default="polling")
    parser.add_argument("--tunnel", choices=["cloudflare", "tunnelhunt", "tuna"])
    parser.add_argument("--skip-launch", action="store_true")
    parser.add_argument("--skip-tests", action="store_true")
    parser.add_argument("--skip-hermes-setup", action="store_true")
    args = parser.parse_args()
    if sys.version_info < (3, 11):
        sys.exit("Нужен Python 3.11 или новее")
    if sys.prefix == sys.base_prefix:
        py = ROOT / (
            ".venv/Scripts/python.exe" if os.name == "nt" else ".venv/bin/python"
        )
        if not py.exists():
            venv.create(ROOT / ".venv", with_pip=True)
        os.execv(str(py), [str(py), "-X", "utf8", __file__, *sys.argv[1:]])
    from importlib.metadata import version, PackageNotFoundError

    requirements = ROOT / "backend/requirements.txt"
    try:
        ready = all(
            version(name) == value
            for name, value in (
                line.split("==")
                for line in requirements.read_text().splitlines()
                if line.strip()
            )
        )
    except PackageNotFoundError:
        ready = False
    if not ready:
        subprocess.run(
            [sys.executable, "-m", "pip", "install", "-r", str(requirements)],
            stdout=sys.stderr,
            check=True,
        )
    if args.mode == "mcp":
        os.execv(sys.executable, [sys.executable, "-m", "backend.server"])
    if not args.skip_tests:
        run("-m", "unittest", "discover", "-s", "ClipsEngine/tests")
        run("-m", "pytest", "-q", "tests")
    if args.skip_launch:
        return
    if args.mode == "demo":
        os.environ.update(
            PULSE_DEMO="1",
            INCIDENT_DB_PATH=str(ROOT / "Data/demo.db"),
            SUPPORT_AUTO_NOTIFY="false",
            TELEGRAM_NOTIFY_USER="0",
            SUPPORT_TELEGRAM_CHAT_ID="",
        )
        os.execv(sys.executable, [sys.executable, "-m", "backend.api"])
    if not Path(".env").exists():
        with open(".env", "xb") as f:
            if os.name == "posix":
                os.chmod(".env", 0o600)
            f.write_bytes(Path(".env.example").read_bytes())
        sys.exit("Заполните .env и запустите ещё раз")
    hermes = os.environ.get("HERMES_EXE") or shutil.which("hermes")
    if not hermes:
        sys.exit("Установите Hermes Agent и выполните hermes model")
    if args.tunnel:
        os.environ["PULSE_TUNNEL"] = args.tunnel
    os.environ.update(HERMES_EXE=hermes, PYTHONUTF8="1")
    if not args.skip_hermes_setup:
        run("scripts/setup_hermes.py", "--skip-telegram-env")
    subprocess.run([hermes, "mcp", "test", "it_support"], check=True)
    os.execv(
        sys.executable, [sys.executable, "-X", "utf8", "-m", "scripts.pulse_start"]
    )


if __name__ == "__main__":
    main()

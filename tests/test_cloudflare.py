from unittest.mock import MagicMock
import pytest
from scripts import pulse_start as launcher


def test_cloudflare_command(monkeypatch):
    monkeypatch.setattr(launcher.shutil, "which", lambda _: "/bin/cloudflared")
    assert launcher.cloudflared_command() == [
        "/bin/cloudflared",
        "tunnel",
        "--url",
        "http://127.0.0.1:8766",
    ]
    assert not launcher.QUICK_URL.search("https://fake.trycloudflare.com.example.org")
    monkeypatch.setattr(launcher.shutil, "which", lambda _: None)
    with pytest.raises(SystemExit, match="cloudflared"):
        launcher.cloudflared_command()


@pytest.mark.parametrize("provider,domain,log", [
    ("cloudflare", "trycloudflare.com", launcher.TUNNEL_LOG),
    ("tunnelhunt", "tunnelhunt.ru", "hunt.log"),
    ("tuna", "a.2na.am", "tuna.log"),
])
@pytest.mark.parametrize("slow_start", [False, True])
def test_reconnect_and_retry_menu(tmp_path, monkeypatch, slow_start, provider, domain, log):
    monkeypatch.setenv("PULSE_TUNNEL", provider)
    monkeypatch.setattr(launcher.shutil, "which", lambda name: name)
    (tmp_path / "tunnel_key").touch()
    import socket

    monkeypatch.setattr(socket, "socket", MagicMock())
    monkeypatch.setattr(launcher, "OUT", tmp_path)
    monkeypatch.setattr(launcher, "ENV", tmp_path / ".env")
    launcher.ENV.write_text(
        "TELEGRAM_BOT_TOKEN=test\nTELEGRAM_ALLOWED_USERS=*\nTELEGRAM_MINI_APP_URL=https://old.test\n"
    )
    monkeypatch.setattr(launcher, "cloudflared_command", lambda: ["cloudflared"])
    monkeypatch.setattr(launcher, "tunnel_config", lambda settings: launcher._real_tunnel_config_for_test(settings)) if False else None
    def verify(url):
        if slow_start and url != launcher.LOCAL_URL and clock[0] < 580:
            raise OSError(-2, "Name or service not known")

    monkeypatch.setattr(launcher, "verify", verify)
    monkeypatch.setattr(launcher, "model", lambda: None)
    processes = []
    menus = []
    clock = [100]

    def spawn(cmd, name):
        process = MagicMock()
        process.poll.return_value = None
        processes.append(process)
        if name == log:
            assert launcher.config()["TELEGRAM_MINI_APP_URL"] == ""
            (tmp_path / name).write_text(
                f"INF |  https://quick-{len(processes)}.{domain}  |"
            )
            if slow_start and len(processes) == 3:
                (tmp_path / name).write_text("precheck")
        return process

    def menu(url):
        assert launcher.config()["TELEGRAM_MINI_APP_URL"] == url
        menus.append(url)
        if len(menus) == 1:
            raise RuntimeError("offline")
        if len(menus) == 2:
            processes[-1].poll.return_value = 1
        if len(menus) == 3:
            raise KeyboardInterrupt

    def sleep(seconds):
        clock[0] += seconds
        if slow_start and clock[0] == 340:
            (tmp_path / log).write_text(f"https://quick-3.{domain}")
        assert clock[0] < (660 if slow_start else 180)

    monkeypatch.setattr(launcher, "launch", spawn)
    monkeypatch.setattr(launcher, "set_menu", menu)
    monkeypatch.setattr(launcher.time, "sleep", sleep)
    monkeypatch.setattr(launcher.time, "monotonic", lambda: clock[0])
    with pytest.raises(KeyboardInterrupt):
        launcher.main()
    assert len(menus) == 3
    assert menus[0] == menus[1] and menus[2] != menus[1]
    assert len(processes) == 4
    assert launcher.config()["TELEGRAM_MINI_APP_URL"] == ""
    processes[2].terminate.assert_not_called()
    processes[-1].terminate.assert_called_once()


def test_tunnel_selection(tmp_path, monkeypatch):
    monkeypatch.setattr(launcher, "OUT", tmp_path)
    monkeypatch.setattr(launcher.shutil, "which", lambda name: name)
    monkeypatch.delenv("CLOUDFLARED_BIN", raising=False)
    assert launcher.tunnel_config({})[1][0] == "cloudflared"
    monkeypatch.setattr(launcher.shutil, "which", lambda name: name)
    label, cmd, log, pattern = launcher.tunnel_config({"PULSE_TUNNEL": "tuna"})
    assert label == "Tuna" and cmd == ["tuna", "http", "http://127.0.0.1:8766", "--inspect=false"]
    assert log == "tuna.log" and pattern.search("https://abc-123.a.2na.am")
    assert pattern.search("https://abc.a.tuna.free")
    assert not pattern.search("https://abc.a.2na.am.evil.org")
    with pytest.raises(SystemExit, match="PULSE_TUNNEL"):
        launcher.tunnel_config({"PULSE_TUNNEL": "invalid"})
    run = MagicMock(side_effect=lambda *a, **kw: (tmp_path / "tunnel_key").touch())
    monkeypatch.setattr(launcher.sp, "run", run)
    for _ in range(2):
        _, cmd, log, pattern = launcher.tunnel_config({"PULSE_TUNNEL": "tunnelhunt"})
        assert cmd[0] == "ssh" and cmd[-1] == "guest@tunnelhunt.ru"
        assert "80:127.0.0.1:8766" in cmd and log == "hunt.log"
        assert not pattern.search("https://fake.tunnelhunt.ru.example.org")
    run.assert_called_once()

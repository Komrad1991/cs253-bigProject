"""Shared incident logic. The public API never accepts an owner from the browser."""

import json
import os
import sqlite3
import threading
from contextlib import contextmanager
from datetime import datetime
from pathlib import Path
from zoneinfo import ZoneInfo

from dotenv import load_dotenv
from pydantic import BaseModel, ConfigDict, Field

from ClipsEngine.clips_worker import IncidentExpertSystem, ProtocolError

ROOT = Path(__file__).resolve().parents[1]
SETTINGS = Path(os.getenv("TELEGRAM_MAIL_ENV_FILE") or ROOT / ".env").resolve()
load_dotenv(SETTINGS, encoding="utf-8-sig")
env = os.getenv
DB = SETTINGS.parent / (env("INCIDENT_DB_PATH") or "Data/incidents.db").replace(
    chr(92), "/"
)
NEXT = {
    "NEW": ["IN_PROGRESS", "CLOSED"],
    "IN_PROGRESS": ["RESOLVED", "CLOSED"],
    "RESOLVED": ["CLOSED", "IN_PROGRESS"],
    "CLOSED": [],
}
LABEL = dict(zip(NEXT, ["Новая", "В работе", "Решена", "Закрыта"]))
local = threading.local()


def now():
    return datetime.now(
        ZoneInfo(env("AUTOMATION_TIMEZONE", "Europe/Moscow"))
    ).isoformat(timespec="seconds")


def critical(name):
    return name.strip().casefold() in {
        v.strip().casefold()
        for v in env("INCIDENT_CRITICAL_SERVICES", "").split(",")
        if v.strip()
    }


@contextmanager
def db():
    con = sqlite3.connect(DB, timeout=15)
    con.row_factory = sqlite3.Row
    try:
        con.execute("PRAGMA foreign_keys=ON")
        con.execute("BEGIN IMMEDIATE")
        yield con
        con.commit()
    except BaseException:
        con.rollback()
        raise
    finally:
        con.close()


def init():
    DB.parent.mkdir(parents=True, exist_ok=True)
    with db() as c:
        if c.execute("PRAGMA user_version").fetchone()[0] > 1:
            raise RuntimeError("Неподдерживаемая версия SQLite")
        c.executescript((ROOT / "backend/schema.sql").read_text())


init()


class Facts(BaseModel):
    model_config = ConfigDict(str_strip_whitespace=True, extra="forbid")
    title: str = Field(min_length=3, max_length=200)
    description: str = Field(min_length=5, max_length=4000)
    service_name: str = Field(max_length=200)
    category: str
    affected_scope: str
    service_status: str


def classify(f):
    if not hasattr(local, "engine"):
        local.engine = IncidentExpertSystem(ROOT / "ClipsEngine/rules")
    try:
        return local.engine.classify(
            {**f.model_dump(), "critical_service": critical(f.service_name)}
        )
    except ProtocolError as e:
        raise ValueError("Проверьте категорию, масштаб и состояние сервиса") from e


def meta(c, key):
    r = c.execute("SELECT Value FROM Meta WHERE Key=?", (key,)).fetchone()
    return r[0] if r else None


def save(c, key, value):
    c.execute("INSERT OR REPLACE INTO Meta(Key,Value) VALUES(?,?)", (key, str(value)))


def owner(c, i):
    return meta(c, f"miniapp:owner:{i}")


def unpack(r, uid):
    return dict(
        id=r["Id"],
        title=r["Title"],
        description=r["Description"],
        status=r["Status"],
        created=r["CreatedAt"],
        source="Mini App" if uid else "MCP",
        category=r["Category"],
        affected_scope=r["AffectedScope"],
        service_status=r["ServiceStatus"],
        service_name=r["ServiceName"],
        priority=r["Priority"],
        notification_sent_at=r["NotificationSentAt"],
        decision=dict(
            priority=r["Priority"],
            notify_required=bool(r["NotificationRequired"]),
            reasons=json.loads(r["ClipsReasons"]),
            matched_rules=[r["ClipsRule"]] if r["ClipsRule"] else [],
        ),
    )


def get(ticket, uid=None):
    with db() as c:
        r = c.execute("SELECT * FROM Incidents WHERE Id=?", (ticket,)).fetchone()
        who = owner(c, ticket)
        if not r or uid is not None and uid != who:
            raise LookupError("Заявка не найдена")
        t = unpack(r, who)
        t["history"] = [
            dict(at=e[0], status=e[1], comment=e[2])
            for e in c.execute(
                "SELECT ChangedAt,NewValue,Comment FROM IncidentHistory WHERE IncidentId=? AND Field='Status' ORDER BY Id",
                (ticket,),
            )
        ]
        return t


def listing(uid=None, **filters):
    with db() as c:
        rows = c.execute(
            """SELECT i.*,m.Value AS uid FROM Incidents i LEFT JOIN Meta m
            ON m.Key='miniapp:owner:'||i.Id WHERE ? IS NULL OR m.Value=? ORDER BY i.Id DESC""",
            (uid, uid),
        )
        items = [unpack(r, r["uid"]) for r in rows]
    return [
        t
        for t in items
        if all(not v or t[k].casefold() == v.casefold() for k, v in filters.items())
    ]


class Conflict(ValueError):
    pass


def create(f, actor, uid=None, ref=None):
    import re

    d = classify(f)
    key = "|".join(
        re.sub(r"[\W_]+", " ", x.lower()).strip() for x in (f.title, f.service_name)
    )
    stamp = now()
    with db() as c:
        if ref and (prior := meta(c, ref)):
            return int(prior), True
        hours = int(env("INCIDENT_DEDUP_WINDOW_HOURS", "24"))
        old = c.execute(
            """SELECT Id FROM Incidents WHERE DeduplicationKey=? AND Status IN ('NEW','IN_PROGRESS')
              AND julianday(CreatedAt)>=julianday('now')-?/24.0 ORDER BY Id DESC LIMIT 1""",
            (key, hours),
        ).fetchone()
        if old:
            i = old[0]
            if uid and owner(c, i) != uid:
                raise Conflict("Уточните тему для отдельного обращения.")
        else:
            i = c.execute(
                """INSERT INTO Incidents(Title,Description,Category,ServiceName,AffectedScope,ServiceStatus,
                Priority,Status,CreatedAt,UpdatedAt,NotificationRequired,ClipsRule,ClipsReasons,ReportedBy,DeduplicationKey)
                VALUES(?,?,?,?,?,?,?,'NEW',?,?,?,?,?,?,?)""",
                (
                    f.title,
                    f.description,
                    f.category,
                    f.service_name,
                    f.affected_scope,
                    f.service_status,
                    d["priority"],
                    stamp,
                    stamp,
                    int(d["notify_required"]),
                    ", ".join(d.get("matched_rules", [])),
                    json.dumps(d["reasons"], ensure_ascii=False),
                    actor,
                    key,
                ),
            ).lastrowid
            if uid:
                save(c, f"miniapp:owner:{i}", uid)
            c.execute(
                "INSERT INTO IncidentHistory(IncidentId,Field,NewValue,ChangedAt,ChangedBy) VALUES(?,'Status','NEW',?,?)",
                (i, stamp, actor),
            )
        if ref:
            save(c, ref, i)
    if d["notify_required"] and env("SUPPORT_AUTO_NOTIFY", "true").lower() == "true":
        notify(i)
    return i, bool(old)


def change(ticket, status, actor, comment=None):
    with db() as c:
        row = c.execute("SELECT Status FROM Incidents WHERE Id=?", (ticket,)).fetchone()
        if not row:
            raise LookupError("Заявка не найдена")
        if status not in NEXT[row[0]]:
            raise ValueError("Недопустимый переход статуса")
        stamp = now()
        c.execute(
            "UPDATE Incidents SET Status=?,UpdatedAt=? WHERE Id=?",
            (status, stamp, ticket),
        )
        c.execute(
            """INSERT INTO IncidentHistory(IncidentId,Field,OldValue,NewValue,ChangedAt,ChangedBy,Comment)
            VALUES(?,'Status',?,?,?,?,?)""",
            (ticket, row[0], status, stamp, actor, comment),
        )
        who = owner(c, ticket)
    if who and env("TELEGRAM_NOTIFY_USER") == "1":
        send(who, f"Заявка №{ticket} · {LABEL[status]}")
    return get(ticket)


def send(chat, text):
    from .channels import telegram

    if chat:
        try:
            return telegram("sendMessage", chat_id=chat, text=text[:4096])
        except (RuntimeError, ValueError):
            pass


def notify(i):
    import time

    t = get(i)
    key = f"notify:claim:{i}"
    with db() as c:
        r = c.execute(
            "SELECT NotificationRequired,NotificationSentAt FROM Incidents WHERE Id=?",
            (i,),
        ).fetchone()
        if not r[0] or r[1] or float(meta(c, key) or 0) > time.time():
            return {"state": "skipped"}
        save(c, key, time.time() + 120)
    msg = send(
        env("SUPPORT_TELEGRAM_CHAT_ID"),
        f"№{i} · {t['priority']} · {t['title']}\n{t['description']}",
    )
    with db() as c:
        save(c, key, 0)
        if msg:
            c.execute(
                "UPDATE Incidents SET NotificationSentAt=?,NotificationMessageId=? WHERE Id=?",
                (now(), msg["message_id"], i),
            )
    return {"state": "sent" if msg else "failed"}


def report(start=None, end=None):
    from collections import Counter
    from datetime import date

    end = date.fromisoformat(end or now()[:10]).isoformat()
    start = date.fromisoformat(start or end).isoformat()
    if start > end:
        raise ValueError("Неверные даты")
    all_items = listing()
    items = [t for t in all_items if start <= t["created"][:10] <= end]
    active = [t for t in all_items if t["status"] in ("NEW", "IN_PROGRESS")]
    with db() as c:
        closed = c.execute(
            """SELECT count(distinct IncidentId) FROM IncidentHistory
            WHERE Field='Status' AND NewValue='CLOSED' AND substr(ChangedAt,1,10) BETWEEN ? AND ?""",
            (start, end),
        ).fetchone()[0]
    return dict(
        counts=dict(
            newCount=len(items),
            closedCount=closed,
            openCount=len(active),
            criticalCount=sum(t["priority"] == "CRITICAL" for t in active),
        ),
        start=start,
        end=end,
        total=len(items),
        open_count=len(active),
        urgent=[t["id"] for t in active if t["priority"] in ("HIGH", "CRITICAL")],
        statuses=dict(Counter(t["status"] for t in items)),
        priorities=dict(Counter(t["priority"] for t in items)),
        categories=dict(Counter(t["category"] for t in items)),
        sources=dict(Counter(t["source"] for t in items)),
    )

import hashlib
import hmac
import json
import time
import uuid
from typing import Annotated
from urllib.parse import parse_qsl

from fastapi import Depends, FastAPI, Header, HTTPException
from fastapi.responses import FileResponse, JSONResponse
from pydantic import BaseModel, Field

from . import core as s
from .core import env

app = FastAPI(docs_url=None, redoc_url=None, openapi_url=None)
DEMO = env("PULSE_DEMO") == "1"
if DEMO and (s.DB.name != "demo.db" or env("PULSE_WORKER")):
    raise RuntimeError("Запускайте демо только с отдельной базой demo.db")


@app.get("/")
def home():
    return FileResponse(
        s.ROOT / "miniapp/index.html", headers={"Cache-Control": "no-store"}
    )


@app.exception_handler(ValueError)
async def bad(request, exc):
    return JSONResponse({"detail": str(exc)}, 400)


@app.exception_handler(LookupError)
async def missing(request, exc):
    return JSONResponse({"detail": "Заявка не найдена"}, 404)


def auth(x_telegram: str = Header(""), x_demo: str = Header("")):
    if DEMO:
        return {
            "id": x_demo if x_demo in ("1", "2", "3") else "1",
            "admin": x_demo == "2",
            "demo": True,
            "name": {"2": "Ирина Котова", "3": "Олег Зорин"}.get(
                x_demo, "Алексей Морозов"
            ),
        }
    try:
        pairs = parse_qsl(x_telegram, strict_parsing=True, keep_blank_values=True)
        data = dict(pairs)
        if len(pairs) != len(data) or len(x_telegram) > 8192:
            raise ValueError()
        signature = data.pop("hash")
        token = env("TELEGRAM_BOT_TOKEN")
        if not token or not 0 <= time.time() - int(data["auth_date"]) < 86400:
            raise ValueError()
        key = hmac.digest(b"WebAppData", token.encode(), "sha256")
        msg = "\n".join(f"{k}={v}" for k, v in sorted(data.items()))
        if not hmac.compare_digest(
            signature, hmac.new(key, msg.encode(), hashlib.sha256).hexdigest()
        ):
            raise ValueError()
        user = json.loads(data["user"])
        uid = str(int(user["id"]))
        return dict(
            id=uid,
            admin=uid in env("TELEGRAM_ADMIN_IDS", "").replace(" ", "").split(","),
            demo=False,
            name=" ".join(filter(None, [user.get("first_name"), user.get("last_name")]))
            or uid,
        )
    except (ValueError, TypeError, KeyError):
        raise HTTPException(401, "Откройте приложение через Telegram")


User = Annotated[dict, Depends(auth)]


def admin(u):
    if not u["admin"]:
        raise HTTPException(403, "Только для дежурного")


@app.get("/api/me")
def me(u: User):
    return u


@app.middleware("http")
async def cache_policy(request, call_next):
    response = await call_next(request)
    response.headers["Cache-Control"] = "no-store"
    return response


@app.get("/style.css")
def styles():
    return FileResponse(s.ROOT / "miniapp/style.css")


@app.get("/api/admin/panel")
def panel(u: User):
    admin(u)
    return FileResponse(s.ROOT / "miniapp/admin.html")


@app.get("/desk")
def desk(x_telegram: str | None = Header(None), x_demo: str = Header("")):
    if x_telegram is None and not DEMO:
        return FileResponse(s.ROOT / "miniapp/desk-login.html", status_code=401)
    admin(auth(x_telegram or "", x_demo))
    return FileResponse(s.ROOT / "miniapp/desk.html")


@app.get("/api/incidents")
def incidents(u: User):
    return s.listing(None if u["admin"] else u["id"])


@app.post("/api/incidents")
def register(
    f: s.Facts, u: User, x_request_id: str = Header(min_length=8, max_length=100)
):
    uid = u["id"]

    ref = f"miniapp:request:{uid}:{uuid.UUID(x_request_id)}"
    try:
        ticket, _ = s.create(f, "Telegram " + uid, uid, ref)
    except s.Conflict as exc:
        raise HTTPException(409, str(exc))
    return s.get(ticket, uid)


@app.get("/api/incidents/{ticket}")
def detail(ticket: int, u: User):
    return s.get(ticket, None if u["admin"] else u["id"])


class Change(BaseModel):
    status: str
    comment: str = Field(default="", max_length=500)


@app.post("/api/incidents/{ticket}/status")
def status(ticket: int, body: Change, u: User):
    admin(u)
    return s.change(ticket, body.status, u["id"], body.comment)


@app.get("/api/reports")
def reports(u: User, from_date: str | None = None, to_date: str | None = None):
    admin(u)
    return s.report(from_date, to_date)


if __name__ == "__main__":
    import sys, uvicorn

    if "--menu" in sys.argv:
        from .channels import telegram

        telegram(
            "setChatMenuButton",
            menu_button={
                "type": "web_app",
                "text": "Заявки",
                "web_app": {"url": env("TELEGRAM_MINI_APP_URL")},
            },
        )
    else:
        uvicorn.run(
            app, host="127.0.0.1", port=8765 if DEMO else 8766, access_log=False
        )

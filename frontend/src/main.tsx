import React, { useState, useEffect } from "react";
import { createRoot } from "react-dom/client";
import {
  Activity,
  UserRound,
  House,
  ClipboardList,
  Check,
  GitBranch,
  Wifi,
  LockKeyhole,
  ChevronRight,
  Plus,
  ChartColumn,
  ArrowLeft,
  Palette,
} from "lucide-react";
import "@fontsource-variable/manrope";
import art from "./flight.svg?raw";
import "./style.css";

const themes = [
  ["Океан", "215EF0", "F3F6FB", "EAF1FF", "B6D1FF", "164BC3"],
  ["Ирис", "7241D5", "F6F4FC", "F0EAFF", "D5C2FF", "50249F"],
  ["Хвоя", "007969", "F1F8F6", "DCF5EF", "9ADDCB", "00574D"],
  ["Ягода", "B22970", "FCF4F8", "FCE5F1", "F6B7D6", "861F56"],
  ["Графит", "36465F", "F3F4F6", "E6EBF1", "B6C2D3", "1E2D43"],
];
function initialColor() {
  try {
    return Math.max(
      0,
      themes.findIndex((t) => t[0] === localStorage.getItem("pulse.theme")),
    );
  } catch {
    return 0;
  }
}

type User = {
  id: number;
  name: string;
  admin: boolean;
  demo: boolean;
};
type Ticket = {
  id: number;
  title: string;
  description: string;
  service_name: string;
  source: string;
  status: string;
  created: string;
  decision: { priority: string; reasons: string[]; matched_rules: string[] };
  history: { status: string; at: string; comment: string }[];
};
const labels: Record<string, string> = {
  NEW: "Новая",
  IN_PROGRESS: "В работе",
  RESOLVED: "Решена",
  CLOSED: "Закрыта",
};
const priorities: Record<string, string> = {
  CRITICAL: "Критический",
  HIGH: "Высокий",
  MEDIUM: "Средний",
  LOW: "Низкий",
  NEEDS_TRIAGE: "Уточнение",
};
const steps: Record<string, string[]> = {
  NEW: ["IN_PROGRESS", "CLOSED"],
  IN_PROGRESS: ["RESOLVED", "CLOSED"],
  RESOLVED: ["CLOSED", "IN_PROGRESS"],
  CLOSED: [],
};
const actions: Record<string, string> = {
  IN_PROGRESS: "Взять в работу",
  RESOLVED: "Отметить решённой",
  CLOSED: "Закрыть заявку",
};
const tgData =
  new URLSearchParams(location.hash.slice(1)).get("tgWebAppData") || "";

type TelegramApp = {
  ready(): void;
  expand(): void;
  BackButton: {
    show(): void;
    hide(): void;
    onClick(fn: () => void): void;
    offClick(fn: () => void): void;
  };
};
const telegram = () =>
  (window as Window & { Telegram?: { WebApp?: TelegramApp } }).Telegram?.WebApp;
const demo = new URLSearchParams(location.search).get("demo") || "1";
if (location.protocol === "file:") location.replace("http://127.0.0.1:8765/");
const pretty = (stamp: string) =>
  new Date(stamp).toLocaleString("ru-RU", {
    day: "numeric",
    month: "short",
    hour: "2-digit",
    minute: "2-digit",
  });
async function api(url: string, body?: object, key = "") {
  const res = await fetch("/api/" + url, {
    method: body ? "POST" : "GET",
    headers: {
      "Content-Type": "application/json",
      "X-Telegram": tgData,
      "X-Demo": demo,
      "X-Request-Id": key,
    },
    body: body ? JSON.stringify(body) : undefined,
  });
  const data = await res.json();
  if (!res.ok)
    throw Error(
      typeof data.detail === "string"
        ? data.detail
        : "Проверьте заполнение полей",
    );
  return data;
}
function App() {
  const [user, identify] = useState<User>();
  const [error, warn] = useState("");
  const [busy, lock] = useState(false);
  const [tickets, update] = useState<Ticket[]>([]);
  const [selected, show] = useState<Ticket>();
  const [query, search] = useState("");
  const [filter, chooseStatus] = useState("");
  const [priority, choosePriority] = useState("");
  const [source, chooseSource] = useState("");
  const [request, key] = useState(() => crypto.randomUUID());
  const [origin, remember] = useState("home");
  const admin = !!user?.admin;
  const initials = user?.name
    .split(" ")
    .map((n) => n[0])
    .slice(0, 2)
    .join("");
  async function task(fn: () => Promise<void>) {
    if (busy) return;
    lock(true);
    warn("");
    try {
      await fn();
    } catch (e) {
      warn(e instanceof Error ? e.message : "Ошибка подключения");
    } finally {
      lock(false);
    }
  }
  async function refresh() {
    const [u, items] = await Promise.all([api("me"), api("incidents")]);
    identify(u);
    update(items);
  }
  const [screen, change] = useState("home");
  useEffect(() => {
    task(refresh);
  }, []);
  useEffect(() => {
    if (!user) return;
    let active = true;
    const timer = setInterval(async () => {
      try {
        const items = await api("incidents");
        if (active) {
          update(items);
          warn((previous) =>
            previous.startsWith("Нет связи") ? "" : previous,
          );
        }
        if (screen === "detail" && selected) {
          const t = await api("incidents/" + selected.id);
          if (active) show(t);
        }
      } catch {
        if (active) warn("Нет связи с сервером. Повторяем подключение.");
      }
    }, 12000);
    return () => {
      active = false;
      clearInterval(timer);
    };
  }, [user?.id, screen, selected?.id]);

  const [color, choose] = useState(initialColor);

  const [reverse, back] = useState(false);
  function set(next: string) {
    if (next === screen) return;
    back(
      views.includes(next) &&
        (!views.includes(screen) ||
          views.indexOf(next) < views.indexOf(screen)),
    );

    warn("");
    change(next);
    window.scrollTo(0, 0);
  }
  const [saved, persist] = useState(true);
  const [name, accent, bg, tint, pale, shade] = themes[color];
  const style = Object.fromEntries(
    [accent, bg, tint, pale, shade].map((c, i) => [
      "--" + ["accent", "bg", "tint", "pale", "shade"][i],
      "#" + c,
    ]),
  );
  function select(i: number) {
    choose(i);
    try {
      localStorage.setItem("pulse.theme", themes[i][0]);
      persist(true);
    } catch {
      persist(false);
    }
  }
  const nav = admin
    ? ["Очередь", "Аналитика", "Профиль"]
    : ["Главная", "Заявки", "Профиль"];
  const views = ["home", "list", "profile"];
  const active = Math.max(0, views.indexOf(screen));
  const home = screen === "home";
  const profile = screen === "profile";
  const stats = admin && screen === "list";

  const shown = tickets.filter(
    (t) =>
      (!filter || t.status === filter) &&
      (!source || source === t.source) &&
      (!priority || priority === t.decision.priority) &&
      (t.id + " " + t.title + " " + t.service_name)
        .toLowerCase()
        .includes(query.trim().toLowerCase()),
  );
  const days = Array.from({ length: 7 }, (_, i) => {
    const day = new Date();
    day.setDate(day.getDate() - 6 + i);
    return day;
  });
  const counts = days.map(
    (day) =>
      tickets.filter(
        (t) => new Date(t.created).toDateString() === day.toDateString(),
      ).length,
  );
  const total = counts.reduce((a, b) => a + b, 0);

  const goBack = () => set(screen === "detail" ? origin : "home");
  useEffect(() => {
    const button = telegram()?.BackButton;
    if (!button) return;
    if (screen === "home") button.hide();
    else button.show();
    button.onClick(goBack);
    return () => button.offClick(goBack);
  }, [screen, origin]);

  if (!user)
    return (
      <main>
        <article>
          {error || "Загружаем заявки…"}
          {error && (
            <button className="primary" onClick={() => task(refresh)}>
              Обновить
            </button>
          )}
        </article>
      </main>
    );
  return (
    <div className="shell" style={style as React.CSSProperties}>
      <main>
        <header>
          {home ? (
            <>
              <span className="logo">
                <Activity />
              </span>
              <strong>Пульс</strong>
              <small>{admin ? "Дежурный" : "IT-поддержка"}</small>
              <button
                aria-label="Профиль"
                className="avatar"
                onClick={() => set("profile")}
              >
                {initials}
              </button>
            </>
          ) : (
            <>
              <button aria-label="Назад" className="back" onClick={goBack}>
                <ArrowLeft size={20} />
              </button>
              <b>
                {profile
                  ? "Профиль"
                  : screen === "detail"
                    ? "Карточка заявки"
                    : screen === "new"
                      ? "Новая заявка"
                      : stats
                        ? "Аналитика"
                        : "Все заявки"}
              </b>
            </>
          )}
        </header>
        {error && (
          <article role="alert" className="critical">
            {error}
          </article>
        )}
        <section key={screen} className={"slide" + (reverse ? " reverse" : "")}>
          {profile && (
            <>
              <div className="identity">
                <div className="avatar">{initials}</div>
                <h2>{user.name}</h2>
                <p>{admin ? "Дежурный" : "Пользователь"}</p>
              </div>
              <article className="picker">
                <div className="line">
                  <Palette size={21} />
                  <b>Цветовая палитра</b>
                  <small aria-live="polite">{name}</small>
                </div>
                <div
                  role="group"
                  aria-label="Цветовая палитра"
                  className="colors"
                >
                  {themes.map(([label, hex], i) => (
                    <button
                      key={label}
                      aria-pressed={i === color}
                      onClick={() => select(i)}
                    >
                      <span style={{ background: "#" + hex }}>
                        {i === color && <Check size={20} strokeWidth={3} />}
                      </span>
                      {label}
                    </button>
                  ))}
                </div>
                {!saved && <p>Выбор действует до закрытия страницы.</p>}
              </article>
              <button className="primary" onClick={() => set("home")}>
                На главную <ChevronRight size={19} />
              </button>
              <button className="line option" onClick={() => set("list")}>
                {admin ? <ChartColumn /> : <ClipboardList />}
                {admin ? "Аналитика" : "Мои заявки"}
                <ChevronRight />
              </button>

              <article className="line">
                <UserRound />
                <b>Telegram ID</b>
                <small>{user.id}</small>
              </article>
              {user.demo && (
                <>
                  <div className="caption">Демо-режим</div>
                  <button
                    className="line option"
                    onClick={() => {
                      location.search = "?demo=" + (admin ? 1 : 2);
                    }}
                  >
                    <UserRound />
                    {admin
                      ? "Вернуться к роли пользователя"
                      : "Перейти к роли дежурного"}
                    <ChevronRight />
                  </button>
                </>
              )}
            </>
          )}
          {home && !admin && (
            <button className="hero" onClick={() => set("new")}>
              <div dangerouslySetInnerHTML={{ __html: art }} />
              <strong>Нужна помощь?</strong>
              <span>Опишите проблему</span>
              <b>
                <Plus size={19} />
                Создать заявку
              </b>
            </button>
          )}
          {(home || (screen === "list" && !admin)) && (
            <>
              <div className="heading">
                <h2>
                  {admin ? "Очередь заявок" : home ? "Мои заявки" : "История"}
                </h2>
                {home && (
                  <button onClick={() => set("list")}>
                    {admin ? "Аналитика" : "Все заявки"}{" "}
                    <ChevronRight size={16} />
                  </button>
                )}
              </div>

              {(admin || screen === "list") && (
                <>
                  <input
                    aria-label="Поиск"
                    placeholder="Номер, тема или сервис"
                    value={query}
                    onChange={(e) => search(e.target.value)}
                  />
                  <div className="filters">
                    {[
                      [filter, chooseStatus, "Статус", labels],
                      [priority, choosePriority, "Приоритет", priorities],
                      [
                        source,
                        chooseSource,
                        "Канал",
                        {
                          "Mini App": "Mini App",
                          MCP: "MCP",
                        },
                      ],
                    ].map(([v, fn, l, o]: any) => (
                      <select
                        key={l}
                        aria-label={l}
                        value={v}
                        onChange={(e) => fn(e.target.value)}
                      >
                        <option value="">{l}</option>
                        {Object.keys(o).map((k) => (
                          <option key={k} value={k}>
                            {o[k]}
                          </option>
                        ))}
                      </select>
                    ))}
                  </div>
                </>
              )}
              {!shown.length && (
                <article>
                  {tickets.length ? "Нет совпадений" : "Заявок пока нет"}
                </article>
              )}
              {shown.slice(0, home && !admin ? 3 : undefined).map((t) => {
                const i = /git/i.test(t.service_name)
                    ? 0
                    : /vpn/i.test(t.service_name)
                      ? 2
                      : 1,
                  Icon = [GitBranch, Wifi, LockKeyhole][i];
                return (
                  <button
                    key={t.id}
                    className="ticket"
                    onClick={() =>
                      task(async () => {
                        show(await api("incidents/" + t.id));
                        remember(screen);
                        set("detail");
                      })
                    }
                  >
                    <span className={"icon i" + i}>
                      <Icon size={22} />
                    </span>
                    <div>
                      <b>{t.title}</b>
                      <p>
                        №{t.id} · {t.source} · {pretty(t.created)}
                      </p>
                      <small
                        className={
                          ["RESOLVED", "CLOSED"].includes(t.status) ? "s2" : ""
                        }
                      >
                        {labels[t.status]}
                      </small>{" "}
                      {admin && (
                        <small
                          className={
                            t.decision.priority === "CRITICAL" ? "critical" : ""
                          }
                        >
                          {priorities[t.decision.priority]}
                        </small>
                      )}
                    </div>
                    <ChevronRight size={18} />
                  </button>
                );
              })}
              <button className="line option" onClick={() => set("profile")}>
                <Palette />
                Цветовая палитра<small>{name}</small>
              </button>
            </>
          )}
          {stats && (
            <>
              <h2>За последние 7 дней</h2>
              <article>
                Получено заявок<h1>{total}</h1>
                <div className="chart">
                  {counts.map((v, i) => (
                    <div key={i}>
                      {v}
                      <div
                        style={{
                          height: Math.max(
                            3,
                            (120 * v) / Math.max(1, ...counts),
                          ),
                          background:
                            v === Math.max(...counts)
                              ? "var(--accent)"
                              : "var(--pale)",
                        }}
                      />
                      {days[i].toLocaleDateString("ru-RU", {
                        weekday: "short",
                      })}
                    </div>
                  ))}
                </div>
              </article>
              {["source", "priority"].map((type, i) => (
                <article key={type}>
                  <b>{i ? "Приоритеты" : "Каналы"} · за всё время</b>
                  {Object.entries(
                    tickets.reduce<Record<string, number>>((a, t) => {
                      const k = i ? priorities[t.decision.priority] : t.source;
                      a[k] = (a[k] || 0) + 1;
                      return a;
                    }, {}),
                  ).map(([label, v]) => (
                    <p key={label}>
                      {label} · {v}
                    </p>
                  ))}
                </article>
              ))}
            </>
          )}
          {screen === "detail" && selected && (
            <>
              <article>
                <small>{labels[selected.status]}</small>
                <h2>{selected.title}</h2>
                <p>
                  №{selected.id} · {selected.source} ·{" "}
                  {pretty(selected.created)}
                </p>
                {selected.description}
              </article>
              {admin && (
                <article>
                  <b>
                    Решение CLIPS · {priorities[selected.decision.priority]}
                  </b>
                  {selected.decision.reasons.map((reason) => (
                    <p key={reason}>{reason}</p>
                  ))}
                  <details>
                    <summary>Сработавшие правила</summary>
                    {selected.decision.matched_rules.join(", ")}
                  </details>
                </article>
              )}
              <article>
                <b>История заявки</b>
                {selected.history.map((item, i) => (
                  <p key={i}>
                    {pretty(item.at)} · {labels[item.status]} {item.comment}
                  </p>
                ))}
              </article>
              {admin &&
                steps[selected.status].map((status) => (
                  <button
                    disabled={busy}
                    key={status}
                    className={status === "CLOSED" ? "option" : "primary"}
                    onClick={() =>
                      task(async () => {
                        show(
                          await api("incidents/" + selected.id + "/status", {
                            status,
                          }),
                        );
                        await refresh();
                      })
                    }
                  >
                    {actions[status]}
                  </button>
                ))}
              <button className="option" onClick={goBack}>
                К заявкам
              </button>
            </>
          )}

          {screen === "new" && (
            <form
              onSubmit={(e) => {
                e.preventDefault();
                const body = Object.fromEntries(new FormData(e.currentTarget));
                task(async () => {
                  show(await api("incidents", body, request));
                  key(crypto.randomUUID());
                  remember("home");
                  set("detail");
                  await refresh();
                });
              }}
            >
              <article>
                <label>
                  Сервис
                  <input
                    name="service_name"
                    placeholder="Например, Git"
                    required
                    maxLength={200}
                  />
                </label>
                <label>
                  Тема
                  <input
                    name="title"
                    placeholder="Сервер недоступен"
                    required
                    minLength={3}
                    maxLength={200}
                  />
                </label>
                <label>
                  Описание
                  <textarea
                    name="description"
                    rows={3}
                    required
                    minLength={5}
                    maxLength={4000}
                    placeholder="Что произошло?"
                  />
                </label>
                <label>
                  Категория
                  <select name="category">
                    <option value="Server">Сервер</option>
                    <option value="Network">Сеть</option>
                    <option value="Database">База данных</option>
                    <option value="Access">Доступ</option>
                    <option value="Application">Приложение</option>
                    <option value="Hardware">Оборудование</option>
                    <option value="Other">Другое</option>
                  </select>
                </label>
                <label>
                  Состояние сервиса
                  <select name="service_status" required defaultValue="">
                    <option disabled value="">
                      Выберите состояние
                    </option>
                    <option value="unavailable">Недоступен</option>
                    <option value="intermittent">Перебои</option>
                    <option value="degraded">Замедление</option>
                    <option value="operational">Работает</option>
                  </select>
                </label>
                <label>
                  Кого затронуло
                  <select name="affected_scope" required defaultValue="">
                    <option disabled value="">
                      Выберите масштаб
                    </option>
                    <option value="single_user">Только меня</option>
                    <option value="several_users">Несколько человек</option>
                    <option value="team">Всю команду</option>
                    <option value="whole_service">Всех пользователей</option>
                  </select>
                </label>
              </article>
              <button disabled={busy} className="primary">
                Отправить заявку
              </button>
            </form>
          )}
        </section>
      </main>
      <nav>
        {nav.map((v, i) => {
          const Icon = (
            admin
              ? [ClipboardList, ChartColumn, UserRound]
              : [House, ClipboardList, UserRound]
          )[i];
          return (
            <button
              key={v}
              aria-current={active === i ? "page" : undefined}
              onClick={() => set(views[i])}
            >
              <Icon size={22} />
              {v}
            </button>
          );
        })}
      </nav>
    </div>
  );
}

const root = createRoot(document.getElementById("root")!);
function mount() {
  root.render(<App />);
  telegram()?.ready();
  telegram()?.expand();
}
if (tgData) {
  const sdk = document.createElement("script");
  sdk.src = "https://telegram.org/js/telegram-web-app.js";
  sdk.onload = mount;
  sdk.onerror = mount;
  document.head.appendChild(sdk);
} else mount();

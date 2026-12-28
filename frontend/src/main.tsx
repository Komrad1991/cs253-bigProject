import { flushSync } from "react-dom";
import { Choice, closeChoice } from "./Choice";
import {
  CircleDot,
  Flag,
  Layers,
  Users,
  Radio,
  Send,
  Search,
} from "lucide-react";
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
import { CircleCheck, Clock, Inbox } from "lucide-react";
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
      themes.findIndex(
        (t) => t[0] === (localStorage.getItem("pulse.theme") ?? "Ирис"),
      ),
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
    const previous =
      views.includes(next) &&
      (!views.includes(screen) || views.indexOf(next) < views.indexOf(screen));
    const navigate = () => {
      back(previous);
      warn("");
      change(next);
    };
    if (
      !document.startViewTransition ||
      matchMedia("(prefers-reduced-motion: reduce)").matches
    ) {
      navigate();
      window.scrollTo(0, 0);
      return;
    }
    document.documentElement.dataset.direction = previous ? "back" : "forward";
    document.startViewTransition(() => flushSync(navigate));
  }
  const [saved, persist] = useState(true);
  const [name, hex] = themes[color];
  const style = {
    "--brand": "#" + hex,
    "--accent": ["#89afff", "#b69aff", "#64dfbd", "#ff92c4", "#b5c5df"][color],
  };
  const [period, range] = useState(7);
  const recent = tickets.filter((t) => {
    const start = new Date();
    start.setHours(0, 0, 0, 0);
    start.setDate(start.getDate() - period + 1);
    return new Date(t.created) >= start;
  });
  const done = recent.filter((t) =>
    ["RESOLVED", "CLOSED"].includes(t.status),
  ).length;
  const percent = recent.length ? Math.round((done * 100) / recent.length) : 0;
  const working = recent.filter((t) => t.status === "IN_PROGRESS").length;
  const bars = Array.from({ length: period === 1 ? 8 : period }, (_, i) => {
    const date = new Date();
    date.setDate(date.getDate() - period + 1 + (period === 1 ? 0 : i));
    return recent.filter((t) =>
      period === 1
        ? Math.floor(new Date(t.created).getHours() / 3) === i
        : new Date(t.created).toDateString() === date.toDateString(),
    ).length;
  });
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

  const shown =
    home && !admin
      ? tickets
      : tickets.filter(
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
    const handle = () => {
      const dialog = document.querySelector<HTMLDialogElement>("dialog[open]");
      if (dialog) closeChoice(dialog);
      else goBack();
    };
    button.onClick(handle);
    return () => button.offClick(handle);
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
      <main key={screen}>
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
          {((home && !admin) || stats) && (
            <>
              <div className="period">
                {[1, 7, 30].map((n, i) => (
                  <button
                    key={n}
                    aria-pressed={period === n}
                    onClick={() => range(n)}
                  >
                    {["Сегодня", "7 дней", "30 дней"][i]}
                  </button>
                ))}
              </div>
              <div className="metrics">
                <div>
                  <b>
                    <Inbox />
                    Заявки
                  </b>
                  <strong>{recent.length}</strong>
                  <div className="bars" aria-hidden="true">
                    {bars.map((v, i) => (
                      <i
                        key={i}
                        style={{
                          height: 4 + (36 * v) / Math.max(1, ...bars),
                          opacity: v ? 1 : 0.18,
                        }}
                      />
                    ))}
                  </div>
                </div>
                <div>
                  <b>
                    <CircleCheck />
                    Решено
                  </b>
                  <svg className="gauge" viewBox="0 0 140 94">
                    <defs>
                      <linearGradient id="arc">
                        <stop stopColor="var(--accent)" />
                        <stop offset="1" stopColor="#f17bd3" />
                      </linearGradient>
                    </defs>
                    {[0, 1].map((i) => (
                      <path
                        key={i}
                        d="M 14 84 A 60 60 0 1 1 126 84"
                        fill="none"
                        stroke={i ? "url(#arc)" : "#494950"}
                        strokeWidth="9"
                        strokeLinecap="round"
                        pathLength="100"
                        strokeDasharray={i ? percent + " 100" : undefined}
                        opacity={i && !percent ? 0 : 1}
                      />
                    ))}
                    <text x="70" y="61">
                      {recent.length ? percent + "%" : "—"}
                    </text>
                    <text x="70" y="81">
                      {done} из {recent.length}
                    </text>
                  </svg>
                </div>
                <div>
                  <b>
                    <Clock />В работе
                  </b>
                  <strong>{working}</strong>
                  <div className="meter">
                    <i
                      style={{
                        width: (working * 100) / (recent.length || 1) + "%",
                      }}
                    />
                  </div>
                </div>
                <div>
                  <b>
                    <CircleDot />
                    Новые
                  </b>
                  <strong>{recent.length - done - working}</strong>
                  <div className="meter pink">
                    <i
                      style={{
                        width:
                          ((recent.length - done - working) * 100) /
                            (recent.length || 1) +
                          "%",
                      }}
                    />
                  </div>
                </div>
              </div>
              {!admin && (
                <button className="create" onClick={() => set("new")}>
                  <Plus size={21} />
                  Создать заявку
                </button>
              )}
            </>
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
                  <div className="query">
                    <Search size={19} />
                    <input
                      aria-label="Поиск"
                      placeholder="Номер, тема или сервис"
                      value={query}
                      onChange={(e) => search(e.target.value)}
                    />
                  </div>
                  <div className="filters">
                    <Choice
                      label="Статус"
                      icon={CircleDot}
                      options={labels}
                      value={filter}
                      onChange={chooseStatus}
                      reset="Все статусы"
                    />
                    <Choice
                      label="Приоритет"
                      icon={Flag}
                      options={priorities}
                      value={priority}
                      onChange={choosePriority}
                      reset="Все приоритеты"
                    />
                    <Choice
                      label="Канал"
                      icon={Send}
                      options={{ "Mini App": "Mini App", MCP: "MCP" }}
                      value={source}
                      onChange={chooseSource}
                      reset="Все каналы"
                    />
                  </div>
                  {(query || filter || priority || source) && (
                    <div className="filter-results">
                      <span>Найдено: {shown.length}</span>
                      <button
                        type="button"
                        onClick={() => {
                          search("");
                          chooseStatus("");
                          choosePriority("");
                          chooseSource("");
                        }}
                      >
                        Сбросить всё
                      </button>
                    </div>
                  )}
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
                const missing =
                  e.currentTarget.querySelector<HTMLButtonElement>(
                    "[data-unset]",
                  );
                if (missing) {
                  missing.focus();
                  missing.click();
                  return;
                }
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

                <Choice
                  name="category"
                  label="Категория"
                  icon={Layers}
                  initial="Server"
                  options={{
                    Server: "Сервер",
                    Network: "Сеть",
                    Database: "База данных",
                    Access: "Доступ",
                    Application: "Приложение",
                    Hardware: "Оборудование",
                    Other: "Другое",
                  }}
                />
                <Choice
                  name="service_status"
                  label="Состояние сервиса"
                  icon={Radio}
                  placeholder="Выберите состояние"
                  options={{
                    unavailable: "Недоступен",
                    intermittent: "Перебои",
                    degraded: "Замедление",
                    operational: "Работает",
                  }}
                />
                <Choice
                  name="affected_scope"
                  label="Кого затронуло"
                  icon={Users}
                  placeholder="Выберите масштаб"
                  options={{
                    single_user: "Только меня",
                    several_users: "Несколько человек",
                    team: "Всю команду",
                    whole_service: "Всех пользователей",
                  }}
                />
              </article>
              <button disabled={busy} className="primary">
                Отправить заявку
              </button>
            </form>
          )}
        </section>
      </main>
      <nav hidden={!views.includes(screen)}>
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

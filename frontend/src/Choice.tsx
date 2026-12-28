import React, { useId, useRef, useState } from "react";
import {
  ChevronDown,
  Check,
  X,
  Layers,
  CircleDashed,
  CircleCheck,
  CircleDot,
  CircleX,
  Flag,
  AlertTriangle,
  ArrowUp,
  Minus,
  ArrowDown,
  MessageCircleQuestion,
  Server,
  Network,
  Database,
  KeyRound,
  AppWindow,
  Monitor,
  Ellipsis,
  User,
  Users,
  UsersRound,
  Globe,
  Activity,
  Radio,
  Smartphone,
  Workflow,
  type LucideIcon,
} from "lucide-react";
const symbols: Record<string, LucideIcon> = {
  NEW: CircleDot,
  IN_PROGRESS: CircleDashed,
  RESOLVED: CircleCheck,
  CLOSED: CircleX,
  CRITICAL: AlertTriangle,
  HIGH: ArrowUp,
  MEDIUM: Minus,
  LOW: ArrowDown,
  NEEDS_TRIAGE: MessageCircleQuestion,
  Server,
  Network,
  Database,
  Access: KeyRound,
  Application: AppWindow,
  Hardware: Monitor,
  Other: Ellipsis,
  single_user: User,
  several_users: Users,
  team: UsersRound,
  whole_service: Globe,
  unavailable: CircleX,
  intermittent: Radio,
  degraded: Activity,
  operational: CircleCheck,
  "Mini App": Smartphone,
  MCP: Workflow,
};
const tones: Record<string, string> = {
  CRITICAL: "#C82B46",
  HIGH: "#B95B06",
  MEDIUM: "#956600",
  LOW: "#147665",
  RESOLVED: "#147665",
  CLOSED: "#58687D",
  unavailable: "#C82B46",
  operational: "#147665",
};
type Props = {
  label: string;
  options: Record<string, string>;
  icon: LucideIcon;
  value?: string;
  onChange?: (v: string) => void;
  reset?: string;
  name?: string;
  placeholder?: string;
  initial?: string;
};
export async function closeChoice(el: HTMLDialogElement) {
  if (!el.open || el.dataset.closing) return;
  if (!el.closest(".filter-wrap")) return el.close();
  el.dataset.closing = "true";
  // Keep the modal and focus trap active through the exit transition.
  await Promise.allSettled(
    el.getAnimations().map((animation) => animation.finished),
  );
  el.close();
  delete el.dataset.closing;
}

export function Choice({
  label,
  icon: Icon,
  options,
  value,
  onChange,
  reset,
  name,
  placeholder,
  initial = "",
}: Props) {
  const [local, setLocal] = useState(initial);
  const dialog = useRef<HTMLDialogElement>(null);
  const id = useId();
  const selected = value ?? local;
  const Current = symbols[selected] ?? Icon;
  const choices = Object.entries(options);
  if (reset) choices.unshift(["", reset]);
  function open() {
    const el = dialog.current!;
    el.showModal();
    const item =
      el.querySelector<HTMLButtonElement>("[aria-pressed=true]") ??
      el.querySelector<HTMLButtonElement>(".choice-row");
    item?.focus({ preventScroll: true });
    if (item)
      el.scrollTop = Math.max(
        0,
        item.offsetTop - (el.clientHeight - item.offsetHeight) / 2,
      );
  }
  return (
    <div className={reset ? "filter-wrap" : "choice-field"}>
      {!reset && <div className="choice-label">{label}</div>}
      {name && <input type="hidden" name={name} value={selected} />}
      <button
        type="button"
        className={"choice-trigger " + (selected ? "chosen" : "")}
        aria-haspopup="dialog"
        aria-controls={id}
        aria-label={selected ? label + ", " + options[selected] : label}
        data-unset={(!reset && !selected) || undefined}
        onClick={open}
      >
        <Current className="choice-icon" size={17} />
        <span>{options[selected] || placeholder || label}</span>
        <ChevronDown size={16} className="angle" />
      </button>
      <dialog
        id={id}
        ref={dialog}
        aria-labelledby={id + "-title"}
        className="choice-dialog"
        onCancel={(e) => {
          e.preventDefault();
          closeChoice(e.currentTarget);
        }}
        onClick={(e) => {
          if (e.target === e.currentTarget) closeChoice(e.currentTarget);
        }}
      >
        <div className="sheet">
          <div className="sheet-title">
            <h2 id={id + "-title"}>{label}</h2>
            <button
              type="button"
              aria-label="Закрыть"
              onClick={() => closeChoice(dialog.current!)}
            >
              <X size={19} />
            </button>
          </div>
          {choices.map(([key, text]) => {
            const Symbol = key ? (symbols[key] ?? Flag) : Layers;
            return (
              <button
                type="button"
                className="choice-row"
                key={key}
                aria-pressed={key === selected}
                onClick={() => {
                  if (dialog.current?.dataset.closing) return;
                  setLocal(key);
                  onChange?.(key);
                  closeChoice(dialog.current!);
                }}
              >
                <span
                  className="choice-symbol"
                  style={{ color: tones[key] || "var(--accent)" }}
                >
                  <Symbol size={19} />
                </span>
                {text}
                {key === selected && <Check size={19} strokeWidth={2.6} />}
              </button>
            );
          })}
        </div>
      </dialog>
    </div>
  );
}

// Small shared pieces: status dots, usage rings, dialogs, messages, and a few helpers.

import { createContext, useCallback, useContext, useEffect, useRef, useState, type ReactNode } from "react";
import type { Level } from "./types";

export const levelWord: Record<Level, string> = {
  error: "Urgent",
  warning: "Needs attention",
  ok: "Fine",
  unknown: "Not checked",
};

export const levelRank: Record<Level, number> = { error: 0, warning: 1, unknown: 2, ok: 3 };

export function Dot({ level, busy }: { level: Level; busy?: boolean }) {
  if (busy) return <span className="spinner" role="img" aria-label="Checking" />;
  return <span className={`dot dot-${level}`} role="img" aria-label={levelWord[level]} />;
}

export function RingGauge({ percent, level, label, detail }: { percent: number; level: Level; label: string; detail?: string }) {
  const r = 17;
  const around = 2 * Math.PI * r;
  return (
    <div className="ring" title={detail}>
      <svg viewBox="0 0 44 44" width="44" height="44" aria-hidden="true">
        <circle cx="22" cy="22" r={r} className="ring-track" />
        <circle
          cx="22" cy="22" r={r} className={`ring-value stroke-${level}`}
          strokeDasharray={`${(percent / 100) * around} ${around}`} transform="rotate(-90 22 22)"
        />
        <text x="22" y="26" textAnchor="middle" className="ring-text">{percent}</text>
      </svg>
      <span className="ring-label">
        {label} <span className="sr-only">{percent}%</span>
        {detail && <small>{detail}</small>}
      </span>
    </div>
  );
}

export function useStored<T>(key: string, initial: T): [T, (value: T) => void] {
  const [value, setValue] = useState<T>(() => {
    try {
      const saved = localStorage.getItem(key);
      return saved === null ? initial : (JSON.parse(saved) as T);
    } catch {
      return initial;
    }
  });
  const set = useCallback((next: T) => {
    setValue(next);
    try {
      localStorage.setItem(key, JSON.stringify(next));
    } catch {
      // Private windows can refuse storage; the choice still holds until the page closes.
    }
  }, [key]);
  return [value, set];
}

export function timeAgo(iso: string | null | undefined, now = Date.now()): string {
  if (!iso) return "";
  const seconds = Math.max(0, Math.round((now - new Date(iso).getTime()) / 1000));
  if (seconds < 45) return "just now";
  if (seconds < 3600) return `${Math.max(1, Math.round(seconds / 60))} min ago`;
  if (seconds < 86400) return `${Math.round(seconds / 3600)} h ago`;
  return `${Math.round(seconds / 86400)} days ago`;
}

export function clock(iso: string): string {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString(undefined, { month: "short", day: "numeric", hour: "2-digit", minute: "2-digit", second: "2-digit" });
}

export function ms(value: number | null | undefined): string {
  if (value === null || value === undefined) return "";
  return value >= 1000 ? `${(value / 1000).toFixed(value >= 10000 ? 1 : 2)} s` : `${Math.round(value)} ms`;
}

/** A modal dialog on the browser's own <dialog>, so focus and Esc behave as they should. */
export function Dialog({ title, onClose, children, wide }: { title: string; onClose: () => void; children: ReactNode; wide?: boolean }) {
  const ref = useRef<HTMLDialogElement>(null);
  useEffect(() => {
    const dialog = ref.current;
    if (dialog && !dialog.open) dialog.showModal();
  }, []);
  return (
    <dialog
      ref={ref} className={wide ? "dialog dialog-wide" : "dialog"} aria-label={title}
      onClose={onClose} onClick={(e) => e.target === ref.current && onClose()}
    >
      <header className="dialog-head">
        <h2>{title}</h2>
        <button className="icon-button" onClick={onClose} aria-label="Close">✕</button>
      </header>
      {children}
    </dialog>
  );
}

export function Confirm({ title, body, action, danger, onConfirm, onClose }: {
  title: string; body: string; action: string; danger?: boolean; onConfirm: () => void; onClose: () => void;
}) {
  return (
    <Dialog title={title} onClose={onClose}>
      <p className="dialog-body">{body}</p>
      <footer className="dialog-foot">
        <button autoFocus onClick={onClose}>Cancel</button>
        <button className={danger ? "danger" : "primary"} onClick={() => { onConfirm(); onClose(); }}>{action}</button>
      </footer>
    </Dialog>
  );
}

// ---------- Messages at the bottom of the window ----------

export interface Toast { id: number; title?: string; text: string; tone?: "error" | "plain"; action?: { label: string; run: () => void } }
type Push = (toast: Omit<Toast, "id">) => void;

const ToastContext = createContext<Push>(() => {});
export const useToast = () => useContext(ToastContext);

export function Toasts({ children }: { children: ReactNode }) {
  const [toasts, setToasts] = useState<Toast[]>([]);
  const next = useRef(1);
  const hovering = useRef(false);

  const drop = useCallback((id: number) => setToasts((all) => all.filter((t) => t.id !== id)), []);
  const push = useCallback<Push>((toast) => {
    const id = next.current++;
    // Three at most; the oldest makes room.
    setToasts((all) => [...all.slice(-2), { ...toast, id }]);
    const wait = () => setTimeout(() => (hovering.current ? wait() : drop(id)), toast.action ? 9000 : 6000);
    wait();
  }, [drop]);

  return (
    <ToastContext.Provider value={push}>
      {children}
      <div
        className="toasts" role="status" aria-live="polite"
        onMouseEnter={() => (hovering.current = true)} onMouseLeave={() => (hovering.current = false)}
      >
        {toasts.map((toast) => (
          <div key={toast.id} className={`toast ${toast.tone === "error" ? "toast-error" : ""}`}>
            <div className="toast-text">
              {toast.title && <strong>{toast.title}</strong>}
              <span>{toast.text}</span>
            </div>
            {toast.action && (
              <button onClick={() => { toast.action!.run(); drop(toast.id); }}>{toast.action.label}</button>
            )}
            <button className="icon-button" onClick={() => drop(toast.id)} aria-label="Dismiss">✕</button>
          </div>
        ))}
      </div>
    </ToastContext.Provider>
  );
}

/** Letters only have to come in order: "tapi" finds tuition-api. Lower is better; null is no match. */
export function fuzzy(needle: string, haystack: string): number | null {
  const n = needle.toLowerCase();
  const h = haystack.toLowerCase();
  if (!n) return 0;
  const direct = h.indexOf(n);
  if (direct >= 0) return direct;
  let at = 0;
  let gaps = 0;
  for (const ch of n) {
    const found = h.indexOf(ch, at);
    if (found < 0) return null;
    gaps += found - at;
    at = found + 1;
  }
  return 100 + gaps;
}

export async function copyText(text: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    return false;
  }
}

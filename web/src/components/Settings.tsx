// Settings: how it looks, which alerts you get, and when a number counts as a problem.

import { useEffect, useState } from "react";
import { api, ApiError } from "../api";
import type { Info, LimitSet, Limits } from "../types";
import { Dialog, copyText, useToast } from "../ui";

export type Theme = "system" | "light" | "dark";
export type AlertMode = "new" | "down" | "off";
type Section = "general" | "alerts" | "limits" | "about";

const sections: [Section, string][] = [["general", "General"], ["alerts", "Alerts"], ["limits", "Limits"], ["about", "About"]];

function LimitsForm({ limits, onSaved }: { limits: LimitSet; onSaved: (set: LimitSet) => void }) {
  const toast = useToast();
  const [draft, setDraft] = useState<Limits>(limits.defaults);
  useEffect(() => setDraft(limits.defaults), [limits.defaults]);

  const rows: [keyof Limits, string, string, number][] = [
    ["cpu", "CPU", "%", 100], ["memory", "Memory", "%", 100], ["storage", "Storage", "%", 100],
    ["errors", "Server errors in 24 hours", "", 1_000_000], ["expiry", "Expiry of secrets, keys and certificates", "days before", 90],
  ];
  const set = (key: keyof Limits, field: "warning" | "urgent", value: string) =>
    setDraft({ ...draft, [key]: { ...draft[key], [field]: value === "" ? (key === "errors" && field === "urgent" ? null : 1) : Number(value) } });

  const save = async (defaults: Limits | null) => {
    try {
      onSaved(await api.setLimits(defaults));
      toast({ text: defaults ? "Limits saved. Every card has been scored again." : "Back to Vigil’s defaults." });
    } catch (e) {
      toast({ tone: "error", text: (e as ApiError).message });
    }
  };

  return (
    <form onSubmit={(e) => { e.preventDefault(); void save(draft); }}>
      <p>When a card needs attention (orange) or is urgent (red). One plan, app, database or Redis cache can have its own, from Change limits in its details.</p>
      <table className="limits">
        <thead><tr><th></th><th>Needs attention</th><th>Urgent</th></tr></thead>
        <tbody>
          {rows.map(([key, label, unit, max]) => (
            <tr key={key}>
              <th scope="row">{label} {unit && <small>{unit}</small>}</th>
              <td><input type="number" min={1} max={max} required value={draft[key].warning} onChange={(e) => set(key, "warning", e.target.value)} aria-label={`${label}, needs attention`} /></td>
              <td><input type="number" min={1} max={max} required={key !== "errors"} placeholder={key === "errors" ? "never" : ""} value={draft[key].urgent ?? ""}
                onChange={(e) => set(key, "urgent", e.target.value)} aria-label={`${label}, urgent`} /></td>
            </tr>
          ))}
        </tbody>
      </table>
      <div className="row">
        <button type="button" className="quiet" onClick={() => void save(null)}>Use Vigil’s defaults</button>
        <span className="spacer" />
        <button type="submit" className="primary">Save limits</button>
      </div>
      {Object.keys(limits.resources).length > 0 && <p className="hint">{Object.keys(limits.resources).length} resources have limits of their own.</p>}
    </form>
  );
}

export function Settings({ info, theme, setTheme, layout, setLayout, alertMode, setAlertMode, limits, onLimits, testAlert, onClose }: {
  info: Info | null; theme: Theme; setTheme: (t: Theme) => void; layout: "grid" | "list"; setLayout: (l: "grid" | "list") => void;
  alertMode: AlertMode; setAlertMode: (m: AlertMode) => void; limits: LimitSet | null; onLimits: (set: LimitSet) => void;
  testAlert: () => void; onClose: () => void;
}) {
  const toast = useToast();
  const [section, setSection] = useState<Section>(() => (sessionStorage.getItem("vigil.settings") as Section) || "general");
  const go = (s: Section) => {
    setSection(s);
    sessionStorage.setItem("vigil.settings", s);
  };
  const notifications = typeof Notification === "undefined" ? "unsupported" : Notification.permission;
  const versionLine = `Vigil ${info?.version ?? ""}${info?.demo ? " (demo data)" : ""}`;

  return (
    <Dialog title="Settings" onClose={onClose} wide>
      <div className="settings">
        <nav aria-label="Settings sections">
          {sections.map(([id, label]) => (
            <button key={id} aria-current={section === id ? "page" : undefined} onClick={() => go(id)}>{label}</button>
          ))}
        </nav>
        <div className="settings-body">
          {section === "general" && (
            <>
              <h3>Appearance</h3>
              <div className="segmented" role="radiogroup" aria-label="Appearance">
                {(["system", "light", "dark"] as Theme[]).map((t) => (
                  <button key={t} role="radio" aria-checked={theme === t} onClick={() => setTheme(t)}>{t[0].toUpperCase() + t.slice(1)}</button>
                ))}
              </div>
              <h3>Cards</h3>
              <div className="segmented" role="radiogroup" aria-label="Card layout">
                <button role="radio" aria-checked={layout === "grid"} onClick={() => setLayout("grid")}>Grid</button>
                <button role="radio" aria-checked={layout === "list"} onClick={() => setLayout("list")}>Card list</button>
              </div>
              <h3>Keyboard</h3>
              <dl className="shortcuts">
                <div><dt><kbd>Ctrl</kbd> <kbd>K</kbd></dt><dd>Go to any resource, view or command</dd></div>
                <div><dt><kbd>/</kbd></dt><dd>Search the cards</dd></div>
                <div><dt><kbd>←</kbd> <kbd>→</kbd> <kbd>↑</kbd> <kbd>↓</kbd></dt><dd>Move between cards</dd></div>
                <div><dt><kbd>Ctrl</kbd> <kbd>,</kbd></dt><dd>Settings</dd></div>
                <div><dt><kbd>Ctrl</kbd> <kbd>Enter</kbd></dt><dd>Run a KQL query</dd></div>
              </dl>
            </>
          )}
          {section === "alerts" && (
            <>
              <p>When a check finds a problem that wasn’t there last time, Vigil shows an alert. Click it to open that resource.</p>
              <fieldset className="choices">
                <legend className="sr-only">Which alerts</legend>
                {([["new", "New issues", "Every problem a check didn’t find last time."], ["down", "Only when down", "Only when something stops answering."], ["off", "Off", "No alerts."]] as [AlertMode, string, string][]).map(([value, label, hint]) => (
                  <label key={value}>
                    <input type="radio" name="alerts" checked={alertMode === value} onChange={() => setAlertMode(value)} />
                    <span><b>{label}</b><small>{hint}</small></span>
                  </label>
                ))}
              </fieldset>
              <div className="row">
                <button onClick={testAlert}>Send a test alert</button>
                {notifications === "default" && (
                  <button onClick={() => void Notification.requestPermission().then((p) => toast({ text: p === "granted" ? "The browser will show Vigil’s alerts." : "The browser won’t show notifications, so alerts appear at the bottom of this page." }))}>
                    Let the browser notify me
                  </button>
                )}
              </div>
              <p className="hint">
                {notifications === "granted" && "Alerts arrive as browser notifications, and at the bottom of this page."}
                {notifications === "denied" && "This browser has notifications turned off for Vigil, so alerts appear at the bottom of this page only."}
                {notifications === "default" && "Until the browser may notify you, alerts appear at the bottom of this page only."}
                {notifications === "unsupported" && "This browser has no notifications, so alerts appear at the bottom of this page."}
                {" "}Alerts only arrive while this page is open.
              </p>
            </>
          )}
          {section === "limits" && (limits ? <LimitsForm limits={limits} onSaved={onLimits} /> : <p>Reading your limits…</p>)}
          {section === "about" && (
            <>
              <h3>{versionLine}</h3>
              <p>Health checks for your Azure resources, problems first. It signs in with your own <code>az login</code>, only reads, and keeps no credentials. Restart, Stop and Start are the only changes it can make in Azure.</p>
              <p>Checks run when the page opens and every {info?.intervalMinutes ?? 15} minutes while the server is running.</p>
              <p className="hint">Modelled on Lamplighter by Chad Holden (MIT License).</p>
              <button onClick={async () => toast({ text: (await copyText(versionLine)) ? "Copied the version." : "The browser didn’t allow copying." })}>Copy version</button>
            </>
          )}
        </div>
      </div>
    </Dialog>
  );
}

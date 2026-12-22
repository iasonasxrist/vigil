// The panel beside the cards: everything about the selected resource.

import { useMemo, useState } from "react";
import { api, ApiError } from "../api";
import type { Band, ErrorBand, LimitKind, LimitSet, Overrides, Resource, SiteAction, Target } from "../types";
import { Dialog, Dot, RingGauge, copyText, levelWord, useToast } from "../ui";
import type { CardActions } from "./Cards";

const linkWords: Record<string, string> = {
  site: "Open site", logStream: "Log stream", metrics: "Metrics", portal: "Azure portal",
  secrets: "Secrets in portal", credentials: "Certificates & secrets", diagnose: "Diagnose",
};
const actionWords: Record<SiteAction, string> = { restart: "Restart", stop: "Stop", start: "Start" };

function TrafficChart({ resource }: { resource: Resource }) {
  const points = resource.hourly;
  const peak = Math.max(1, ...points.map((p) => p.requests));
  const total = points.reduce((sum, p) => sum + p.requests, 0);
  const perHour = Math.round(total / Math.max(1, points.length));
  const width = 100 / points.length;
  return (
    <figure className="traffic">
      <figcaption>
        Requests in the last 24 hours <span>about {perHour.toLocaleString()} an hour</span>
      </figcaption>
      <svg viewBox="0 0 100 32" preserveAspectRatio="none" role="img" aria-label={`Requests per hour, about ${perHour} an hour, server errors in red`}>
        {points.map((p, i) => {
          const h = (p.requests / peak) * 30;
          const e = p.requests > 0 ? Math.min(h, Math.max(p.errors > 0 ? 1.5 : 0, (p.errors / peak) * 30)) : 0;
          return (
            <g key={i}>
              <rect x={i * width + 0.4} y={32 - h} width={width - 0.8} height={h} className="bar-requests" />
              {e > 0 && <rect x={i * width + 0.4} y={32 - e} width={width - 0.8} height={e} className="bar-errors" />}
            </g>
          );
        })}
      </svg>
    </figure>
  );
}

function TargetRow({ target, busy, act }: { target: Target; busy: boolean; act: CardActions["act"] }) {
  const name = target.slot ? `${target.siteName} / ${target.slot}` : target.siteName;
  return (
    <li className="target">
      <Dot level={target.level} />
      <div className="target-name">
        <span>{name}</span>
        <small>{target.statusText}</small>
      </div>
      {target.actions.map((a) => (
        <button key={a} className="small" disabled={busy} onClick={() => act({ id: target.id, name }, a)}>{actionWords[a]}</button>
      ))}
    </li>
  );
}

function VaultItems({ resource, startFilter }: { resource: Resource; startFilter: string }) {
  const [filter, setFilter] = useState(startFilter);
  const toast = useToast();
  const items = resource.vaultItems ?? [];
  const shown = useMemo(() => {
    const f = filter.trim().toLowerCase();
    return f ? items.filter((i) => [i.name, i.kind, i.contentType ?? "", ...i.tags].some((v) => v.toLowerCase().includes(f))) : items;
  }, [items, filter]);

  return (
    <section>
      <h3>Items in this vault <span className="count">{items.length}</span></h3>
      <input type="search" placeholder="Filter by name, type or tag" value={filter} onChange={(e) => setFilter(e.target.value)} aria-label="Filter vault items" />
      <ul className="vault-items">
        {shown.map((item) => (
          <li key={`${item.kind}/${item.name}`} className={item.enabled ? "" : "disabled"}>
            <div>
              {item.portalUrl
                ? <a href={item.portalUrl} target="_blank" rel="noreferrer">{item.name}</a>
                : <span>{item.name}</span>}
              <small>
                {item.kind}{!item.enabled && ", disabled"}{item.contentType && `, ${item.contentType}`}
                {item.tags.map((tag) => <span key={tag} className="tag">{tag}</span>)}
              </small>
            </div>
            <span className={`vault-expiry text-${item.expiryLevel === "ok" || !item.expiryLevel ? "muted" : item.expiryLevel}`}>
              {item.expires ?? "no expiry"}
            </span>
            <button
              className="icon-button" title="Copy its URI, for a Key Vault reference" aria-label={`Copy the URI of ${item.name}`}
              onClick={async () => toast({ text: (await copyText(item.uri)) ? `Copied ${item.uri}` : "The browser didn’t allow copying." })}
            >⧉</button>
          </li>
        ))}
        {shown.length === 0 && <li className="empty">Nothing in this vault matches “{filter}”.</li>}
      </ul>
      <p className="hint">Names and dates only. Vigil never reads a value.</p>
    </section>
  );
}

// ---------- A resource's own limits ----------

const limitWords: Record<LimitKind, string> = { cpu: "CPU %", memory: "Memory %", storage: "Storage %", errors: "Server errors in 24 h" };

export function LimitsDialog({ resource, limits, onSaved, onClose }: {
  resource: Resource; limits: LimitSet; onSaved: (set: LimitSet) => void; onClose: () => void;
}) {
  const key = resource.id.toLowerCase();
  const own = limits.resources[key] ?? {};
  const toast = useToast();
  const [draft, setDraft] = useState<Record<string, { warning: string; urgent: string }>>(() =>
    Object.fromEntries(resource.limitKinds.map((k) => {
      const band = (own[k] ?? limits.defaults[k]) as Band | ErrorBand;
      return [k, { warning: String(band.warning), urgent: band.urgent === null ? "" : String(band.urgent) }];
    })));

  const save = async (overrides: Overrides | null) => {
    try {
      onSaved(await api.setResourceLimits(resource.id, overrides));
      toast({ text: overrides ? `${resource.name} has its own limits now.` : `${resource.name} follows your defaults again.` });
      onClose();
    } catch (e) {
      toast({ tone: "error", text: (e as ApiError).message });
    }
  };

  const build = (): Overrides => {
    const out: Overrides = {};
    for (const k of resource.limitKinds) {
      const d = limits.defaults[k] as Band | ErrorBand;
      const warning = Number(draft[k].warning);
      const urgent = draft[k].urgent.trim() === "" ? null : Number(draft[k].urgent);
      // A limit set back to your default follows the default from then on.
      if (warning === d.warning && urgent === d.urgent) continue;
      if (k === "errors") out.errors = { warning, urgent };
      else out[k] = { warning, urgent: urgent ?? 100 };
    }
    return out;
  };

  return (
    <Dialog title={`Limits for ${resource.name}`} onClose={onClose}>
      <form className="dialog-body" onSubmit={(e) => { e.preventDefault(); void save(build()); }}>
        <table className="limits">
          <thead><tr><th></th><th>Needs attention at</th><th>Urgent at</th></tr></thead>
          <tbody>
            {resource.limitKinds.map((k) => (
              <tr key={k}>
                <th scope="row">{limitWords[k]}</th>
                <td><input type="number" min={1} max={k === "errors" ? 1000000 : 100} required value={draft[k].warning}
                  onChange={(e) => setDraft({ ...draft, [k]: { ...draft[k], warning: e.target.value } })} aria-label={`${limitWords[k]}, needs attention at`} /></td>
                <td><input type="number" min={1} max={k === "errors" ? 1000000 : 100} required={k !== "errors"} placeholder={k === "errors" ? "never" : ""} value={draft[k].urgent}
                  onChange={(e) => setDraft({ ...draft, [k]: { ...draft[k], urgent: e.target.value } })} aria-label={`${limitWords[k]}, urgent at`} /></td>
              </tr>
            ))}
          </tbody>
        </table>
        <footer className="dialog-foot">
          <button type="button" className="quiet" onClick={() => void save(null)}>Use your defaults</button>
          <span className="spacer" />
          <button type="button" onClick={onClose}>Cancel</button>
          <button type="submit" className="primary">Save limits</button>
        </footer>
      </form>
    </Dialog>
  );
}

// ---------- The panel ----------

export function Detail({ resource, busy, fromCache, actions, limits, onLimits, search, onClose }: {
  resource: Resource; busy: boolean; fromCache: boolean; actions: CardActions; limits: LimitSet | null;
  onLimits: (set: LimitSet) => void; search: string; onClose: () => void;
}) {
  const [editingLimits, setEditingLimits] = useState(false);
  const hasOwnLimits = !!limits?.resources[resource.id.toLowerCase()];

  return (
    <aside className="detail" aria-label={`${resource.name} details`}>
      <header className={`detail-head level-${resource.level}`}>
        <div>
          <p className="detail-type">{resource.subtitle}</p>
          <h2>{resource.name}</h2>
          <p className={`detail-status text-${resource.level}`}>
            <Dot level={resource.level} busy={busy} /> {busy ? "Checking…" : levelWord[resource.level]}
            {fromCache && <span className="from-cache">From last time</span>}
          </p>
        </div>
        <button className="icon-button" onClick={onClose} aria-label="Close details">✕</button>
      </header>

      <div className="detail-body">
        {(resource.actions.length > 0 || resource.links.length > 0 || resource.logs) && (
          <div className="detail-actions">
            {resource.actions.map((a) => (
              <button key={a} disabled={busy || fromCache} onClick={() => actions.act(resource, a)}
                title={busy || fromCache ? "Waiting for this check to list it" : undefined}>{actionWords[a]}</button>
            ))}
            {resource.logs && <button onClick={() => actions.openLogs(resource)}>Search logs</button>}
            {resource.links.map((l) => <a key={l.kind} className="button" href={l.url} target="_blank" rel="noreferrer">{linkWords[l.kind]}</a>)}
          </div>
        )}

        {resource.note && <p className="note">{resource.note}</p>}

        {resource.issues.length > 0 && (
          <section>
            <h3>Problems <span className="count">{resource.issues.length}</span></h3>
            <ul className="issues">
              {resource.issues.map((issue, i) => (
                <li key={i} className={`issue level-${issue.level}`}>
                  <strong>{issue.title}</strong>
                  <p>{issue.detail}</p>
                </li>
              ))}
            </ul>
          </section>
        )}

        {resource.notices.length > 0 && (
          <section>
            <h3>Minor notes</h3>
            <ul className="issues">
              {resource.notices.map((note, i) => (
                <li key={i} className="issue notice">
                  <strong>{note.title}</strong>
                  <p>{note.detail}</p>
                </li>
              ))}
            </ul>
          </section>
        )}

        {resource.rings.length > 0 && (
          <section className="detail-rings">{resource.rings.map((ring) => <RingGauge key={ring.label} {...ring} />)}</section>
        )}

        {resource.hourly.length > 0 && <TrafficChart resource={resource} />}

        {resource.stats.length > 0 && (
          <dl className="stats">
            {resource.stats.map((s) => (
              <div key={s.label}><dt>{s.label}</dt><dd className={`text-${s.level === "ok" ? "plain" : s.level}`}>{s.value}</dd></div>
            ))}
          </dl>
        )}

        {resource.expiries.length > 0 && (
          <section>
            <h3>Expiry dates</h3>
            <ul className="expiries">
              {resource.expiries.map((e) => (
                <li key={`${e.what}/${e.name}`}>
                  <Dot level={e.level} />
                  <div><span>{e.name}</span><small>{e.what}{e.state === "replaced" && ", a newer one is in place"}{e.state === "stale" && ", long expired"}</small></div>
                  <span className="expiry-date">{e.date}<small>{e.relative}</small></span>
                </li>
              ))}
            </ul>
            {resource.expirySummary && <p className="hint">{resource.expirySummary}</p>}
          </section>
        )}

        {resource.targets.length > 0 && (
          <section>
            <h3>{resource.kind === "appServicePlan" ? "Apps on this plan" : "Deployment slots"}</h3>
            <ul className="targets">
              {resource.targets.map((t) => <TargetRow key={t.id} target={t} busy={busy || fromCache} act={actions.act} />)}
            </ul>
          </section>
        )}

        {resource.vaultItems && <VaultItems key={resource.id} resource={resource} startFilter={search} />}

        {resource.passed.length > 0 && (
          <section>
            <h3>Checks that passed</h3>
            <ul className="passed">{resource.passed.map((p) => <li key={p}>{p}</li>)}</ul>
          </section>
        )}

        <section>
          <h3>About</h3>
          <dl className="facts">
            {resource.facts.map((f) => <div key={f.label}><dt>{f.label}</dt><dd>{f.value}</dd></div>)}
            {resource.address && <div><dt>Address</dt><dd>{resource.address}</dd></div>}
            {resource.resourceGroup && <div><dt>Azure name</dt><dd>{resource.name}</dd></div>}
          </dl>
        </section>

        {resource.limitKinds.length > 0 && limits && (
          <section className="own-limits">
            <button onClick={() => setEditingLimits(true)}>Change limits…</button>
            <span className="hint">{hasOwnLimits ? "This resource has limits of its own." : "Following your default limits."}</span>
          </section>
        )}
      </div>

      {editingLimits && limits && (
        <LimitsDialog resource={resource} limits={limits} onSaved={onLimits} onClose={() => setEditingLimits(false)} />
      )}
    </aside>
  );
}

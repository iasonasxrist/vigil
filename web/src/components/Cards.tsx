// The cards: one per resource, problems first, grouped by subscription.

import { useEffect, useRef } from "react";
import type { Resource, SiteAction, Subscription } from "../types";
import { Dot, RingGauge, levelRank } from "../ui";

export interface CardActions {
  select: (id: string) => void;
  act: (resource: { id: string; name: string }, action: SiteAction) => void;
  openLogs: (resource: Resource) => void;
}

export const TENANT_WIDE = "tenant";

/** A card's number under a label: a ring's percentage, or a stat such as "68,640", "747 ms" or "97.4%". Null when it has none. */
export function cardNumber(resource: Resource, label: string): number | null {
  const ring = resource.rings.find((r) => r.label === label);
  if (ring) return ring.percent;
  const text = resource.stats.find((s) => s.label === label)?.value ?? "";
  const match = /^([\d,]+(?:\.\d+)?)\s*(%|ms)?$/.exec(text.trim());
  return match ? Number(match[1].replace(/,/g, "")) : null;
}

/** The labels these cards can be sorted by: every number at least one of them carries. */
export function sortChoices(resources: Resource[]): string[] {
  const labels = new Set<string>(["name"]);
  for (const r of resources) {
    for (const label of [...r.rings.map((x) => x.label), ...r.stats.map((x) => x.label)]) {
      if (cardNumber(r, label) !== null) labels.add(label);
    }
  }
  return [...labels];
}

/**
 * Problems first by default; by name; or by one of the cards' numbers, highest first,
 * with cards that don't have that number at the end.
 */
export function sortCards(resources: Resource[], sort = ""): Resource[] {
  const byName = (a: Resource, b: Resource) => a.name.localeCompare(b.name, undefined, { sensitivity: "base" });
  if (sort === "name") return [...resources].sort(byName);
  if (sort === "") return [...resources].sort((a, b) => levelRank[a.level] - levelRank[b.level] || byName(a, b));
  return [...resources].sort((a, b) => (cardNumber(b, sort) ?? -1) - (cardNumber(a, sort) ?? -1) || byName(a, b));
}

function Card({ resource, selected, busy, layout, actions }: {
  resource: Resource; selected: boolean; busy: boolean; layout: "grid" | "list"; actions: CardActions;
}) {
  const ref = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (selected) ref.current?.scrollIntoView({ block: "nearest" });
  }, [selected]);

  const troubled = resource.level === "error" || resource.level === "warning";
  const diagnose = resource.links.find((l) => l.kind === "diagnose");
  const main = resource.actions.includes("start") ? "start" : resource.actions.includes("restart") ? "restart" : null;

  return (
    <div
      ref={ref} role="option" aria-selected={selected} tabIndex={0} data-card={resource.id}
      className={`card card-${layout} level-${resource.level} ${selected ? "selected" : ""}`}
      onClick={() => actions.select(resource.id)}
      onKeyDown={(e) => {
        if ((e.key === "Enter" || e.key === " ") && e.target === e.currentTarget) {
          e.preventDefault();
          actions.select(resource.id);
        }
      }}
    >
      <div className="card-main">
        <div className="card-title">
          <Dot level={resource.level} busy={busy} />
          <span className="card-name">{resource.name}</span>
        </div>
        <div className="card-sub">{resource.subtitle}</div>
        <div className={`card-status text-${resource.level}`}>{resource.statusText}</div>
        {resource.notices.length > 0 && <div className="card-notice">{resource.notices[0].title}</div>}
      </div>

      {(resource.stats.length > 0 || resource.rings.length > 0) && (
        <div className="card-numbers">
          {resource.rings.map((ring) => <RingGauge key={ring.label} {...ring} />)}
          {resource.stats.map((stat) => (
            <div key={stat.label} className="stat">
              <span className={`stat-value text-${stat.level === "ok" ? "plain" : stat.level}`}>{stat.value}</span>
              <span className="stat-label">{stat.label}</span>
            </div>
          ))}
        </div>
      )}

      <div className="card-buttons" onClick={(e) => e.stopPropagation()}>
        {main && (
          <button onClick={() => actions.act(resource, main)} disabled={busy} title={busy ? "Waiting for this check to list it" : undefined}>
            {main === "start" ? "Start" : "Restart"}
          </button>
        )}
        {resource.logs && <button onClick={() => actions.openLogs(resource)}>Logs</button>}
        {troubled && diagnose && <a className="button" href={diagnose.url} target="_blank" rel="noreferrer">Diagnose</a>}
      </div>
    </div>
  );
}

export function CardGroups({ resources, subscriptions, selectedId, pending, layout, sort, showGroups, actions, onOnly }: {
  resources: Resource[]; subscriptions: Subscription[]; selectedId: string | null; pending: Set<string>;
  layout: "grid" | "list"; sort: string; showGroups: boolean; actions: CardActions; onOnly: (subscriptionId: string) => void;
}) {
  const groups = new Map<string, Resource[]>();
  for (const r of resources) {
    const key = showGroups ? r.subscriptionId || TENANT_WIDE : "all";
    groups.set(key, [...(groups.get(key) ?? []), r]);
  }
  const nameOf = (id: string) => (id === TENANT_WIDE ? "Across the whole account" : subscriptions.find((s) => s.id === id)?.name ?? id);
  const ordered = [...groups.entries()].sort(([a], [b]) =>
    a === TENANT_WIDE ? 1 : b === TENANT_WIDE ? -1 : nameOf(a).localeCompare(nameOf(b)));

  // The arrow keys move between cards, selecting each as they go.
  const onKeyDown = (e: React.KeyboardEvent) => {
    const keys = ["ArrowRight", "ArrowLeft", "ArrowDown", "ArrowUp", "Home", "End"];
    if (!keys.includes(e.key)) return;
    const cards = [...document.querySelectorAll<HTMLElement>("[data-card]")];
    const at = cards.findIndex((c) => c.dataset.card === selectedId);
    let to = at;
    if (e.key === "Home") to = 0;
    else if (e.key === "End") to = cards.length - 1;
    else if (e.key === "ArrowRight") to = at + 1;
    else if (e.key === "ArrowLeft") to = at - 1;
    else if (at >= 0) {
      // Up and Down go to the card above or below: the nearest one on the next row.
      const here = cards[at].getBoundingClientRect();
      const down = e.key === "ArrowDown";
      const row = cards
        .map((c, i) => ({ i, box: c.getBoundingClientRect() }))
        .filter(({ box }) => (down ? box.top > here.top + 4 : box.top < here.top - 4));
      const nearestTop = down ? Math.min(...row.map((r) => r.box.top)) : Math.max(...row.map((r) => r.box.top));
      const sameRow = row.filter((r) => Math.abs(r.box.top - nearestTop) < 4);
      sameRow.sort((a, b) => Math.abs(a.box.left - here.left) - Math.abs(b.box.left - here.left));
      to = sameRow[0]?.i ?? at;
    } else to = 0;
    const target = cards[Math.max(0, Math.min(cards.length - 1, to))];
    if (target?.dataset.card) {
      e.preventDefault();
      actions.select(target.dataset.card);
      target.focus();
    }
  };

  return (
    <div role="listbox" aria-label="Resources" onKeyDown={onKeyDown}>
      {ordered.map(([key, list]) => {
        const problems = list.filter((r) => r.level === "error" || r.level === "warning").length;
        return (
          <section key={key} className="group">
            {showGroups && (
              <header className="group-head">
                <h2>{nameOf(key)}</h2>
                <span className="group-count">
                  {list.length} {list.length === 1 ? "resource" : "resources"}
                  {problems > 0 && <>, <b className="text-warning">{problems} with problems</b></>}
                </span>
                {key !== TENANT_WIDE && ordered.length > 1 && <button className="quiet" onClick={() => onOnly(key)}>Show only this</button>}
              </header>
            )}
            <div className={layout === "grid" ? "cards-grid" : "cards-list"}>
              {sortCards(list, sort).map((r) => (
                <Card
                  key={r.id} resource={r} layout={layout} actions={actions} busy={pending.has(r.id.toLowerCase())}
                  selected={r.id === selectedId}
                />
              ))}
            </div>
          </section>
        );
      })}
    </div>
  );
}

// Watch List: what Vigil checks in this account, beyond (or instead of) the types it knows.

import { useEffect, useState } from "react";
import { api, ApiError } from "../api";
import type { Found, Subscription, Watch, WatchRule } from "../types";
import { useToast } from "../ui";

const same = (a: WatchRule, b: WatchRule) =>
  a.kind === b.kind && (a.kind === "group"
    ? a.subscriptionId === b.subscriptionId && a.resourceGroup?.toLowerCase() === b.resourceGroup?.toLowerCase()
    : a.kind === "type"
      ? (a.subscriptionId ?? null) === (b.subscriptionId ?? null) && a.resourceType === b.resourceType
      : a.id?.toLowerCase() === b.id?.toLowerCase());

export function WatchList({ tenantId, subscriptions, typeNames }: { tenantId: string; subscriptions: Subscription[]; typeNames: Record<string, string> }) {
  const toast = useToast();
  const [watch, setWatch] = useState<Watch | null>(null);
  const [text, setText] = useState("");
  const [found, setFound] = useState<Found | null>(null);
  const [searching, setSearching] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);

  useEffect(() => {
    setWatch(null);
    api.watch(tenantId).then(setWatch).catch((e: ApiError) => setProblem(e.message));
  }, [tenantId]);

  // Search as you type, once you pause.
  useEffect(() => {
    const q = text.trim();
    if (q.length < 2) {
      setFound(null);
      setProblem(null);
      return;
    }
    const timer = setTimeout(async () => {
      setSearching(true);
      try {
        setFound(await api.findResources(tenantId, q));
        setProblem(null);
      } catch (e) {
        setFound(null);
        setProblem((e as ApiError).message);
      } finally {
        setSearching(false);
      }
    }, 350);
    return () => clearTimeout(timer);
  }, [text, tenantId]);

  const subName = (id?: string | null) => subscriptions.find((s) => s.id === id)?.name ?? "every subscription";
  const typeName = (t?: string | null) => (t ? typeNames[t] ?? t.split("/").pop() ?? t : "");

  const save = async (next: Watch, undo?: { text: string; previous: Watch }) => {
    try {
      const saved = await api.setWatch(tenantId, next);
      setWatch(saved);
      if (undo) toast({ text: undo.text, action: { label: "Undo", run: () => void save(undo.previous) } });
    } catch (e) {
      toast({ tone: "error", text: (e as ApiError).message });
    }
  };

  if (!watch) return <div className="page"><h1>Watch List</h1><p className="empty-state">{problem ?? "Reading your list…"}</p></div>;

  const has = (rule: WatchRule) => watch.rules.some((r) => same(r, rule));
  const add = (rule: WatchRule) => void save({ ...watch, rules: [...watch.rules, rule] });
  const AddButton = ({ rule }: { rule: WatchRule }) =>
    has(rule) ? <span className="hint">On your list</span> : <button className="small" onClick={() => add(rule)}>Add</button>;

  const describe = (r: WatchRule) =>
    r.kind === "group" ? { title: r.resourceGroup, sub: `Everything in this resource group, ${subName(r.subscriptionId)}` }
    : r.kind === "type" ? { title: `Every ${typeName(r.resourceType)}`, sub: `${r.resourceType}, ${subName(r.subscriptionId)}` }
    : { title: r.name || r.id?.split("/").pop(), sub: `One ${typeName(r.resourceType) || "resource"}, ${r.id?.split("/")[4] ?? ""}` };

  const nothing = found && found.groups.length + found.types.length + found.resources.length === 0;

  return (
    <div className="page">
      <header className="page-head"><h1>Watch List</h1></header>

      <fieldset className="watch-mode">
        <legend className="sr-only">What to check</legend>
        <label>
          <input type="radio" name="mode" checked={!watch.only} onChange={() => void save({ ...watch, only: false })} />
          <span><b>Everything, plus this list</b><small>Every App Service, Function App, plan, SQL managed instance, Logic App, Data Factory, Key Vault, storage account, database, Redis cache and Service Bus namespace you can see, and whatever the list adds.</small></span>
        </label>
        <label>
          <input type="radio" name="mode" checked={watch.only} onChange={() => void save({ ...watch, only: true })} />
          <span><b>Only this list</b><small>Just what’s on the list. App registrations you own are always checked.</small></span>
        </label>
      </fieldset>

      <label className="watch-search">Find something to add
        <input type="search" value={text} onChange={(e) => setText(e.target.value)} placeholder="Part of a resource group, a type or a name: rg-data, storage, redis" />
      </label>
      {problem && <p className="problem">{problem}</p>}
      {searching && !found && <p className="hint">Searching every subscription in this account…</p>}
      {nothing && <p className="empty-state">Nothing you can see matches “{text.trim()}”.</p>}

      {found && !nothing && (
        <div className="found">
          {found.groups.length > 0 && (
            <section>
              <h3>Resource groups</h3>
              <ul>{found.groups.map((g) => (
                <li key={`${g.subscriptionId}/${g.name}`}>
                  <div><span>{g.name}</span><small>{g.subscriptionName}</small></div>
                  <AddButton rule={{ kind: "group", subscriptionId: g.subscriptionId, resourceGroup: g.name }} />
                </li>
              ))}</ul>
            </section>
          )}
          {found.types.length > 0 && (
            <section>
              <h3>Types</h3>
              <ul>{found.types.map((t) => (
                <li key={`${t.subscriptionId}/${t.resourceType}`}>
                  <div><span>{t.label}</span><small>{t.count} in {t.subscriptionName}{t.supported ? "" : ", Resource Health only"}</small></div>
                  <AddButton rule={{ kind: "type", subscriptionId: t.subscriptionId, resourceType: t.resourceType }} />
                </li>
              ))}</ul>
            </section>
          )}
          {found.resources.length > 0 && (
            <section>
              <h3>Single resources</h3>
              <ul>{found.resources.map((r) => (
                <li key={r.id}>
                  <div><span>{r.name}</span><small>{r.typeLabel}, {r.resourceGroup}, {r.subscriptionName}</small></div>
                  <AddButton rule={{ kind: "resource", id: r.id, name: r.name, resourceType: r.resourceType }} />
                </li>
              ))}</ul>
            </section>
          )}
        </div>
      )}

      <section className="watch-rules">
        <h3>On your list <span className="count">{watch.rules.length}</span></h3>
        {watch.rules.length === 0 && (
          <p className="empty-state">
            {watch.only ? "The list is empty, so only your app registrations are checked. Add something above." : "Nothing yet. Search above to watch storage accounts, databases or anything else."}
          </p>
        )}
        <ul>
          {watch.rules.map((rule, i) => {
            const { title, sub } = describe(rule);
            return (
              <li key={i}>
                <div><span>{title}</span><small>{sub}</small></div>
                <button className="small" onClick={() => void save(
                  { ...watch, rules: watch.rules.filter((_, n) => n !== i) },
                  { text: `Removed ${title} from your watch list.`, previous: watch })}>Remove</button>
              </li>
            );
          })}
        </ul>
        <p className="hint">A change is checked straight away. Types Vigil has no checks of its own for get a card with Azure Resource Health.</p>
      </section>
    </div>
  );
}

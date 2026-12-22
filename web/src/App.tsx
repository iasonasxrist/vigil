import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { api, ApiError } from "./api";
import { CardGroups, TENANT_WIDE, sortCards, sortChoices, type CardActions } from "./components/Cards";
import { Detail } from "./components/Detail";
import { LogSearch, type LogSeed } from "./components/LogSearch";
import { Settings, type AlertMode, type Theme } from "./components/Settings";
import { WatchList } from "./components/WatchList";
import type { AlertEvent, Info, Level, LimitSet, Resource, ResourceKind, SiteAction, Tenant, TenantView } from "./types";
import { Confirm, Dialog, Dot, fuzzy, levelWord, timeAgo, useStored, useToast } from "./ui";

type View = "all" | "attention" | "logs" | "watch" | ResourceKind;

const kindViews: [ResourceKind, string][] = [
  ["appService", "App Services"], ["functionApp", "Function Apps"], ["appServicePlan", "App Service Plans"],
  ["sqlManagedInstance", "SQL Managed Instances"], ["logicApp", "Logic Apps"], ["dataFactory", "Data Factories"],
  ["keyVault", "Key Vaults"], ["storageAccount", "Storage Accounts"], ["database", "Databases"], ["redisCache", "Redis Caches"], ["serviceBus", "Service Bus"], ["appRegistration", "App Registrations"], ["certificate", "Certificates"], ["other", "Other Resources"],
];

const troubled = (r: Resource) => r.level === "error" || r.level === "warning";

function matches(r: Resource, text: string, subscriptionName: string): boolean {
  const t = text.trim().toLowerCase();
  if (!t) return true;
  const fields = [r.name, r.subtitle, r.resourceGroup, r.typeLabel, r.statusText, subscriptionName];
  if (fields.some((f) => f.toLowerCase().includes(t))) return true;
  // Key Vault items are found by name, type, content type or tag.
  return (r.vaultItems ?? []).some((i) => [i.name, i.kind, i.contentType ?? "", ...i.tags].some((v) => v.toLowerCase().includes(t)));
}

/** The strip above the cards: every resource shown, as one bar split by how it's doing. */
function WatchStrip({ resources, only, setOnly }: { resources: Resource[]; only: Level | null; setOnly: (l: Level | null) => void }) {
  const order: Level[] = ["error", "warning", "ok", "unknown"];
  const counts = order.map((level) => [level, resources.filter((r) => r.level === level).length] as const).filter(([, n]) => n > 0);
  if (resources.length === 0) return null;
  return (
    <div className="strip" role="group" aria-label="Resources by status">
      {counts.map(([level, n]) => (
        <button
          key={level} className={`strip-part bg-${level}`} style={{ flexGrow: n }} aria-pressed={only === level}
          onClick={() => setOnly(only === level ? null : level)} title={only === level ? "Show everything" : `Show only these ${n}`}
        >
          <b>{n}</b> {levelWord[level].toLowerCase()}
        </button>
      ))}
    </div>
  );
}

/** Kinds of problem to filter the cards by. Each covers one or more issue kinds. */
const problemFilters: { id: string; label: string; kinds: string[] }[] = [
  { id: "cpu", label: "CPU", kinds: ["cpu"] },
  { id: "memory", label: "Memory", kinds: ["memory"] },
  { id: "errors", label: "Errors", kinds: ["errorSpike", "lowAvailability", "throttled"] },
  { id: "storage", label: "Storage", kinds: ["storage"] },
  { id: "down", label: "Down or degraded", kinds: ["down", "degraded", "stopped"] },
  { id: "expiry", label: "Expiring", kinds: ["certExpiring", "secretExpiring"] },
  { id: "settings", label: "Settings", kinds: ["httpsOff", "ftpOn", "oldTls", "remoteDebugging", "emptyPlan"] },
];

const hasProblem = (r: Resource, filterId: string) => {
  const kinds = problemFilters.find((f) => f.id === filterId)?.kinds ?? [];
  return r.issues.some((i) => kinds.includes(i.kind));
};

/** Chips under the strip: show only the cards with a CPU, memory or server-error problem, and so on. */
function ProblemFilter({ resources, chosen, setChosen }: { resources: Resource[]; chosen: string[]; setChosen: (ids: string[]) => void }) {
  const counted = problemFilters.map((f) => ({ ...f, n: resources.filter((r) => hasProblem(r, f.id)).length }));
  // CPU, memory and server errors are always offered; the rest only when something has them.
  const offered = counted.filter((f) => f.n > 0 || chosen.includes(f.id) || ["cpu", "memory", "errors"].includes(f.id));
  if (resources.length === 0) return null;
  return (
    <div className="chips" role="group" aria-label="Show only cards with these problems">
      <span className="chips-label">Problem with</span>
      {offered.map((f) => (
        <button
          key={f.id} className="chip-button" aria-pressed={chosen.includes(f.id)} disabled={f.n === 0 && !chosen.includes(f.id)}
          onClick={() => setChosen(chosen.includes(f.id) ? chosen.filter((id) => id !== f.id) : [...chosen, f.id])}
        >
          {f.label} <span className="count">{f.n}</span>
        </button>
      ))}
      {chosen.length > 0 && <button className="quiet" onClick={() => setChosen([])}>Show everything</button>}
    </div>
  );
}

interface PaletteEntry { label: string; hint: string; run: () => void; level?: Level }

function Palette({ entries, onClose }: { entries: PaletteEntry[]; onClose: () => void }) {
  const [text, setText] = useState("");
  const [at, setAt] = useState(0);
  const found = useMemo(() => {
    const scored = entries
      .map((entry) => ({ entry, score: fuzzy(text, entry.label) ?? fuzzy(text, entry.hint) }))
      .filter((x): x is { entry: PaletteEntry; score: number } => x.score !== null);
    if (text) scored.sort((a, b) => a.score - b.score);
    return scored.slice(0, 12).map((x) => x.entry);
  }, [entries, text]);
  const run = (entry?: PaletteEntry) => {
    if (!entry) return;
    onClose();
    entry.run();
  };
  return (
    <Dialog title="Go to anything" onClose={onClose}>
      <div className="palette">
        <input
          autoFocus type="search" value={text} placeholder="A resource, a view or a command" aria-label="Go to"
          onChange={(e) => { setText(e.target.value); setAt(0); }}
          onKeyDown={(e) => {
            if (e.key === "ArrowDown") { e.preventDefault(); setAt(Math.min(found.length - 1, at + 1)); }
            else if (e.key === "ArrowUp") { e.preventDefault(); setAt(Math.max(0, at - 1)); }
            else if (e.key === "Enter") { e.preventDefault(); run(found[at]); }
          }}
        />
        <ul role="listbox">
          {found.map((entry, i) => (
            <li key={`${entry.label}/${entry.hint}`} role="option" aria-selected={i === at} onMouseEnter={() => setAt(i)} onClick={() => run(entry)}>
              {entry.level ? <Dot level={entry.level} /> : <span className="palette-mark">›</span>}
              <span>{entry.label}</span>
              <small>{entry.hint}</small>
            </li>
          ))}
          {found.length === 0 && <li className="empty">Nothing matches “{text}”.</li>}
        </ul>
      </div>
    </Dialog>
  );
}

function SignInHelp({ kind, message, retry }: { kind: string; message: string; retry: () => void }) {
  return (
    <div className="page sign-in">
      <h1>{kind === "azureCliMissing" ? "Vigil needs the Azure CLI" : kind === "notSignedIn" ? "Sign in with the Azure CLI" : "Vigil couldn’t reach Azure"}</h1>
      <p>{message}</p>
      {kind === "azureCliMissing" && <p>Install it from Microsoft’s “Install the Azure CLI” page, then in a terminal:</p>}
      {(kind === "azureCliMissing" || kind === "notSignedIn") && <pre>az login</pre>}
      <p className="hint">Vigil has no sign-in of its own. It asks the Azure CLI for a short-lived token, so you see exactly what your own account can read.</p>
      <button className="primary" onClick={retry}>Try again</button>
    </div>
  );
}

export default function App() {
  const toast = useToast();
  const [info, setInfo] = useState<Info | null>(null);
  const [tenants, setTenants] = useState<Tenant[] | null>(null);
  const [tenantError, setTenantError] = useState<ApiError | null>(null);
  const [tenantId, setTenantId] = useStored<string | null>("vigil.tenant", null);
  const [state, setState] = useState<TenantView | null>(null);
  const [limits, setLimits] = useState<LimitSet | null>(null);

  const [view, setView] = useState<View>("all");
  const [search, setSearch] = useState("");
  const [onlyLevel, setOnlyLevel] = useState<Level | null>(null);
  const [problems, setProblems] = useState<string[]>([]);
  const [sortBy, setSortBy] = useState("");
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [subscriptionChoice, setSubscriptionChoice] = useStored<Record<string, string>>("vigil.subscription", {});
  const [layout, setLayout] = useStored<"grid" | "list">("vigil.layout", "grid");
  const [theme, setTheme] = useStored<Theme>("vigil.theme", "system");
  const [alertMode, setAlertMode] = useStored<AlertMode>("vigil.alerts", "new");
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [paletteOpen, setPaletteOpen] = useState(false);
  const [confirming, setConfirming] = useState<{ resource: { id: string; name: string }; action: SiteAction } | null>(null);
  const [acting, setActing] = useState<Record<string, string>>({});
  const [logSeed, setLogSeed] = useState<LogSeed | null>(null);
  const [, setTick] = useState(0);
  const searchBox = useRef<HTMLInputElement>(null);

  const tenant = tenants?.find((t) => t.id === tenantId) ?? null;
  const subscriptionId = (tenantId && subscriptionChoice[tenantId]) || "";

  // ---------- Loading ----------

  const loadTenants = useCallback(async () => {
    setTenantError(null);
    try {
      const list = await api.tenants();
      setTenants(list);
      setTenantId((list.find((t) => t.id === tenantIdRef.current) ?? list.find((t) => t.isDefault) ?? list[0])?.id ?? null);
    } catch (e) {
      setTenantError(e as ApiError);
    }
  }, [setTenantId]);

  const tenantIdRef = useRef(tenantId);
  tenantIdRef.current = tenantId;

  useEffect(() => {
    api.info().then(setInfo).catch(() => {});
    api.limits().then(setLimits).catch(() => {});
    void loadTenants();
  }, [loadTenants]);

  const refresh = useCallback(async () => {
    const id = tenantIdRef.current;
    if (!id) return;
    try {
      const next = await api.view(id);
      if (tenantIdRef.current === id) setState(next);
    } catch (e) {
      if (tenantIdRef.current === id) setState((s) => ({ snapshot: s?.snapshot ?? null, checking: false, pending: [], fromCache: s?.fromCache ?? false, error: e as ApiError, nextCheckAt: null }));
    }
  }, []);

  useEffect(() => {
    setState(null);
    setSelectedId(null);
    setOnlyLevel(null);
    setProblems([]);
    if (tenant) void refresh();
  }, [tenant?.id, refresh]); // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => {
    document.documentElement.dataset.theme = theme;
  }, [theme]);

  // "2 min ago" keeps counting.
  useEffect(() => {
    const timer = setInterval(() => setTick((n) => n + 1), 30_000);
    return () => clearInterval(timer);
  }, []);

  // ---------- Alerts ----------

  const openResource = useCallback((id: string) => {
    // Clear whatever would hide it.
    setView("all");
    setSearch("");
    setOnlyLevel(null);
    setProblems([]);
    setSubscriptionChoice({ ...subscriptionRef.current, [tenantIdRef.current ?? ""]: "" });
    setSelectedId(id);
  }, [setSubscriptionChoice]);
  const subscriptionRef = useRef(subscriptionChoice);
  subscriptionRef.current = subscriptionChoice;

  const showAlert = useCallback((alert: Pick<AlertEvent, "title" | "body" | "resourceId">) => {
    const open = alert.resourceId ? () => openResource(alert.resourceId!) : () => { setView("attention"); setOnlyLevel(null); };
    toast({ title: alert.title, text: alert.body.split("\n")[0], action: { label: "Show", run: open } });
    if (typeof Notification !== "undefined" && Notification.permission === "granted") {
      try {
        const note = new Notification(alert.title, { body: alert.body, tag: alert.resourceId ?? alert.title });
        note.onclick = () => {
          window.focus();
          open();
          note.close();
        };
      } catch {
        // The message at the bottom of the page is already showing.
      }
    }
  }, [openResource, toast]);

  const alertModeRef = useRef(alertMode);
  alertModeRef.current = alertMode;

  useEffect(() => {
    const events = new EventSource("/api/events");
    let timer: ReturnType<typeof setTimeout> | null = null;
    events.addEventListener("changed", (e) => {
      if (JSON.parse((e as MessageEvent).data).tenantId?.toLowerCase() !== tenantIdRef.current?.toLowerCase()) return;
      // A check sends a burst of these as each card's reads finish; one refresh covers them.
      if (!timer) timer = setTimeout(() => { timer = null; void refresh(); }, 200);
    });
    events.addEventListener("alert", (e) => {
      const alert = JSON.parse((e as MessageEvent).data) as AlertEvent;
      const mode = alertModeRef.current;
      if (alert.tenantId.toLowerCase() !== tenantIdRef.current?.toLowerCase() || mode === "off" || (mode === "down" && !alert.down)) return;
      showAlert(alert);
    });
    // After the server restarts, pick up where it is now.
    events.onopen = () => void refresh();
    return () => events.close();
  }, [refresh, showAlert]);

  // ---------- What's shown ----------

  const snapshot = state?.snapshot ?? null;
  const pending = useMemo(() => new Set((state?.pending ?? []).map((id) => id.toLowerCase())), [state?.pending]);
  const subscriptions = tenant?.subscriptions ?? [];
  const subName = useCallback((id: string) => subscriptions.find((s) => s.id === id)?.name ?? "", [subscriptions]);

  const inScope = useMemo(
    () => (snapshot?.resources ?? []).filter((r) => !subscriptionId || r.subscriptionId === subscriptionId),
    [snapshot, subscriptionId]);
  const searched = useMemo(() => inScope.filter((r) => matches(r, search, subName(r.subscriptionId))), [inScope, search, subName]);
  const inView = useMemo(() => searched.filter((r) => view === "all" || (view === "attention" ? troubled(r) : r.kind === view)), [searched, view]);
  const withProblem = useMemo(() => inView.filter((r) => problems.length === 0 || problems.some((id) => hasProblem(r, id))), [inView, problems]);
  const shown = useMemo(() => withProblem.filter((r) => !onlyLevel || r.level === onlyLevel), [withProblem, onlyLevel]);
  // The numbers these cards carry (requests, CPU, table requests…): any of them can order the cards.
  const sorts = useMemo(() => sortChoices(shown), [shown]);
  const sort = sorts.includes(sortBy) ? sortBy : "";
  const selected = snapshot?.resources.find((r) => r.id === selectedId) ?? null;
  const cardsView = view !== "logs" && view !== "watch";
  const attention = inScope.filter(troubled).length;

  useEffect(() => {
    document.title = attention > 0 ? `(${attention}) Vigil` : "Vigil";
  }, [attention]);

  // ---------- Actions ----------

  const checkAll = useCallback(async () => {
    if (!tenantId) return;
    try {
      await api.check(tenantId);
    } catch (e) {
      toast({ tone: "error", text: (e as ApiError).message });
    }
  }, [tenantId, toast]);

  const runAction = async (resource: { id: string; name: string }, action: SiteAction) => {
    if (!tenantId) return;
    const doing = { restart: "Restarting…", stop: "Stopping…", start: "Starting…" }[action];
    setActing((a) => ({ ...a, [resource.id]: doing }));
    try {
      await api.act(tenantId, resource.id, action);
      toast({ text: `Azure accepted the ${action} for ${resource.name}. Vigil checks again in a moment.` });
    } catch (e) {
      toast({ tone: "error", title: `${resource.name} wasn’t changed`, text: (e as ApiError).message });
    } finally {
      setTimeout(() => setActing((a) => Object.fromEntries(Object.entries(a).filter(([id]) => id !== resource.id))), 4000);
    }
  };

  const cardActions: CardActions = {
    select: setSelectedId,
    // Restart and Stop ask first; Start only brings something back.
    act: (resource, action) => (action === "start" ? void runAction(resource, action) : setConfirming({ resource, action })),
    openLogs: (resource) => {
      if (!resource.logs) return;
      setLogSeed({ ...resource.logs, nonce: Date.now() });
      setView("logs");
    },
  };

  // ---------- Keyboard ----------

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      const typing = e.target instanceof HTMLElement && (e.target.matches("input, textarea, select") || e.target.isContentEditable);
      const mod = e.ctrlKey || e.metaKey;
      if (mod && e.key.toLowerCase() === "k") {
        e.preventDefault();
        setPaletteOpen(true);
      } else if (mod && e.key === ",") {
        e.preventDefault();
        setSettingsOpen(true);
      } else if (e.key === "/" && !typing && !document.querySelector("dialog[open]")) {
        e.preventDefault();
        if (!cardsView) setView("all");
        setTimeout(() => searchBox.current?.focus());
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [cardsView]);

  const paletteEntries = useMemo<PaletteEntry[]>(() => {
    const go = (v: View) => () => { setView(v); setOnlyLevel(null); };
    return [
      { label: "Needs Attention", hint: "View", run: go("attention") },
      { label: "All Resources", hint: "View", run: go("all") },
      { label: "Log Search", hint: "Tool", run: go("logs") },
      { label: "Watch List", hint: "Tool", run: go("watch") },
      { label: "Check All", hint: "Command", run: () => void checkAll() },
      { label: "Settings", hint: "Command", run: () => setSettingsOpen(true) },
      ...(["system", "light", "dark"] as Theme[]).map((t) => ({ label: `${t[0].toUpperCase()}${t.slice(1)} appearance`, hint: "Command", run: () => setTheme(t) })),
      ...kindViews.filter(([kind]) => inScope.some((r) => r.kind === kind)).map(([kind, label]) => ({ label, hint: "View", run: go(kind) })),
      ...(tenants ?? []).filter((t) => t.id !== tenantId).map((t) => ({ label: t.name, hint: "Account", run: () => setTenantId(t.id) })),
      ...sortCards(inScope).map((r) => ({
        label: r.name, hint: [r.typeLabel, r.resourceGroup].filter(Boolean).join(", "), level: r.level, run: () => openResource(r.id),
      })),
    ];
  }, [inScope, tenants, tenantId, checkAll, openResource, setTheme, setTenantId]);

  // ---------- Page ----------

  if (tenantError) return <SignInHelp kind={tenantError.kind} message={tenantError.message} retry={() => void loadTenants()} />;
  if (!tenants || !tenant) return <div className="page loading"><span className="spinner" /> Asking the Azure CLI which accounts you’re signed in to…</div>;

  const count = (v: View) => searched.filter((r) => v === "all" || (v === "attention" ? troubled(r) : r.kind === v)).length;
  const NavButton = ({ id, label, n, warn }: { id: View; label: string; n?: number; warn?: boolean }) => (
    <button className="nav-item" aria-current={view === id ? "page" : undefined} onClick={() => { setView(id); setOnlyLevel(null); }} title={label}>
      <span>{label}</span>
      {n !== undefined && <span className={`nav-count ${warn && n > 0 ? "nav-count-warn" : ""}`}>{n}</span>}
    </button>
  );
  const perSubscription = (id: string) => {
    const list = (snapshot?.resources ?? []).filter((r) => r.subscriptionId === id);
    const bad = list.filter(troubled).length;
    return `${list.length} resources${bad ? `, ${bad} with problems` : ""}`;
  };
  const error = state?.error;

  return (
    <div className={`app ${selected && cardsView ? "with-detail" : ""}`}>
      <nav className="sidebar" aria-label="Views">
        <div className="brand"><img src="/favicon.svg" alt="" width="22" height="22" /> Vigil{info?.demo && <span className="demo-badge">demo data</span>}</div>
        <NavButton id="attention" label="Needs Attention" n={count("attention")} warn />
        <NavButton id="all" label="All Resources" n={count("all")} />
        <div className="nav-heading">By type</div>
        {kindViews.filter(([kind]) => inScope.some((r) => r.kind === kind)).map(([kind, label]) => <NavButton key={kind} id={kind} label={label} n={count(kind)} />)}
        <div className="nav-heading">Tools</div>
        <NavButton id="logs" label="Log Search" />
        <NavButton id="watch" label="Watch List" />
        <div className="sidebar-foot">
          <span title={tenant.account ?? undefined}>{tenant.account ?? "Signed in with az"}</span>
          <small>Your own Azure access</small>
        </div>
      </nav>

      <div className="main">
        <header className="toolbar">
          <select value={tenant.id} onChange={(e) => setTenantId(e.target.value)} aria-label="Azure account" disabled={tenants.length < 2}>
            {tenants.map((t) => <option key={t.id} value={t.id}>{t.name}</option>)}
          </select>
          {subscriptions.length > 1 && (
            <select value={subscriptionId} onChange={(e) => setSubscriptionChoice({ ...subscriptionChoice, [tenant.id]: e.target.value })} aria-label="Subscription">
              <option value="">All subscriptions</option>
              {subscriptions.map((s) => <option key={s.id} value={s.id}>{s.name} ({perSubscription(s.id)})</option>)}
            </select>
          )}
          {cardsView && (
            <div className="search">
              <input ref={searchBox} type="search" value={search} placeholder="Search cards and Key Vault items" aria-label="Search"
                onChange={(e) => setSearch(e.target.value)} onKeyDown={(e) => e.key === "Escape" && setSearch("")} />
              <button className="kbd-hint" onClick={() => setPaletteOpen(true)} title="Go to anything"><kbd>Ctrl</kbd><kbd>K</kbd></button>
            </div>
          )}
          <span className="spacer" />
          <span className="checked" aria-live="polite">
            {state?.checking ? <><span className="spinner" /> Checking…</>
              : snapshot ? <>Checked {timeAgo(snapshot.checkedAt)}</> : null}
          </span>
          <button onClick={() => void checkAll()} disabled={state?.checking}>Check All</button>
          {cardsView && (
            <div className="segmented" role="radiogroup" aria-label="Card layout">
              <button role="radio" aria-checked={layout === "grid"} onClick={() => setLayout("grid")}>Grid</button>
              <button role="radio" aria-checked={layout === "list"} onClick={() => setLayout("list")}>List</button>
            </div>
          )}
          <button onClick={() => setSettingsOpen(true)} aria-label="Settings" title="Settings (Ctrl+,)">Settings</button>
        </header>

        {state?.checking && <div className="progress" aria-hidden="true" />}

        <main className="content">
          {error && (
            <div className="banner" role="alert">
              <div><strong>The last check didn’t finish.</strong> {error.message}{snapshot && " The cards below are from the check before."}</div>
              <button onClick={() => void checkAll()}>Check All</button>
            </div>
          )}

          {view === "logs" && <LogSearch tenantId={tenant.id} sources={snapshot?.logSources ?? []} seed={logSeed} ready={!!snapshot && !state?.fromCache && !(state?.checking && (snapshot.logSources.length === 0))} />}
          {view === "watch" && <WatchList tenantId={tenant.id} subscriptions={subscriptions} typeNames={info?.typeNames ?? {}} />}

          {cardsView && (
            <>
              <WatchStrip resources={withProblem} only={onlyLevel} setOnly={setOnlyLevel} />
              <div className="filter-row">
                <ProblemFilter resources={inView} chosen={problems} setChosen={setProblems} />
                {shown.length > 1 && (
                  <label className="sort">Sort by
                    <select value={sort} onChange={(e) => setSortBy(e.target.value)}>
                      <option value="">Problems first</option>
                      <option value="name">Name</option>
                      {sorts.filter((s) => s !== "name").map((s) => <option key={s} value={s}>{s}, highest first</option>)}
                    </select>
                  </label>
                )}
              </div>
              {!snapshot && !error && <p className="empty-state"><span className="spinner" /> Listing what your account can see…</p>}
              {snapshot && shown.length === 0 && (
                <p className="empty-state">
                  {problems.length > 0 || onlyLevel ? "No card here has that problem."
                    : search ? `Nothing matches “${search}”.`
                    : view === "attention" ? "Nothing needs attention. Every check passed."
                    : "Nothing to show here. The Watch List can add other kinds of resources."}
                </p>
              )}
              <CardGroups
                resources={shown} subscriptions={subscriptions} selectedId={selectedId} pending={pending} layout={layout} sort={sort}
                // Sorted by a number, the cards are one list, so the busiest is first whatever its subscription.
                showGroups={(sort === "" || sort === "name") && !subscriptionId && (subscriptions.length > 1 || shown.some((r) => !r.subscriptionId))} actions={cardActions}
                onOnly={(id) => setSubscriptionChoice({ ...subscriptionChoice, [tenant.id]: id === TENANT_WIDE ? "" : id })}
              />
              {snapshot && snapshot.notes.length > 0 && !state?.checking && (
                <ul className="notes">{snapshot.notes.map((n) => <li key={n}>{n}</li>)}</ul>
              )}
            </>
          )}
        </main>
      </div>

      {selected && cardsView && (
        <Detail
          resource={{ ...selected, statusText: acting[selected.id] ?? selected.statusText }}
          busy={pending.has(selected.id.toLowerCase()) || !!acting[selected.id]} fromCache={!!state?.fromCache}
          actions={cardActions} limits={limits} onLimits={setLimits} search={search} onClose={() => setSelectedId(null)}
        />
      )}

      {confirming && (
        <Confirm
          title={`${confirming.action === "stop" ? "Stop" : "Restart"} ${confirming.resource.name}?`}
          body={confirming.action === "stop"
            ? "It stops serving until someone starts it again."
            : "It’s unavailable for a moment while it restarts, and anything in progress is cut off."}
          action={confirming.action === "stop" ? "Stop" : "Restart"} danger={confirming.action === "stop"}
          onConfirm={() => void runAction(confirming.resource, confirming.action)} onClose={() => setConfirming(null)}
        />
      )}
      {settingsOpen && (
        <Settings
          info={info} theme={theme} setTheme={setTheme} layout={layout} setLayout={setLayout} alertMode={alertMode} setAlertMode={setAlertMode}
          limits={limits} onLimits={setLimits} onClose={() => setSettingsOpen(false)}
          testAlert={() => showAlert({ title: "payment-api: Down", body: "This is a test alert. Real ones name the resource and the problem.\nApp Service", resourceId: null })}
        />
      )}
      {paletteOpen && <Palette entries={paletteEntries} onClose={() => setPaletteOpen(false)} />}
    </div>
  );
}

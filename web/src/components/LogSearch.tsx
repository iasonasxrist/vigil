// Log Search: Application Insights with filters or your own KQL, and "find a request by ID".
// Nothing found here is saved anywhere; it stays on this page.

import { useEffect, useRef, useState } from "react";
import { api, ApiError } from "../api";
import type { FlowResult, KqlResult, LogQuery, LogResult, LogRow, LogSource } from "../types";
import { Dialog, Dot, clock, copyText, useToast } from "../ui";
import { FlowView } from "./FlowView";

export interface LogSeed { sourceId: string; role: string; nonce: number }

const kinds = [["request", "Requests"], ["exception", "Exceptions"], ["trace", "Traces"], ["dependency", "Dependencies"]] as const;

function useRun<T>() {
  const [state, setState] = useState<{ busy: boolean; result: T | null; error: string | null }>({ busy: false, result: null, error: null });
  const run = async (work: () => Promise<T>) => {
    setState((s) => ({ ...s, busy: true, error: null }));
    try {
      setState({ busy: false, result: await work(), error: null });
    } catch (e) {
      setState({ busy: false, result: null, error: e instanceof ApiError ? e.message : "Something went wrong." });
    }
  };
  return { ...state, run, clear: () => setState({ busy: false, result: null, error: null }) };
}

function ResultsTable({ result, onOpen }: { result: KqlResult; onOpen: (row: (string | null)[]) => void }) {
  return (
    <div className="table-scroll">
      <table className="results">
        <thead><tr>{result.columns.map((c) => <th key={c.name} title={c.type}>{c.name}</th>)}</tr></thead>
        <tbody>
          {result.rows.map((row, i) => (
            <tr key={i} tabIndex={0} onClick={() => onOpen(row)} onKeyDown={(e) => e.key === "Enter" && onOpen(row)}>
              {row.map((cell, j) => <td key={j} className={cell === null ? "null" : ""}>{cell ?? "null"}</td>)}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function pretty(value: string): string {
  if (!/^[[{]/.test(value)) return value;
  try {
    return JSON.stringify(JSON.parse(value), null, 2);
  } catch {
    return value;
  }
}

export function LogSearch({ tenantId, sources, seed, ready }: { tenantId: string; sources: LogSource[]; seed: LogSeed | null; ready: boolean }) {
  const readable = sources.filter((s) => s.readable);
  const toast = useToast();
  const [mode, setMode] = useState<"filters" | "kql">("filters");
  const [sourceId, setSourceId] = useState(readable[0]?.id ?? "");
  const [query, setQuery] = useState<LogQuery>({ kinds: [], errorsOnly: false, range: "1h", text: "", role: "", operationId: "" });
  const [kql, setKql] = useState("");
  const [kqlRange, setKqlRange] = useState("24h");
  const [starter, setStarter] = useState("");
  const [opened, setOpened] = useState<LogRow | null>(null);
  const [openedRow, setOpenedRow] = useState<(string | null)[] | null>(null);
  const [flowId, setFlowId] = useState("");
  const [flowRange, setFlowRange] = useState("7d");
  const editor = useRef<HTMLTextAreaElement>(null);

  const logs = useRun<LogResult>();
  const table = useRun<KqlResult>();
  const flow = useRun<FlowResult>();

  const source = readable.find((s) => s.id === sourceId);
  useEffect(() => {
    if (!source && readable[0]) setSourceId(readable[0].id);
  }, [source, readable]);

  const search = (q: LogQuery = query, id = sourceId) => {
    if (id) void logs.run(() => api.searchLogs(tenantId, id, q));
  };

  // Opened from an app's card: filtered to that app, and searched straight away.
  useEffect(() => {
    if (!seed || !ready) return;
    const q = { ...query, role: seed.role, operationId: "" };
    setMode("filters");
    setSourceId(seed.sourceId);
    setQuery(q);
    flow.clear();
    search(q, seed.sourceId);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [seed?.nonce, ready]);

  const findFlow = (id = flowId) => {
    if (id.trim()) void flow.run(() => api.flow(tenantId, id.trim(), flowRange));
  };

  const startFromFilters = async () => {
    try {
      const { query: text } = await api.kqlStarter(tenantId, query);
      if (kql.trim() && kql !== starter && !window.confirm("Replace the query you’ve written with one for the filters’ choices?")) return;
      setKql(text);
      setStarter(text);
    } catch (e) {
      toast({ tone: "error", text: (e as ApiError).message });
    }
  };

  const showProblem = () => {
    const problem = table.result?.problem;
    const el = editor.current;
    if (!problem?.line || !el) return;
    const lines = kql.split("\n");
    const start = lines.slice(0, problem.line - 1).reduce((n, l) => n + l.length + 1, 0) + Math.max(0, (problem.column ?? 1) - 1);
    el.focus();
    el.setSelectionRange(start, Math.min(kql.length, start + 1));
  };

  if (!ready) return <div className="page"><h1>Log Search</h1><p className="empty-state">Log Search opens once this check has finished.</p></div>;
  if (readable.length === 0) {
    return (
      <div className="page">
        <h1>Log Search</h1>
        <p className="empty-state">
          The last check found no Application Insights resource your account can read.
          Reader on the resource, or on its Log Analytics workspace, is enough.
        </p>
        {sources.length > 0 && <ul className="plain-list">{sources.map((s) => <li key={s.id}>{s.name}: {s.note}</li>)}</ul>}
      </div>
    );
  }

  if (flow.result || flow.busy || flow.error) {
    return (
      <div className="page">
        <button className="quiet back" onClick={flow.clear}>‹ Back to Log Search</button>
        {flow.busy && <p className="empty-state">Searching every Application Insights resource you can read…</p>}
        {flow.error && <p className="problem">{flow.error}</p>}
        {flow.result && <FlowView result={flow.result} id={flowId} />}
      </div>
    );
  }

  return (
    <div className="page">
      <header className="page-head">
        <h1>Log Search</h1>
        <div className="segmented" role="tablist" aria-label="How to search">
          <button role="tab" aria-selected={mode === "filters"} onClick={() => setMode("filters")}>Filters</button>
          <button role="tab" aria-selected={mode === "kql"} onClick={() => setMode("kql")}>KQL</button>
        </div>
      </header>

      <form className="flow-find" onSubmit={(e) => { e.preventDefault(); findFlow(); }}>
        <label htmlFor="flow-id">Find a request by ID</label>
        <input id="flow-id" value={flowId} onChange={(e) => setFlowId(e.target.value)} placeholder="Correlation, operation or request ID" spellCheck={false} />
        <select value={flowRange} onChange={(e) => setFlowRange(e.target.value)} aria-label="How far back to look">
          <option value="24h">Last 24 hours</option><option value="7d">Last 7 days</option><option value="30d">Last 30 days</option>
        </select>
        <button type="submit" disabled={!flowId.trim()}>Find request</button>
      </form>

      <div className="filters">
        <label>Resource
          <select value={sourceId} onChange={(e) => setSourceId(e.target.value)}>
            {sources.map((s) => <option key={s.id} value={s.id} disabled={!s.readable}>{s.name}{s.readable ? "" : ` (${s.note})`}</option>)}
          </select>
        </label>
        {mode === "filters" ? (
          <>
            <label>App
              <select value={query.role} onChange={(e) => setQuery({ ...query, role: e.target.value })}>
                <option value="">Every app</option>
                {[...new Set([...(source?.roles ?? []), ...(query.role ? [query.role] : [])])].map((r) => <option key={r}>{r}</option>)}
              </select>
            </label>
            <label>Time
              <select value={query.range} onChange={(e) => setQuery({ ...query, range: e.target.value })}>
                <option value="1h">Last hour</option><option value="24h">Last 24 hours</option><option value="7d">Last 7 days</option>
              </select>
            </label>
            <label className="grow">Text
              <input type="search" value={query.text} onChange={(e) => setQuery({ ...query, text: e.target.value })}
                onKeyDown={(e) => e.key === "Enter" && search()} placeholder="In messages or operation names" />
            </label>
            <fieldset className="checks">
              <legend className="sr-only">Log types</legend>
              {kinds.map(([value, label]) => (
                <label key={value}>
                  <input type="checkbox" checked={query.kinds.length === 0 || query.kinds.includes(value)}
                    onChange={(e) => {
                      const all = kinds.map((k) => k[0] as string);
                      const now = query.kinds.length === 0 ? all : query.kinds;
                      const next = e.target.checked ? [...now, value] : now.filter((k) => k !== value);
                      setQuery({ ...query, kinds: next.length === all.length ? [] : next.length === 0 ? [value] : next });
                    }} /> {label}
                </label>
              ))}
              <label><input type="checkbox" checked={query.errorsOnly} onChange={(e) => setQuery({ ...query, errorsOnly: e.target.checked })} /> Errors only</label>
            </fieldset>
            {query.operationId && (
              <span className="chip">One operation <button className="icon-button" aria-label="Show every operation" onClick={() => { const q = { ...query, operationId: "" }; setQuery(q); search(q); }}>✕</button></span>
            )}
            <button className="primary" onClick={() => search()} disabled={logs.busy}>{logs.busy ? "Searching…" : "Search logs"}</button>
          </>
        ) : (
          <>
            <label>Time
              <select value={kqlRange} onChange={(e) => setKqlRange(e.target.value)}>
                <option value="1h">Last hour</option><option value="24h">Last 24 hours</option><option value="7d">Last 7 days</option><option value="30d">Last 30 days</option>
              </select>
            </label>
            <span className="spacer" />
            <button onClick={() => void startFromFilters()}>Start from the filters</button>
            <button className="primary" disabled={table.busy || !kql.trim()} onClick={() => void table.run(() => api.runKql(tenantId, sourceId, kql, kqlRange))}>
              {table.busy ? "Running…" : "Run query"}
            </button>
          </>
        )}
      </div>

      {mode === "kql" && (
        <>
          <textarea
            ref={editor} className="kql-editor" value={kql} spellCheck={false} rows={8} aria-label="KQL query"
            placeholder={"requests\n| where success == false\n| summarize count() by name\n| order by count_ desc"}
            onChange={(e) => setKql(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === "Enter" && (e.ctrlKey || e.metaKey) && kql.trim()) void table.run(() => api.runKql(tenantId, sourceId, kql, kqlRange));
            }}
          />
          <p className="hint">Queries only read, and run with your own access. Ctrl+Enter runs the query. ago() can only narrow the Time range.</p>
          {table.error && <p className="problem">{table.error}</p>}
          {table.result?.problem && (
            <p className="problem">
              {table.result.problem.message}
              {table.result.problem.line && <> (line {table.result.problem.line}, column {table.result.problem.column}) <button className="quiet" onClick={showProblem}>Show me</button></>}
            </p>
          )}
          {table.result && table.result.columns.length > 0 && (
            <>
              <div className="results-head">
                <span>{table.result.truncated ? `The first ${table.result.rows.length} of ${table.result.total} rows` : `${table.result.total} ${table.result.total === 1 ? "row" : "rows"}`}, times in UTC</span>
                <button onClick={async () => {
                  const text = [table.result!.columns.map((c) => c.name), ...table.result!.rows].map((r) => r.map((c) => (c ?? "").replace(/[\t\n]/g, " ")).join("\t")).join("\n");
                  toast({ text: (await copyText(text)) ? "Copied the rows shown, tab-separated." : "The browser didn’t allow copying." });
                }}>Copy results</button>
              </div>
              <ResultsTable result={table.result} onOpen={setOpenedRow} />
            </>
          )}
          {table.result && !table.result.problem && table.result.columns.length === 0 && <p className="empty-state">The query ran and returned nothing.</p>}
        </>
      )}

      {mode === "filters" && (
        <>
          {logs.error && <p className="problem">{logs.error}</p>}
          {!logs.result && !logs.error && !logs.busy && <p className="empty-state">Choose what to look for, then Search logs. The newest 200 entries are shown.</p>}
          {logs.result && logs.result.rows.length === 0 && <p className="empty-state">Nothing matches those filters in that time.</p>}
          {logs.result && logs.result.rows.length > 0 && (
            <>
              <div className="results-head"><span>{logs.result.truncated ? "The newest 200 entries (more matched)" : `${logs.result.rows.length} entries`}</span></div>
              <ul className="log-rows">
                {logs.result.rows.map((row, i) => (
                  <li key={i} tabIndex={0} className={`level-${row.level}`} onClick={() => setOpened(row)} onKeyDown={(e) => e.key === "Enter" && setOpened(row)}>
                    <Dot level={row.level} />
                    <time>{clock(row.time)}</time>
                    <span className="log-kind">{row.kind}</span>
                    <span className="log-role">{row.role}</span>
                    <span className="log-message">{row.message}</span>
                  </li>
                ))}
              </ul>
            </>
          )}
        </>
      )}

      {opened && (
        <Dialog title={`${opened.kind}, ${clock(opened.time)}`} onClose={() => setOpened(null)} wide>
          <div className="dialog-body">
            <pre className="log-full">{opened.message}</pre>
            <dl className="facts">
              <div><dt>App</dt><dd>{opened.role || "not reported"}</dd></div>
              <div><dt>Operation</dt><dd>{opened.operation || "none"}</dd></div>
              <div><dt>Operation ID</dt><dd>{opened.operationId || "none"}</dd></div>
            </dl>
          </div>
          {opened.operationId && (
            <footer className="dialog-foot">
              <button onClick={() => { const q = { ...query, operationId: opened.operationId, kinds: [], errorsOnly: false, text: "" }; setQuery(q); setOpened(null); search(q); }}>Show this operation</button>
              <button className="primary" onClick={() => { setFlowId(opened.operationId); setOpened(null); findFlow(opened.operationId); }}>Open request flow</button>
            </footer>
          )}
        </Dialog>
      )}

      {openedRow && table.result && (
        <Dialog title="Row" onClose={() => setOpenedRow(null)} wide>
          <dl className="dialog-body row-values">
            {table.result.columns.map((c, i) => (
              <div key={c.name}><dt>{c.name} <small>{c.type}</small></dt><dd><pre>{openedRow[i] === null ? "null" : pretty(openedRow[i]!)}</pre></dd></div>
            ))}
          </dl>
        </Dialog>
      )}
    </div>
  );
}

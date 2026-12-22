// One request, laid out the way an error tracker shows an issue: what failed, the exception,
// everything in order, a timing waterfall, and where it ran.

import { useState } from "react";
import type { FlowItem, FlowResult, FlowTrace } from "../types";
import { Dot, clock, levelWord, ms } from "../ui";

function Exception({ item }: { item: FlowItem }) {
  const [all, setAll] = useState(false);
  return (
    <section>
      <h3>Exception</h3>
      {item.exception.map((part, i) => {
        const frames = all ? part.frames : part.frames.slice(0, 10);
        return (
          <div key={i} className="exception">
            <strong>{part.typeName || item.detail}</strong>
            <p>{part.message}</p>
            {frames.length > 0 && (
              <ol className="frames">
                {frames.map((f, n) => (
                  <li key={n}>
                    <code>{f.method}</code>
                    <small>{[f.file && (f.line ? `${f.file}:${f.line}` : f.file), f.assembly].filter(Boolean).join(" in ")}</small>
                  </li>
                ))}
              </ol>
            )}
            {!all && part.frames.length > 10 && <button className="quiet" onClick={() => setAll(true)}>Show {part.frames.length - 10} more frames</button>}
            {part.frames.length === 0 && part.rawStack && <pre className="log-full">{part.rawStack}</pre>}
            {part.frames.length === 0 && !part.rawStack && <p className="hint">The SDK that sent this exception didn’t include a stack.</p>}
          </div>
        );
      })}
    </section>
  );
}

function Waterfall({ flow }: { flow: FlowTrace }) {
  const timed = flow.items.filter((i) => i.itemType === "request" || i.itemType === "dependency");
  const span = Math.max(1, flow.durationMs, ...timed.map((i) => i.offsetMs + (i.durationMs ?? 0)));
  if (timed.length === 0) return null;
  return (
    <section>
      <h3>Trace</h3>
      <ul className="waterfall">
        {timed.map((item, i) => (
          <li key={i}>
            <span className="wf-name" style={{ paddingLeft: `${item.depth * 14}px` }} title={item.detail}>
              {item.depType && <small>{item.depType}</small>} {item.name}
            </span>
            <span className="wf-track">
              <span
                className={`wf-bar ${item.success === false ? "bg-error" : "bg-ok"}`}
                style={{ left: `${(item.offsetMs / span) * 100}%`, width: `${Math.max(0.6, ((item.durationMs ?? 0) / span) * 100)}%` }}
              />
            </span>
            <span className="wf-time">{ms(item.durationMs)}</span>
          </li>
        ))}
      </ul>
    </section>
  );
}

function Timeline({ flow }: { flow: FlowTrace }) {
  const [open, setOpen] = useState<number | null>(null);
  return (
    <section>
      <h3>Timeline <span className="count">{flow.items.length}</span></h3>
      <ol className="timeline">
        {flow.items.map((item, i) => (
          <li key={i} className={`level-${item.level}`}>
            <button className="timeline-row" aria-expanded={open === i} onClick={() => setOpen(open === i ? null : i)}>
              <span className="tl-offset">+{ms(item.offsetMs) || "0 ms"}</span>
              <Dot level={item.level} />
              <span className="log-kind">{item.itemType}</span>
              <span className="tl-name">{item.name}</span>
              <span className="tl-result">{[item.resultCode, ms(item.durationMs)].filter(Boolean).join(", ")}</span>
            </button>
            {open === i && (
              <dl className="facts tl-props">
                {item.detail && <div><dt>Detail</dt><dd>{item.detail}</dd></div>}
                {item.target && <div><dt>Target</dt><dd>{item.target}</dd></div>}
                {item.props.map((p) => <div key={p.key}><dt>{p.key}</dt><dd>{p.value}</dd></div>)}
                {!item.detail && !item.target && item.props.length === 0 && <div><dt>Properties</dt><dd>none</dd></div>}
              </dl>
            )}
          </li>
        ))}
      </ol>
      {flow.truncated && <p className="hint">More than 500 items were recorded; the earliest are shown.</p>}
    </section>
  );
}

export function FlowView({ result, id }: { result: FlowResult; id: string }) {
  const [at, setAt] = useState(0);
  if (result.flows.length === 0) {
    return (
      <>
        <h1>No request found</h1>
        <p className="empty-state">
          Nothing carries “{id}” in the {result.searched} Application Insights {result.searched === 1 ? "resource" : "resources"} searched.
          Try a longer time range, or check the ID.
          {result.failed > 0 && ` ${result.failed} couldn’t be searched.`}
        </p>
      </>
    );
  }
  const flow = result.flows[Math.min(at, result.flows.length - 1)];
  const root = flow.root === null ? null : flow.items[flow.root];
  const failed = flow.items.find((i) => i.itemType === "exception");
  const requestProps = root?.props ?? [];

  return (
    <article className="flow">
      {result.flows.length > 1 && (
        <div className="segmented flow-picker" role="tablist" aria-label="Requests that carry this ID">
          {result.flows.map((f, i) => (
            <button key={f.operationId} role="tab" aria-selected={i === at} onClick={() => setAt(i)}>{clock(f.startedAt)}</button>
          ))}
        </div>
      )}
      <header className={`flow-head level-${flow.status}`}>
        <h1>{flow.title}</h1>
        <dl className="flow-highlights">
          <div><dt>Status</dt><dd className={`text-${flow.status}`}>{flow.status === "error" ? "Failed" : levelWord[flow.status]}</dd></div>
          {root?.resultCode && <div><dt>Result</dt><dd>{root.resultCode}</dd></div>}
          <div><dt>Took</dt><dd>{ms(flow.durationMs)}</dd></div>
          <div><dt>App</dt><dd>{flow.apps.join(", ") || "not reported"}</dd></div>
          <div><dt>Started</dt><dd>{clock(flow.startedAt)}</dd></div>
          <div><dt>Found in</dt><dd>{flow.sourceName}</dd></div>
        </dl>
      </header>
      {failed && <Exception item={failed} />}
      <Waterfall flow={flow} />
      <Timeline flow={flow} />
      <section>
        <h3>Context</h3>
        <dl className="facts">
          <div><dt>Operation ID</dt><dd>{flow.operationId || "none"}</dd></div>
          {root && <div><dt>Request</dt><dd>{root.detail || root.name}</dd></div>}
          <div><dt>Instances</dt><dd>{flow.instances.join(", ") || "not reported"}</dd></div>
          <div><dt>SDK</dt><dd>{flow.sdks.join(", ") || "not reported"}</dd></div>
          <div><dt>App version</dt><dd>{flow.appVersions.join(", ") || "not reported"}</dd></div>
          {requestProps.map((p) => <div key={p.key}><dt>{p.key}</dt><dd>{p.value}</dd></div>)}
        </dl>
      </section>
    </article>
  );
}

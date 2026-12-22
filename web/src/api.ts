// Every call to the Vigil server. Requests that change something carry X-Vigil, which the
// server requires so that no other web page can make them.

import type {
  Found, FlowResult, Info, KqlResult, LimitSet, Limits, LogQuery, LogResult, Overrides, SiteAction, Tenant, TenantView, Watch,
} from "./types";

export class ApiError extends Error {
  constructor(public kind: string, message: string) {
    super(message);
  }
}

async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
  let response: Response;
  try {
    response = await fetch(`/api${path}`, {
      method,
      headers: method === "GET" ? undefined : { "Content-Type": "application/json", "X-Vigil": "1" },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch {
    throw new ApiError("offline", "The Vigil server isn’t answering. Is it still running?");
  }
  const text = await response.text();
  const json = text ? safeParse(text) : null;
  if (!response.ok) {
    throw new ApiError(json?.kind ?? "unexpected", json?.message ?? `The server answered ${response.status}.`);
  }
  return json as T;
}

function safeParse(text: string) {
  try {
    return JSON.parse(text);
  } catch {
    return null;
  }
}

const t = (tenantId: string) => `/tenants/${encodeURIComponent(tenantId)}`;

export const api = {
  info: () => call<Info>("GET", "/info"),
  tenants: (fresh = false) => call<Tenant[]>("GET", `/tenants${fresh ? "?fresh=true" : ""}`),
  view: (tenantId: string) => call<TenantView>("GET", t(tenantId)),
  check: (tenantId: string) => call<void>("POST", `${t(tenantId)}/check`),
  act: (tenantId: string, resourceId: string, action: SiteAction) => call<void>("POST", `${t(tenantId)}/actions`, { resourceId, action }),
  limits: () => call<LimitSet>("GET", "/limits"),
  setLimits: (defaults: Limits | null) => call<LimitSet>("PUT", "/limits", { defaults }),
  setResourceLimits: (resourceId: string, overrides: Overrides | null) => call<LimitSet>("PUT", "/limits/resource", { resourceId, overrides }),
  watch: (tenantId: string) => call<Watch>("GET", `${t(tenantId)}/watch`),
  setWatch: (tenantId: string, watch: Watch) => call<Watch>("PUT", `${t(tenantId)}/watch`, watch),
  findResources: (tenantId: string, q: string) => call<Found>("GET", `${t(tenantId)}/watch/search?q=${encodeURIComponent(q)}`),
  searchLogs: (tenantId: string, sourceId: string, query: LogQuery) => call<LogResult>("POST", `${t(tenantId)}/logs/search`, { sourceId, query }),
  kqlStarter: (tenantId: string, query: LogQuery) => call<{ query: string }>("POST", `${t(tenantId)}/logs/starter`, { query }),
  runKql: (tenantId: string, sourceId: string, query: string, range: string) => call<KqlResult>("POST", `${t(tenantId)}/logs/kql`, { sourceId, query, range }),
  flow: (tenantId: string, id: string, range: string) => call<FlowResult>("POST", `${t(tenantId)}/logs/flow`, { id, range }),
};

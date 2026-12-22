// The shapes the API sends. They mirror src/Vigil.Api/Model.cs.

export type Level = "unknown" | "ok" | "warning" | "error";

export type ResourceKind =
  | "appService" | "functionApp" | "appServicePlan" | "sqlManagedInstance" | "logicApp"
  | "dataFactory" | "keyVault" | "storageAccount" | "database" | "redisCache" | "serviceBus" | "certificate" | "appRegistration" | "other";

export type LinkKind = "site" | "logStream" | "metrics" | "portal" | "secrets" | "credentials" | "diagnose";
export type SiteAction = "restart" | "stop" | "start";

export interface Issue { kind: string; level: Level; title: string; detail: string; subject: string | null }
export interface Stat { label: string; value: string; level: Level }
export interface Ring { label: string; percent: number; level: Level; detail: string }
export interface Fact { label: string; value: string }
export interface HourPoint { requests: number; errors: number }
export interface LinkRef { kind: LinkKind; url: string }
export interface Target {
  id: string; siteId: string; siteName: string; slot: string | null; level: Level;
  statusText: string; address: string | null; actions: SiteAction[];
}
export interface Expiry { name: string; what: string; date: string; relative: string; level: Level; state: string }
export interface VaultItem {
  name: string; kind: "secret" | "key" | "certificate"; uri: string; enabled: boolean; expires: string | null;
  expiryLevel: Level | null; updated: string | null; contentType: string | null; tags: string[]; portalUrl: string | null;
}
export interface Resource {
  id: string; name: string; kind: ResourceKind; typeLabel: string; subtitle: string; address: string | null;
  subscriptionId: string; resourceGroup: string; location: string; level: Level; statusText: string;
  issues: Issue[]; notices: Issue[]; passed: string[]; stats: Stat[]; rings: Ring[]; facts: Fact[]; hourly: HourPoint[];
  links: LinkRef[]; actions: SiteAction[]; targets: Target[]; expiries: Expiry[]; expirySummary: string | null;
  note: string | null; logs: { sourceId: string; role: string } | null; vaultItems: VaultItem[] | null;
  limitKinds: LimitKind[];
}
export interface LogSource {
  id: string; name: string; resourceGroup: string; subscriptionId: string; roles: string[]; readable: boolean; note: string | null;
}
export interface Snapshot {
  tenantId: string; checkedAt: string; subscriptionCount: number; resources: Resource[]; logSources: LogSource[]; notes: string[];
}
export interface ErrorInfo { kind: string; message: string }
export interface TenantView {
  snapshot: Snapshot | null; checking: boolean; pending: string[]; fromCache: boolean; error: ErrorInfo | null; nextCheckAt: string | null;
}
export interface Subscription { id: string; name: string }
export interface Tenant { id: string; name: string; isDefault: boolean; subscriptions: Subscription[]; account: string | null; accountType: string | null }
export interface Info { version: string; demo: boolean; intervalMinutes: number; typeNames: Record<string, string> }

export type LimitKind = "cpu" | "memory" | "storage" | "errors";
export interface Band { warning: number; urgent: number }
export interface ErrorBand { warning: number; urgent: number | null }
export interface Limits { cpu: Band; memory: Band; storage: Band; errors: ErrorBand; expiry: Band }
export interface Overrides { cpu?: Band | null; memory?: Band | null; storage?: Band | null; errors?: ErrorBand | null }
export interface LimitSet { defaults: Limits; resources: Record<string, Overrides> }

export interface WatchRule {
  kind: "group" | "type" | "resource"; subscriptionId?: string | null; resourceGroup?: string | null;
  resourceType?: string | null; id?: string | null; name?: string | null;
}
export interface Watch { only: boolean; rules: WatchRule[] }
export interface Found {
  groups: { subscriptionId: string; subscriptionName: string; name: string }[];
  types: { resourceType: string; label: string; subscriptionId: string; subscriptionName: string; count: number; supported: boolean }[];
  resources: { id: string; name: string; resourceType: string; typeLabel: string; resourceGroup: string; subscriptionId: string; subscriptionName: string; supported: boolean }[];
}

export interface LogQuery { kinds: string[]; errorsOnly: boolean; range: string; text: string; role: string; operationId: string }
export interface LogRow { time: string; kind: string; severity: number; level: Level; message: string; operation: string; role: string; operationId: string }
export interface LogResult { rows: LogRow[]; truncated: boolean }
export interface KqlResult {
  columns: { name: string; type: string }[]; rows: (string | null)[][]; total: number; truncated: boolean;
  problem: { message: string; line: number | null; column: number | null } | null;
}
export interface Frame { method: string; file: string; line: number | null; assembly: string }
export interface ExceptionPart { typeName: string; message: string; frames: Frame[]; rawStack: string | null }
export interface FlowItem {
  time: string; offsetMs: number; itemType: string; severity: number; level: Level; name: string; detail: string; resultCode: string;
  success: boolean | null; durationMs: number | null; id: string; parentId: string; depth: number; role: string; instance: string;
  operation: string; depType: string; target: string; props: { key: string; value: string }[]; exception: ExceptionPart[];
}
export interface FlowTrace {
  operationId: string; sourceName: string; startedAt: string; durationMs: number; status: Level; title: string; root: number | null;
  apps: string[]; instances: string[]; sdks: string[]; appVersions: string[]; items: FlowItem[]; truncated: boolean;
}
export interface FlowResult { flows: FlowTrace[]; searched: number; failed: number }
export interface AlertEvent { tenantId: string; title: string; body: string; resourceId: string | null; down: boolean }

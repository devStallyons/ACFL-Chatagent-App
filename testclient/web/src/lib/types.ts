/** One AG-UI event as it arrived. Fields are checked where they are used, because the stream is not trusted. */
export interface WireEvent {
  type: string;
  [field: string]: unknown;
}

export interface Identity {
  tenant: string;
  userCode: string;
  role: string;
  client: string;
}

export interface AllowedIdentity {
  userCode: string;
  role: string;
  label: string;
}

export interface TenantOption {
  key: string;
  displayName: string;
  /** null: free entry, Development only. */
  allowedIdentities: AllowedIdentity[] | null;
}

export interface RelayConfig {
  environment: "Development" | "Staging";
  version: string;
  /** The model that answers; null when the agent did not say. */
  model: string | null;
  tenants: TenantOption[];
  clientTypes: string[];
}

/** Restarting the agent from the page, Development only. */
export interface AgentControlState {
  /** False when the agent was not started with scripts/dev/run-agent.sh. */
  available: boolean;
  models: string[];
  state: { request: string; phase: "starting" | "running" | "stopping" | "stopped"; model: string } | null;
}

/** An error answer of the agent or the relay, or a failed connection (status 0). */
export interface HttpProblem {
  status: number;
  code: string;
  message: string;
  auditId: string | null;
  relayRequestId: string | null;
  retryAfterSeconds: number | null;
  details: { field: string; issue: string }[];
}

/** Values of the colorfly.* events, as described in contracts/events. */
export interface Interpretation {
  text: string;
  tier: number;
  tierLabel: string;
  kpi?: { id: string; label: string; reason: string } | null;
  scope?: { role: string; userCode: string; node: string };
  unit?: { field: string; unit: string; displayScale: string | null }[];
  dataAsOf?: { dataset: string; asOf: string | null }[];
  staleWarning?: { datasets: string[]; maxAgeDays: number } | null;
}

export interface TableColumn {
  name: string;
  label: string;
  type: string;
  format: string;
  decimals?: number;
  unit: string | null;
  displayScale?: string | null;
  masked: boolean;
  role?: string;
}

export interface CellNote {
  row: number;
  column: string;
  reason: string;
  text: string;
}

export type CellValue = string | number | boolean | null;

export interface TableValue {
  resultHandle: string;
  title?: string;
  columns: TableColumn[];
  rows: CellValue[][];
  totalRows: number;
  truncated: boolean;
  page: { offset: number; size: number; hasMore: boolean };
  cellNotes?: CellNote[];
}

export interface ChartMeasure {
  field: string;
  label: string;
  format: string;
  unit: string | null;
  displayScale?: string | null;
  decimals?: number;
}

export interface ChartSeries {
  key: string;
  label: string;
  yField: string;
  data: (number | null)[];
}

export interface ChartValue {
  chartId: string;
  specVersion: number;
  resultHandle: string;
  kind: string;
  title: string;
  x: { field: string; label: string; type: string; values: string[] };
  y: ChartMeasure[];
  series: ChartSeries[];
  otherBucket: { applied: boolean; categoriesFolded: number; mode: string } | null;
  pngUrl: string | null;
  altText: string;
}

export interface FileValue {
  fileId: string;
  format: string;
  fileName: string;
  sizeBytes: number;
  rowCount?: number;
  truncated?: boolean;
  expiresAt: string;
  expired?: boolean;
}

export interface ClarificationValue {
  clarificationId: string;
  messageId: string;
  question: string;
  options: { id: string; label: string }[];
  allowFreeText: boolean;
}

export interface NoticeValue {
  level: string;
  code: string;
  text: string;
}

export interface ConfirmationValue {
  confirmationId: string;
  kind: string;
  summary: string;
  details?: {
    channel?: string | null;
    recipientMasked?: string | null;
    format?: string | null;
    fileName?: string;
    schedule?: { humanText?: string };
  };
  expiresAt: string;
}

export interface RunStats {
  llmCalls: number;
  tokensIn: number;
  tokensCacheRead: number;
  tokensCacheWrite: number;
  tokensOut: number;
  costUsd: number;
  queryMs: number;
  serverMs: number;
}

export interface RunResult {
  tier?: number | null;
  tierLabel?: string | null;
  outcome?: string;
  auditId?: string;
}

/** The answer to a colorfly.clarification; optionId is null for free text. */
export interface ClarificationReply {
  clarificationId: string;
  optionId: string | null;
}

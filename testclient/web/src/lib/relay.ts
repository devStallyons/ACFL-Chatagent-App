import type { AgentControlState, HttpProblem, Identity, RelayConfig, TableValue } from "./types";

/** Calls to the relay on the same origin. The agent and the tenant credentials are out of reach of the browser. */

export class RelayProblem extends Error {
  readonly problem: HttpProblem;

  constructor(problem: HttpProblem) {
    super(problem.message);
    this.name = "RelayProblem";
    this.problem = problem;
  }
}

export function identityHeaders(identity: Identity): Record<string, string> {
  return {
    "X-Relay-Tenant": identity.tenant,
    "X-Relay-User": identity.userCode,
    "X-Relay-Role": identity.role,
    "X-Relay-Client": identity.client,
  };
}

export async function readProblem(response: Response): Promise<HttpProblem> {
  let error: Record<string, unknown> = {};
  try {
    const body = (await response.json()) as { error?: Record<string, unknown> } | null;
    error = body?.error ?? {};
  } catch {
    // Not the E03 envelope, for example an error page of a proxy.
  }

  const details = Array.isArray(error.details) ? (error.details as unknown[]) : [];
  return {
    status: response.status,
    code: typeof error.code === "string" ? error.code : `HTTP_${response.status}`,
    message: typeof error.message === "string" ? error.message : "The test relay did not send a readable error.",
    auditId: typeof error.auditId === "string" ? error.auditId : null,
    relayRequestId: response.headers.get("X-Relay-Request-Id"),
    retryAfterSeconds: readRetryAfter(response.headers.get("Retry-After")),
    details: details.flatMap((entry) => {
      const { field, issue } = (entry ?? {}) as { field?: unknown; issue?: unknown };
      return typeof issue === "string" ? [{ field: typeof field === "string" ? field : "", issue }] : [];
    }),
  };
}

/** The header holds seconds or an HTTP date. */
function readRetryAfter(value: string | null): number | null {
  if (!value) {
    return null;
  }

  const seconds = /^\d+$/.test(value) ? Number(value) : (Date.parse(value) - Date.now()) / 1000;
  return Number.isFinite(seconds) ? Math.max(0, Math.ceil(seconds)) : null;
}

/** A problem for anything that can go wrong in a call, including a connection that never opened. */
export function toProblem(failure: unknown): HttpProblem {
  if (failure instanceof RelayProblem) {
    return failure.problem;
  }

  return {
    status: 0,
    code: "NO_CONNECTION",
    message: "The test relay could not be reached.",
    auditId: null,
    relayRequestId: null,
    retryAfterSeconds: null,
    details: [],
  };
}

async function call(path: string, init?: RequestInit): Promise<Response> {
  const response = await fetch(path, { cache: "no-store", ...init });
  if (!response.ok) {
    throw new RelayProblem(await readProblem(response));
  }

  return response;
}

export async function fetchConfig(): Promise<RelayConfig> {
  return (await (await call("/relay/config")).json()) as RelayConfig;
}

export async function fetchAgentState(): Promise<AgentControlState> {
  return (await (await call("/relay/agent")).json()) as AgentControlState;
}

/** Gives the id that the state shows when the restart was carried out. */
export async function restartAgent(model: string): Promise<string> {
  const response = await call("/relay/agent/restart", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ model }),
  });
  return ((await response.json()) as { request: string }).request;
}

export async function cancelRun(identity: Identity, runId: string): Promise<void> {
  await call(`/relay/v1/agent/runs/${encodeURIComponent(runId)}/cancel`, {
    method: "POST",
    headers: identityHeaders(identity),
  });
}

export async function sendFeedback(identity: Identity, runId: string, rating: "up" | "down", comment?: string): Promise<void> {
  await call("/relay/v1/feedback", {
    method: "POST",
    headers: { ...identityHeaders(identity), "Content-Type": "application/json" },
    body: JSON.stringify({ runId, rating, ...(comment ? { comment } : {}) }),
  });
}

export async function fetchResultPage(
  identity: Identity,
  handle: string,
  page: number,
  pageSize: number,
): Promise<TableValue> {
  const query = new URLSearchParams({ page: String(page), pageSize: String(pageSize) });
  const response = await call(`/relay/v1/results/${encodeURIComponent(handle)}?${query}`, {
    headers: identityHeaders(identity),
  });
  return (await response.json()) as TableValue;
}

/** A link cannot send the identity headers, so the file is fetched first and then handed to the browser. */
export async function downloadFile(identity: Identity, fileId: string, fileName: string): Promise<void> {
  const response = await call(`/relay/v1/files/${encodeURIComponent(fileId)}`, {
    headers: identityHeaders(identity),
  });
  saveBlob(await response.blob(), fileName);
}

export function saveBlob(blob: Blob, fileName: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement("a");
  link.href = url;
  link.download = fileName;
  link.click();
  setTimeout(() => URL.revokeObjectURL(url), 10_000);
}

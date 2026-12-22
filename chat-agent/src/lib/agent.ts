// Agent calls through testclient-relay, which adds the tenant credentials and the signed-in user (session cookie).
import type { WireEvent } from "./answer";
import { RelayError } from "./relay";

export interface ClarificationReply {
  clarificationId: string;
  /** null for a free-text reply. */
  optionId: string | null;
}

export interface RunRequest {
  threadId: string;
  runId: string;
  text: string;
  clarification?: ClarificationReply;
  /** "voice" when the text came from a transcript (FR-VOX-005); text otherwise. */
  inputMode?: "text" | "voice";
  signal: AbortSignal;
}

/** The agent's answer to a voice clip (E12 §5.1). */
export interface Transcript {
  transcriptionId: string;
  text: string;
  language: string | null;
  codeMix: boolean;
  confidence: number | null;
  lowConfidence: boolean;
  durationMs: number;
  /** A text to show when nothing was heard. */
  message?: string;
}

/**
 * A random version 4 UUID. Built from crypto.getRandomValues because crypto.randomUUID exists only in secure
 * contexts (https or localhost), and the page is also opened over plain http by its network address.
 */
export function newId(): string {
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  bytes[6] = (bytes[6]! & 0x0f) | 0x40;
  bytes[8] = (bytes[8]! & 0x3f) | 0x80;
  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

export async function problemOf(response: Response): Promise<RelayError> {
  const body = (await response.json().catch(() => null)) as { error?: { code?: string; message?: string } } | null;
  const retryAfter = response.headers.get("Retry-After");
  const message =
    body?.error?.message ??
    (response.status >= 502 ? "The agent cannot be reached right now. Try again in a moment." : `The agent refused the question (${response.status}).`);
  return new RelayError(
    response.status,
    body?.error?.code ?? "AGENT_ERROR",
    retryAfter && response.status === 429 ? `${message} Try again in ${retryAfter} seconds.` : message,
  );
}

/**
 * Starts a run and calls onEvent for every event of the stream, in order. Resolves when the stream closes, which may
 * be before RUN_FINISHED when the connection drops. Rejects with a RelayError when the run was refused, and with an
 * AbortError when the signal stops it.
 */
export async function runAgent(request: RunRequest, onEvent: (event: WireEvent) => void): Promise<void> {
  let response: Response;
  try {
    response = await fetch("/relay/v1/agent/runs", {
      method: "POST",
      cache: "no-store",
      signal: request.signal,
      headers: { "Content-Type": "application/json", Accept: "text/event-stream" },
      // Only the new message goes out: the agent keeps the history of the thread.
      body: JSON.stringify({
        threadId: request.threadId,
        runId: request.runId,
        state: {},
        messages: [{ id: `m-${newId()}`, role: "user", content: request.text }],
        tools: [],
        context: [],
        forwardedProps: {
          colorfly: { inputMode: request.inputMode ?? "text", ...(request.clarification ? { clarification: request.clarification } : {}) },
        },
      }),
    });
  } catch (error) {
    if (request.signal.aborted) {
      throw error;
    }
    throw new RelayError(0, "RELAY_UNREACHABLE", "The agent cannot be reached right now. Try again in a moment.");
  }

  if (!response.ok || !response.body) {
    throw await problemOf(response);
  }

  await readEvents(response.body, onEvent);
}

/** Server-sent events: frames end with a blank line; `data:` lines carry JSON, other lines are ignored. */
async function readEvents(body: ReadableStream<Uint8Array>, onEvent: (event: WireEvent) => void): Promise<void> {
  const reader = body.getReader();
  const decoder = new TextDecoder();
  let pending = "";

  const emit = (frame: string) => {
    const data = frame
      .split("\n")
      .filter((line) => line.startsWith("data:"))
      .map((line) => line.slice(5).replace(/^ /, ""))
      .join("\n");
    if (!data) {
      return; // a heartbeat comment
    }
    try {
      const parsed: unknown = JSON.parse(data);
      if (typeof parsed === "object" && parsed !== null && typeof (parsed as WireEvent).type === "string") {
        onEvent(parsed as WireEvent);
      }
    } catch {
      // A frame that is not JSON is skipped; the rest of the answer still counts.
    }
  };

  for (;;) {
    const { done, value } = await reader.read();
    if (done) {
      break;
    }
    pending += decoder.decode(value, { stream: true }).replace(/\r\n?/g, "\n");
    const frames = pending.split("\n\n");
    pending = frames.pop() ?? "";
    frames.forEach(emit);
  }
  pending += decoder.decode();
  if (pending.trim()) {
    emit(pending);
  }
}

/** Asks the agent to stop a run. Best effort: the run also stops when its connection closes. */
export async function cancelRun(runId: string): Promise<void> {
  await fetch(`/relay/v1/agent/runs/${encodeURIComponent(runId)}/cancel`, { method: "POST", cache: "no-store" }).catch(
    () => undefined,
  );
}

export async function sendFeedback(runId: string, rating: "up" | "down"): Promise<void> {
  const response = await fetch("/relay/v1/feedback", {
    method: "POST",
    cache: "no-store",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ runId, rating }),
  });
  if (!response.ok) {
    throw await problemOf(response);
  }
}

/** The agent's answer to an approval or a rejection of a proposed send. */
export interface ConfirmationResult {
  status: "approved" | "rejected";
  /** queued, sent, delivered, read or failed; only after an approval. */
  deliveryStatus: string | null;
  /** A text for the user, in the user's language. */
  message: string;
}

/** Approves or rejects a colorfly.confirmation. Rejects with a RelayError: 400 expired or decided, 404 not yours. */
export async function decideConfirmation(confirmationId: string, decision: "approve" | "reject"): Promise<ConfirmationResult> {
  const response = await fetch(`/relay/v1/confirmations/${encodeURIComponent(confirmationId)}`, {
    method: "POST",
    cache: "no-store",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ decision }),
  });
  if (!response.ok) {
    throw await problemOf(response);
  }
  const body = (await response.json().catch(() => null)) as { status?: unknown; deliveryStatus?: unknown; message?: unknown } | null;
  return {
    status: body?.status === "rejected" ? "rejected" : "approved",
    deliveryStatus: typeof body?.deliveryStatus === "string" ? body.deliveryStatus : null,
    message: typeof body?.message === "string" ? body.message : "",
  };
}

/** The session cookie goes along with a plain link, so files download directly. */
export function fileUrl(fileId: string): string {
  return `/relay/v1/files/${encodeURIComponent(fileId)}`;
}

/**
 * Sends a recorded question to the agent's speech service. Starts no run: the text goes into the input box for the
 * user to check and send. Rejects with a RelayError when the agent refuses it (VOICE_DISABLED, STT_UNAVAILABLE, ...).
 */
export async function transcribe(audio: Blob, fileName: string, threadId?: string): Promise<Transcript> {
  const form = new FormData();
  form.append("audio", audio, fileName);
  form.append("languageHint", "auto");
  if (threadId) {
    form.append("threadId", threadId);
  }

  let response: Response;
  try {
    // No Content-Type here: the browser writes multipart/form-data with its boundary.
    response = await fetch("/relay/v1/voice/transcriptions", { method: "POST", cache: "no-store", body: form });
  } catch {
    throw new RelayError(0, "RELAY_UNREACHABLE", "The agent cannot be reached right now. Try again in a moment.");
  }
  if (!response.ok) {
    throw await problemOf(response);
  }
  return (await response.json()) as Transcript;
}

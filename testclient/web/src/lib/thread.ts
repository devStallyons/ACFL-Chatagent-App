import type { Frame } from "./frames";
import type { SentRequest } from "./runAgent";
import type { ClarificationReply, HttpProblem, Identity, RunResult, WireEvent } from "./types";

export type Part =
  | { kind: "text"; messageId: string; text: string }
  | { kind: "custom"; name: string; value: Record<string, unknown> };

export type TurnStatus =
  | "sending"
  | "streaming"
  | "stopping"
  | "finished"
  /** The agent or relay refused the run before the stream opened. */
  | "rejected"
  /** The stream ended with RUN_ERROR. */
  | "failed"
  /** The stream closed without a terminal event. */
  | "disconnected";

/** One question with everything that came back for it. */
export interface Turn {
  runId: string;
  threadId: string;
  identity: Identity;
  question: string;
  clarification?: ClarificationReply;
  status: TurnStatus;
  startedAt: number;
  step: string | null;
  parts: Part[];
  frames: Frame[];
  sent: SentRequest | null;
  result: RunResult | null;
  error: { code: string; message: string } | null;
  problem: HttpProblem | null;
}

export type TurnAction =
  | { type: "ask"; turn: Pick<Turn, "runId" | "threadId" | "identity" | "question" | "clarification"> }
  | { type: "sent"; runId: string; request: SentRequest }
  | { type: "frame"; runId: string; frame: Frame }
  | { type: "event"; runId: string; event: WireEvent }
  | { type: "stopping"; runId: string }
  | { type: "end"; runId: string; problem: HttpProblem | null }
  | { type: "remove"; runId: string }
  | { type: "clear" };

/** CUSTOM events with a renderer in the thread. The others appear in the developer panel only. */
const RENDERED = new Set([
  "colorfly.interpretation",
  "colorfly.table",
  "colorfly.chart",
  "colorfly.file",
  "colorfly.clarification",
  "colorfly.notice",
  "colorfly.confirmation",
]);

export function isRunning(turn: Turn | undefined): boolean {
  return turn?.status === "sending" || turn?.status === "streaming" || turn?.status === "stopping";
}

export function threadReducer(turns: Turn[], action: TurnAction): Turn[] {
  switch (action.type) {
    case "clear":
      return [];
    case "ask":
      return [
        ...turns,
        {
          ...action.turn,
          status: "sending",
          startedAt: Date.now(),
          step: null,
          parts: [],
          frames: [],
          sent: null,
          result: null,
          error: null,
          problem: null,
        },
      ];
    case "remove":
      return turns.filter((turn) => turn.runId !== action.runId);
    default:
      return turns.map((turn) => (turn.runId === action.runId ? updateTurn(turn, action) : turn));
  }
}

function updateTurn(turn: Turn, action: Exclude<TurnAction, { type: "ask" | "remove" | "clear" }>): Turn {
  switch (action.type) {
    case "sent":
      return { ...turn, sent: action.request };
    case "frame":
      return { ...turn, frames: [...turn.frames, action.frame] };
    case "event":
      // Nothing is shown after the terminal event; the order check of the panel reports it.
      return isRunning(turn) ? applyEvent(turn, action.event) : turn;
    case "stopping":
      return isRunning(turn) ? { ...turn, status: "stopping" } : turn;
    case "end":
      return isRunning(turn)
        ? { ...turn, status: action.problem ? "rejected" : "disconnected", problem: action.problem, step: null }
        : turn;
  }
}

function applyEvent(turn: Turn, event: WireEvent): Turn {
  switch (event.type) {
    case "RUN_STARTED":
      return turn.status === "sending" ? { ...turn, status: "streaming" } : turn;
    case "STEP_STARTED":
      return { ...turn, step: text(event.stepName) };
    case "STEP_FINISHED":
      return { ...turn, step: null };
    case "TEXT_MESSAGE_START":
      return { ...turn, parts: [...turn.parts, { kind: "text", messageId: text(event.messageId), text: "" }] };
    case "TEXT_MESSAGE_CONTENT":
      return { ...turn, parts: appendText(turn.parts, text(event.messageId), text(event.delta)) };
    case "CUSTOM": {
      const { name, value } = event;
      return typeof name === "string" && RENDERED.has(name) && typeof value === "object" && value !== null
        ? { ...turn, parts: [...turn.parts, { kind: "custom", name, value: value as Record<string, unknown> }] }
        : turn;
    }
    case "RUN_FINISHED":
      return { ...turn, status: "finished", step: null, result: (event.result ?? {}) as RunResult };
    case "RUN_ERROR":
      return {
        ...turn,
        status: "failed",
        step: null,
        error: { code: text(event.code) || "UNKNOWN", message: text(event.message) },
      };
    default:
      return turn;
  }
}

function appendText(parts: Part[], messageId: string, delta: string): Part[] {
  if (!parts.some((part) => part.kind === "text" && part.messageId === messageId)) {
    return [...parts, { kind: "text", messageId, text: delta }];
  }

  return parts.map((part) =>
    part.kind === "text" && part.messageId === messageId ? { ...part, text: part.text + delta } : part,
  );
}

function text(value: unknown): string {
  return typeof value === "string" ? value : "";
}

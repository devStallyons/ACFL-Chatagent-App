import { EventType } from "@ag-ui/core";
import { checkSchema, type SchemaCheck } from "./schemas";
import type { WireEvent } from "./types";

/** One SSE frame for the developer panel: exactly as received, with its arrival time. */
export interface Frame {
  index: number;
  /** Milliseconds since the request was sent. */
  atMs: number;
  bytes: number;
  /** The text after `data:`, or the comment line of a heartbeat. */
  data: string;
  /** Missing for comments and for frames that are not a JSON object with a type. */
  event?: WireEvent;
  kind: "event" | "comment" | "unreadable";
  /** False for an event type or CUSTOM name this client does not know (BR-API-E03-17). */
  known: boolean;
  schema: SchemaCheck;
}

/** CUSTOM names the specification lists. The chart is MVP: known, but not rendered yet. */
const KNOWN_CUSTOM = new Set([
  "colorfly.interpretation",
  "colorfly.table",
  "colorfly.chart",
  "colorfly.file",
  "colorfly.clarification",
  "colorfly.confirmation",
  "colorfly.notice",
  "colorfly.runStats",
]);

const KNOWN_TYPES = new Set<string>(Object.values(EventType));

export function customName(event: WireEvent | undefined): string | null {
  return event?.type === "CUSTOM" && typeof event.name === "string" ? event.name : null;
}

/**
 * Wraps a response so that every frame is recorded before the AG-UI client reads it. The client itself gets the
 * same bytes.
 */
export function recordFrames(response: Response, startedAt: number, onFrame: (frame: Frame) => void): Response {
  if (!response.body) {
    return response;
  }

  const decoder = new TextDecoder();
  let pending = "";
  let count = 0;

  const emit = (text: string) => {
    onFrame(readFrame(text, count++, Math.round(performance.now() - startedAt)));
  };

  const recorder = new TransformStream<Uint8Array, Uint8Array>({
    transform(chunk, controller) {
      pending += decoder.decode(chunk, { stream: true });
      const blocks = pending.split("\n\n");
      pending = blocks.pop() ?? "";
      blocks.filter((block) => block.trim() !== "").forEach(emit);
      controller.enqueue(chunk);
    },
    flush() {
      if (pending.trim() !== "") {
        emit(pending);
      }
    },
  });

  return new Response(response.body.pipeThrough(recorder), {
    status: response.status,
    headers: response.headers,
  });
}

function readFrame(text: string, index: number, atMs: number): Frame {
  const lines = text.split("\n");
  const dataLines = lines.filter((line) => line.startsWith("data:")).map((line) => line.slice(5).replace(/^ /, ""));
  const base = { index, atMs, bytes: new TextEncoder().encode(text).length + 2 };

  if (dataLines.length === 0) {
    return { ...base, data: text, kind: "comment", known: true, schema: { result: "none" } };
  }

  const data = dataLines.join("\n");
  const event = parseEvent(data);
  if (!event) {
    return { ...base, data, kind: "unreadable", known: false, schema: { result: "fail", path: "/", message: "not a JSON object with a type" } };
  }

  const name = customName(event);
  return {
    ...base,
    data,
    event,
    kind: "event",
    known: event.type === "CUSTOM" ? name !== null && KNOWN_CUSTOM.has(name) : KNOWN_TYPES.has(event.type),
    schema: name ? checkSchema(name, event.value) : { result: "none" },
  };
}

function parseEvent(data: string): WireEvent | undefined {
  try {
    const parsed: unknown = JSON.parse(data);
    return typeof parsed === "object" && parsed !== null && typeof (parsed as WireEvent).type === "string"
      ? (parsed as WireEvent)
      : undefined;
  } catch {
    return undefined;
  }
}

export interface Timings {
  runStarted: number | null;
  firstContent: number | null;
  total: number | null;
}

/** First visible content is the interpretation, any text, a clarification or an error (DR-0107). */
export function readTimings(frames: Frame[]): Timings {
  const first = (matches: (event: WireEvent) => boolean) =>
    frames.find((frame) => frame.event && matches(frame.event))?.atMs ?? null;

  return {
    runStarted: first((event) => event.type === "RUN_STARTED"),
    firstContent: first(
      (event) =>
        event.type === "TEXT_MESSAGE_CONTENT" ||
        event.type === "RUN_ERROR" ||
        event.name === "colorfly.interpretation" ||
        event.name === "colorfly.clarification",
    ),
    total: first(isTerminal),
  };
}

export function isTerminal(event: WireEvent): boolean {
  return event.type === "RUN_FINISHED" || event.type === "RUN_ERROR";
}

/** Events only, one per line: the format of contracts/samples/*.ndjson. */
export function toNdjson(frames: Frame[]): string {
  return frames
    .filter((frame) => frame.kind === "event")
    .map((frame) => `${frame.data.includes("\n") ? JSON.stringify(frame.event) : frame.data}\n`)
    .join("");
}

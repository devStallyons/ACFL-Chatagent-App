import { vi } from "vitest";
import type { RelayConfig } from "../lib/types";

/** Test doubles for the relay: no live stack and no model behind them. */

export const config: RelayConfig = {
  environment: "Development",
  version: "test",
  model: null,
  tenants: [{ key: "tenant-a", displayName: "Tenant A", allowedIdentities: null }],
  clientTypes: ["android", "ios", "web"],
};

export interface RunInput {
  threadId: string;
  runId: string;
  messages: { id: string; role: string; content: string }[];
  forwardedProps: { colorfly: Record<string, unknown> };
}

/** One SSE frame: a JSON event, or a raw block such as a heartbeat comment. */
export type ScriptFrame = Record<string, unknown> | { raw: string };

export type Script = (input: RunInput) => ScriptFrame[];

export interface SentRun {
  headers: Record<string, string>;
  input: RunInput;
}

export function sse(frames: ScriptFrame[], chunkSize = 0): Response {
  const text = frames.map((frame) => ("raw" in frame ? `${String(frame.raw)}\n\n` : `data: ${JSON.stringify(frame)}\n\n`)).join("");
  const bytes = new TextEncoder().encode(text);
  // Chunks that cut through frames and characters, as a network does.
  const size = chunkSize > 0 ? chunkSize : bytes.length;
  const body = new ReadableStream<Uint8Array>({
    start(controller) {
      for (let at = 0; at < bytes.length; at += size) {
        controller.enqueue(bytes.slice(at, at + size));
      }
      controller.close();
    },
  });
  return new Response(body, { status: 200, headers: { "Content-Type": "text/event-stream" } });
}

/** Scripts are used in order, one per run; the last one repeats. */
export function fakeRelay(...scripts: Script[]) {
  const runs: SentRun[] = [];
  const other: string[] = [];

  const fetchMock = vi.fn(async (url: RequestInfo | URL, init?: RequestInit) => {
    const path = String(url);
    if (path === "/relay/v1/agent/runs") {
      const input = JSON.parse(String(init?.body)) as RunInput;
      runs.push({ headers: plainHeaders(init?.headers), input });
      const script = scripts[Math.min(runs.length - 1, scripts.length - 1)] ?? (() => []);
      return sse(script(input));
    }

    other.push(path);
    // The agent restart switch of Development is not part of these tests.
    return new Response(JSON.stringify({ error: { code: "NOT_FOUND", message: "not here" } }), {
      status: 404,
      headers: { "Content-Type": "application/json" },
    });
  });

  vi.stubGlobal("fetch", fetchMock);
  return { runs, other, fetchMock };
}

function plainHeaders(headers: HeadersInit | undefined): Record<string, string> {
  return Object.fromEntries(new Headers(headers).entries());
}

/** A run that starts, says something and ends; extra frames go between. */
export function answer(input: RunInput, ...middle: ScriptFrame[]): ScriptFrame[] {
  return [
    { type: "RUN_STARTED", threadId: input.threadId, runId: input.runId },
    ...middle,
    { type: "RUN_FINISHED", threadId: input.threadId, runId: input.runId, result: { outcome: "answered" } },
  ];
}

export function text(messageId: string, delta: string): ScriptFrame[] {
  return [
    { type: "TEXT_MESSAGE_START", messageId, role: "assistant" },
    { type: "TEXT_MESSAGE_CONTENT", messageId, delta },
    { type: "TEXT_MESSAGE_END", messageId },
  ];
}

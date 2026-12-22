import { vi } from "vitest";

/** A stand-in for testclient-relay and the agent behind it, with one known user and scripted answers. */
export interface FakeRelay {
  signedIn: boolean;
  calls: string[];
  /** The JSON bodies of the agent runs, in order. */
  runs: Record<string, unknown>[];
  /** The JSON bodies of the feedback calls. */
  feedback: Record<string, unknown>[];
  /** Makes every call fail as if the relay were not running. */
  down: boolean;
  /** The events of the next answers; an answer without RUN_FINISHED stays open until it is stopped. */
  answers: Record<string, unknown>[][];
  /** Refuses the next run with this status and error envelope instead. */
  refuseNextRun: { status: number; code: string; message: string } | null;
  /** The forms sent for transcription, in order. */
  voice: FormData[];
  /** The next transcript; the Fake speech service of the agent says the same sentence every time. */
  transcript: Record<string, unknown>;
  /** Refuses the next transcription with this status and error envelope instead. */
  refuseNextVoice: { status: number; code: string; message: string } | null;
  /** The entries of the dev server's question bank (GET /questions.json); null when this machine has none. */
  questions: Record<string, unknown>[] | null;
  /** The user's chats at the agent, latest activity first (GET /relay/v1/threads). */
  threads: FakeThread[];
  /** How many chats one page of the list holds. */
  threadPageSize: number;
  /** Makes the chat list fail as if the agent were down. */
  threadsDown: boolean;
  /** The ids of the chats deleted through DELETE /relay/v1/threads/{id}, in order. */
  deleted: string[];
}

/** A chat as the agent keeps it; messages newest first, as GET /v1/threads/{id}/messages sends them. */
export interface FakeThread {
  threadId: string;
  title: string;
  createdAt: string;
  lastActivityAt: string;
  messages: Record<string, unknown>[];
}

/** A stored chat of one question and a text answer. */
export function storedThread(threadId: string, title: string, lastActivityAt: string, answer: string): FakeThread {
  return {
    threadId,
    title,
    createdAt: lastActivityAt,
    lastActivityAt,
    messages: [
      { messageId: `${threadId}-a`, runId: `${threadId}-r`, role: "assistant", createdAt: lastActivityAt, status: "complete", parts: [{ type: "text", text: answer }] },
      { messageId: `${threadId}-q`, runId: `${threadId}-r`, role: "user", createdAt: lastActivityAt, status: "complete", parts: [{ type: "text", text: title }] },
    ],
  };
}

/** What the agent's Fake speech service answers in Development. */
export const fakeTranscript = {
  transcriptionId: "00000000-0000-4000-8000-000000000001",
  text: "Show the activation of my area for this month",
  language: "en",
  codeMix: false,
  confidence: 0.95,
  lowConfidence: false,
  durationMs: 2400,
};

/** A microphone for jsdom: getUserMedia and a MediaRecorder that hands over one small WebM chunk when it stops. */
export interface FakeMicrophone {
  /** The recorders made, in order. */
  recorders: { mimeType: string; state: string }[];
  /** The tracks that were stopped, which turns the browser's recording light off. */
  stoppedTracks: number;
  /** Refuses the permission prompt. */
  deny: boolean;
  /** Keeps the permission prompt open until allow() is called. */
  hold: boolean;
  allow: () => void;
}

export function installFakeMicrophone(): FakeMicrophone {
  const mic: FakeMicrophone = { recorders: [], stoppedTracks: 0, deny: false, hold: false, allow: () => {} };

  class FakeMediaRecorder extends EventTarget {
    static isTypeSupported(type: string) {
      return type.startsWith("audio/webm");
    }
    state = "inactive";
    mimeType: string;
    ondataavailable: ((event: { data: Blob }) => void) | null = null;
    onstop: (() => void) | null = null;
    constructor(_stream: unknown, options?: { mimeType?: string }) {
      super();
      this.mimeType = options?.mimeType ?? "audio/webm";
      mic.recorders.push(this);
    }
    start() {
      this.state = "recording";
    }
    stop() {
      if (this.state === "inactive") {
        return;
      }
      this.state = "inactive";
      queueMicrotask(() => {
        this.ondataavailable?.({ data: new Blob([new Uint8Array([0x1a, 0x45, 0xdf, 0xa3])], { type: this.mimeType }) });
        this.onstop?.();
      });
    }
  }

  vi.stubGlobal("MediaRecorder", FakeMediaRecorder);
  vi.stubGlobal("isSecureContext", true);
  Object.defineProperty(navigator, "mediaDevices", {
    configurable: true,
    value: {
      getUserMedia: async () => {
        if (mic.hold) {
          await new Promise<void>((resolve) => (mic.allow = resolve));
        }
        if (mic.deny) {
          throw new DOMException("Permission denied", "NotAllowedError");
        }
        return { getTracks: () => [{ stop: () => (mic.stoppedTracks += 1) }] };
      },
    },
  });
  return mic;
}

/** Takes the fake microphone away again; vi.unstubAllGlobals does not reach navigator. */
export function removeFakeMicrophone() {
  Reflect.deleteProperty(navigator, "mediaDevices");
}

export const knownUser = { email: "fake-asm-t01@example.invalid", password: "not-a-password" };

const session = {
  tenant: "fake-a",
  tenantName: "Synthetic tenant A",
  userCode: "ASM-T01",
  name: "Priya Sharma",
  role: "ASM",
  portalRole: "ASM",
};

/** A short answer: an interpretation, a sentence in two deltas, the end. */
export function textAnswer(sentence: string): Record<string, unknown>[] {
  const half = Math.ceil(sentence.length / 2);
  return [
    { type: "RUN_STARTED", threadId: "t", runId: "r" },
    { type: "STEP_STARTED", stepName: "query_data" },
    { type: "STEP_FINISHED", stepName: "query_data" },
    {
      type: "CUSTOM",
      name: "colorfly.interpretation",
      value: { text: "Net sales of your area", tier: 1, tierLabel: "Report", dataAsOf: [{ dataset: "sales", asOf: "2026-12-14" }] },
    },
    { type: "TEXT_MESSAGE_START", messageId: "t1", role: "assistant" },
    { type: "TEXT_MESSAGE_CONTENT", messageId: "t1", delta: sentence.slice(0, half) },
    { type: "TEXT_MESSAGE_CONTENT", messageId: "t1", delta: sentence.slice(half) },
    { type: "TEXT_MESSAGE_END", messageId: "t1" },
    { type: "RUN_FINISHED", threadId: "t", runId: "r", result: { outcome: "answered" } },
  ];
}

function json(status: number, body: unknown, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json", ...headers } });
}

function error(status: number, code: string, message: string): Response {
  return json(status, { error: { code, message, auditId: null, details: [] } });
}

/** Sends the events as server-sent events, in small chunks; stays open after them unless the answer has ended. */
function eventStream(events: Record<string, unknown>[], signal: AbortSignal | null | undefined): Response {
  const encoder = new TextEncoder();
  const ends = events.some((e) => e.type === "RUN_FINISHED" || e.type === "RUN_ERROR");
  const text = ": heartbeat\n\n" + events.map((e) => `data: ${JSON.stringify(e)}\n\n`).join("");
  const body = new ReadableStream<Uint8Array>({
    start(controller) {
      // Chunks that cut frames in half, as a network does.
      for (let i = 0; i < text.length; i += 37) {
        controller.enqueue(encoder.encode(text.slice(i, i + 37)));
      }
      if (ends) {
        controller.close();
        return;
      }
      signal?.addEventListener("abort", () => controller.error(new DOMException("The operation was aborted.", "AbortError")));
    },
  });
  return new Response(body, { status: 200, headers: { "Content-Type": "text/event-stream" } });
}

export function installFakeRelay(): FakeRelay {
  const relay: FakeRelay = {
    signedIn: false,
    calls: [],
    runs: [],
    feedback: [],
    down: false,
    answers: [],
    refuseNextRun: null,
    voice: [],
    transcript: fakeTranscript,
    refuseNextVoice: null,
    questions: null,
    threads: [],
    threadPageSize: 50,
    threadsDown: false,
    deleted: [],
  };

  vi.stubGlobal(
    "fetch",
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
      const method = init?.method ?? "GET";
      relay.calls.push(`${method} ${url}`);
      if (relay.down) {
        throw new TypeError("Failed to fetch");
      }

      if (method === "GET" && url === "/relay/config") {
        return json(200, {
          environment: "Development",
          tenants: [
            { key: "fake-a", displayName: "Synthetic tenant A", canSignIn: true },
            { key: "fake-b", displayName: "Synthetic tenant B", canSignIn: true },
            { key: "no-login", displayName: "Tenant without sign-in", canSignIn: false },
          ],
        });
      }

      if (method === "GET" && url === "/relay/session") {
        return relay.signedIn ? json(200, { ...session, portalRole: null }) : error(401, "RELAY_NOT_SIGNED_IN", "Nobody is signed in.");
      }

      if (method === "POST" && url === "/relay/login") {
        const body = JSON.parse(String(init?.body)) as { tenant: string; email: string; password: string };
        if (body.tenant === "fake-a" && body.email === knownUser.email && body.password === knownUser.password) {
          relay.signedIn = true;
          return json(200, session);
        }
        if (body.email === "fake-acc@example.invalid") {
          return error(403, "RELAY_ROLE_NOT_SUPPORTED", "The portal role 'Accountant' cannot use the agent yet.");
        }
        return error(401, "RELAY_LOGIN_FAILED", "The email address or password is wrong.");
      }

      if (method === "POST" && url === "/relay/logout") {
        relay.signedIn = false;
        return new Response(null, { status: 204 });
      }

      if (method === "POST" && url === "/relay/v1/agent/runs") {
        relay.runs.push(JSON.parse(String(init?.body)) as Record<string, unknown>);
        if (relay.refuseNextRun) {
          const { status, code, message } = relay.refuseNextRun;
          relay.refuseNextRun = null;
          return error(status, code, message);
        }
        return eventStream(relay.answers.shift() ?? textAnswer("No answer was scripted."), init?.signal);
      }

      if (method === "POST" && /^\/relay\/v1\/agent\/runs\/[^/]+\/cancel$/.test(url)) {
        return new Response(null, { status: 202 });
      }

      if (method === "POST" && url === "/relay/v1/feedback") {
        relay.feedback.push(JSON.parse(String(init?.body)) as Record<string, unknown>);
        return new Response(null, { status: 204 });
      }

      if (method === "POST" && url === "/relay/v1/voice/transcriptions") {
        relay.voice.push(init?.body as FormData);
        if (relay.refuseNextVoice) {
          const { status, code, message } = relay.refuseNextVoice;
          relay.refuseNextVoice = null;
          return error(status, code, message);
        }
        return json(200, relay.transcript);
      }

      // Chat history (FSD E03 §5.7). The cursor of this fake is simply the offset.
      const path = url.split("?", 1)[0] ?? "";
      const query = new URLSearchParams(url.includes("?") ? url.slice(url.indexOf("?") + 1) : "");
      if (path.startsWith("/relay/v1/threads")) {
        if (!relay.signedIn) {
          return error(401, "RELAY_NOT_SIGNED_IN", "Nobody is signed in.");
        }
        if (relay.threadsDown) {
          return new Response(null, { status: 502 });
        }
        const messages = /^\/relay\/v1\/threads\/([^/]+)\/messages$/.exec(path);
        const one = /^\/relay\/v1\/threads\/([^/]+)$/.exec(path);
        const find = (id: string | undefined) => relay.threads.find((t) => t.threadId === decodeURIComponent(id ?? ""));
        if (method === "GET" && path === "/relay/v1/threads") {
          const offset = Number(query.get("cursor") ?? 0);
          const end = offset + relay.threadPageSize;
          return json(200, {
            items: relay.threads.slice(offset, end).map(({ messages: _, ...summary }) => summary),
            nextCursor: end < relay.threads.length ? String(end) : null,
          });
        }
        if (method === "GET" && messages) {
          const thread = find(messages[1]);
          return thread ? json(200, { threadId: thread.threadId, items: thread.messages, nextCursor: null }) : error(404, "NOT_FOUND", "Not found.");
        }
        if (method === "DELETE" && one) {
          const thread = find(one[1]);
          if (!thread) {
            return error(404, "NOT_FOUND", "Not found.");
          }
          relay.threads = relay.threads.filter((t) => t !== thread);
          relay.deleted.push(thread.threadId);
          return new Response(null, { status: 204 });
        }
      }

      // Served by the dev server itself (src/dev/question-bank.ts), to signed-in users only.
      if (method === "GET" && url === "/questions.json") {
        if (relay.questions === null) {
          return new Response(null, { status: 404 });
        }
        return relay.signedIn ? json(200, { questions: relay.questions }) : new Response(null, { status: 401 });
      }

      return error(404, "RELAY_NOT_FOUND", "The test relay does not forward this path.");
    }),
  );

  return relay;
}

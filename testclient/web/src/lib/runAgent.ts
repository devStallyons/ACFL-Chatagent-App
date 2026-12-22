import { HttpAgent, randomUUID } from "@ag-ui/client";
import { recordFrames, type Frame } from "./frames";
import { identityHeaders, readProblem, RelayProblem, toProblem } from "./relay";
import type { ClarificationReply, HttpProblem, Identity, WireEvent } from "./types";

export interface RunRequest {
  threadId: string;
  runId: string;
  identity: Identity;
  message: string;
  clarification?: ClarificationReply;
}

/** What the browser sent, for the developer panel. The relay adds the credentials later, so there are none here. */
export interface SentRequest {
  headers: Record<string, string>;
  body: string;
}

export interface RunObserver {
  onSent(request: SentRequest): void;
  onFrame(frame: Frame): void;
  onEvent(event: WireEvent): void;
  /** The stream is over. A problem is set when the agent or relay refused the run before it started. */
  onEnd(problem: HttpProblem | null): void;
}

/**
 * Starts a run and returns a function that drops the connection.
 *
 * `run` is used instead of `runAgent`: the raw events are wanted as they are, because unknown and misplaced events
 * must show up in the developer panel instead of stopping the run.
 */
export function startRun(request: RunRequest, observer: RunObserver): () => void {
  const startedAt = performance.now();
  const agent = new HttpAgent({
    url: "/relay/v1/agent/runs",
    threadId: request.threadId,
    headers: identityHeaders(request.identity),
    fetch: async (url, init) => {
      observer.onSent({ headers: init.headers as Record<string, string>, body: String(init.body) });
      const response = await fetch(url, { ...init, cache: "no-store" });
      if (!response.ok) {
        throw new RelayProblem(await readProblem(response));
      }

      streaming = true;
      return recordFrames(response, startedAt, observer.onFrame);
    },
  });

  let ended = false;
  let streaming = false;
  const end = (problem: HttpProblem | null) => {
    if (!ended) {
      ended = true;
      observer.onEnd(problem);
    }
  };

  // Only the new message goes out; the agent keeps the history (BR-API-E03-08).
  const subscription = agent
    .run({
      threadId: request.threadId,
      runId: request.runId,
      state: {},
      messages: [{ id: `m-${randomUUID()}`, role: "user", content: request.message }],
      tools: [],
      context: [],
      forwardedProps: {
        colorfly: {
          inputMode: "text",
          ...(request.clarification ? { clarification: request.clarification } : {}),
        },
      },
    })
    .subscribe({
      next: (event) => observer.onEvent(event as unknown as WireEvent),
      // Once the stream is open a failure means a lost connection, which the thread shows as such.
      error: (failure: unknown) => end(streaming ? null : toProblem(failure)),
      complete: () => end(null),
    });

  return () => {
    // Closed first, because the client turns an abort into an event of its own.
    subscription.unsubscribe();
    agent.abortRun();
    end(null);
  };
}

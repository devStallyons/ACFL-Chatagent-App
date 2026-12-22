import { afterEach, describe, expect, it, vi } from "vitest";
import { RelayError } from "./relay";
import { deleteThread, listThreads, loadThread, toMessages, type StoredMessage } from "./threads";

afterEach(() => {
  vi.unstubAllGlobals();
});

function stub(handler: (url: string, init?: RequestInit) => Response | Promise<Response>) {
  const fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => handler(String(input), init));
  vi.stubGlobal("fetch", fetch);
  return fetch;
}

// The agent sends messages newest first.
const stored: StoredMessage[] = [
  {
    messageId: "m4",
    runId: "run-2",
    role: "assistant",
    createdAt: "2026-12-16T09:31:00Z",
    status: "complete",
    parts: [
      { type: "custom", name: "colorfly.interpretation", value: { text: "Activation, ASM-T01 area, 1-15 Dec 2026", dataAsOf: [{ asOf: "2026-12-15" }] } },
      { type: "text", text: "Activation was 1,240 units." },
      { type: "custom", name: "colorfly.file", value: { fileId: "f_1", format: "xlsx", fileName: "Activation.xlsx", sizeBytes: 2048, expired: true } },
      { type: "custom", name: "colorfly.runStats", value: { inputTokens: 10 } },
    ],
  },
  { messageId: "m3", runId: "run-2", role: "user", createdAt: "2026-12-16T09:30:00Z", status: "complete", parts: [{ type: "text", text: "ASM-T01" }] },
  {
    messageId: "m2",
    runId: "run-1",
    role: "assistant",
    createdAt: "2026-12-16T09:29:00Z",
    status: "complete",
    parts: [
      {
        type: "custom",
        name: "colorfly.clarification",
        value: { clarificationId: "c1", question: "Which ASM?", options: [{ id: "o1", label: "ASM-T01" }], allowFreeText: true },
      },
    ],
  },
  { messageId: "m1", runId: "run-1", role: "user", createdAt: "2026-12-16T09:28:00Z", status: "complete", parts: [{ type: "text", text: "Activation of my ASM" }] },
];

describe("toMessages", () => {
  it("puts the messages oldest first and renders the stored parts like live events", () => {
    const messages = toMessages(stored);
    expect(messages.map((m) => [m.role, m.runId])).toEqual([
      ["user", "run-1"],
      ["assistant", "run-1"],
      ["user", "run-2"],
      ["assistant", "run-2"],
    ]);
    expect(messages[0]!.blocks).toEqual([{ kind: "text", text: "Activation of my ASM" }]);

    const last = messages[3]!;
    expect(last.streaming).toBe(false);
    expect(last.finished).toBe(true);
    expect(last.blocks.map((b) => b.kind)).toEqual(["interpretation", "text", "file"]);
    expect(last.blocks[1]).toMatchObject({ kind: "text", text: "Activation was 1,240 units." });
    expect(last.blocks[2]).toMatchObject({ kind: "file", fileName: "Activation.xlsx", expired: true });
  });

  it("marks a clarification answered once a later question follows it", () => {
    expect(toMessages(stored)[1]!.blocks[0]).toMatchObject({ kind: "clarification", answered: true });
    expect(toMessages(stored.slice(2))[1]!.blocks[0]).toMatchObject({ kind: "clarification", answered: false });
  });

  it("says when an answer was stopped or failed", () => {
    const messages = toMessages([
      { messageId: "b", runId: "r2", role: "assistant", createdAt: "2026-12-16T09:00:01Z", status: "error", parts: [] },
      { messageId: "a", runId: "r1", role: "assistant", createdAt: "2026-12-16T09:00:00Z", status: "cancelled", parts: [{ type: "text", text: "Part of" }] },
    ]);
    expect(messages[0]!.blocks).toEqual([
      { kind: "text", messageId: "a-0", text: "Part of" },
      { kind: "note", level: "info", text: "You stopped this answer." },
    ]);
    expect(messages[0]!.finished).not.toBe(true);
    expect(messages[1]!.blocks).toEqual([{ kind: "error", text: "This answer failed." }]);
  });

  it("leaves out parts it does not know and malformed entries", () => {
    const messages = toMessages([
      { messageId: "x", runId: "r", role: "assistant", createdAt: "2026-12-16T09:00:00Z", status: "complete", parts: [{ type: "tool_call" }, null, { type: "custom", name: "colorfly.table", value: "no" }] } as unknown as StoredMessage,
    ]);
    expect(messages[0]!.blocks).toEqual([]);
  });
});

describe("listThreads", () => {
  it("reads one page of the user's chats", async () => {
    const fetch = stub(() =>
      Response.json({ items: [{ threadId: "t1", title: "Activation", createdAt: "2026-12-15T10:00:00Z", lastActivityAt: "2026-12-16T09:00:00Z" }], nextCursor: "abc" }),
    );
    expect(await listThreads()).toEqual({
      threads: [{ id: "t1", title: "Activation", lastActivityAt: "2026-12-16T09:00:00Z" }],
      nextCursor: "abc",
    });
    expect(fetch).toHaveBeenCalledWith("/relay/v1/threads?limit=50", expect.objectContaining({ cache: "no-store" }));

    await listThreads("a b/c");
    expect(fetch).toHaveBeenLastCalledWith("/relay/v1/threads?limit=50&cursor=a%20b%2Fc", expect.anything());
  });

  it("rejects with the agent's error", async () => {
    stub(() => Response.json({ error: { code: "RATE_LIMITED", message: "Too many requests." } }, { status: 429 }));
    await expect(listThreads()).rejects.toMatchObject({ status: 429, code: "RATE_LIMITED" });
  });
});

describe("loadThread", () => {
  it("follows the cursor and returns the messages oldest first", async () => {
    const fetch = stub((url) =>
      url.includes("cursor=")
        ? Response.json({ threadId: "t1", items: stored.slice(2), nextCursor: null })
        : Response.json({ threadId: "t1", items: stored.slice(0, 2), nextCursor: "next" }),
    );
    const messages = await loadThread("t1");
    expect(messages.map((m) => m.runId)).toEqual(["run-1", "run-1", "run-2", "run-2"]);
    expect(fetch.mock.calls.map((call) => call[0])).toEqual([
      "/relay/v1/threads/t1/messages?limit=100",
      "/relay/v1/threads/t1/messages?limit=100&cursor=next",
    ]);
  });

  it("rejects with 404 for a chat that is gone", async () => {
    stub(() => Response.json({ error: { code: "NOT_FOUND", message: "Not found." } }, { status: 404 }));
    await expect(loadThread("t1")).rejects.toBeInstanceOf(RelayError);
  });
});

describe("deleteThread", () => {
  it("deletes, and treats a chat that is already gone as deleted", async () => {
    const fetch = stub(() => new Response(null, { status: 204 }));
    await deleteThread("t 1");
    expect(fetch).toHaveBeenCalledWith("/relay/v1/threads/t%201", expect.objectContaining({ method: "DELETE" }));

    stub(() => Response.json({ error: { code: "NOT_FOUND", message: "Not found." } }, { status: 404 }));
    await expect(deleteThread("t1")).resolves.toBeUndefined();
  });

  it("rejects on other errors", async () => {
    stub(() => new Response(null, { status: 502 }));
    await expect(deleteThread("t1")).rejects.toBeInstanceOf(RelayError);
  });
});

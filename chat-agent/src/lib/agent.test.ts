import { describe, expect, it, vi } from "vitest";
import { newId, transcribe } from "./agent";
import { RelayError } from "./relay";

// The agent takes thread and run ids of 8 to 64 characters of [A-Za-z0-9_-].
const agentId = /^[A-Za-z0-9_-]{8,64}$/;

describe("newId", () => {
  it("makes a version 4 UUID the agent accepts", () => {
    const id = newId();
    expect(id).toMatch(agentId);
    expect(id).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
  });

  it("works on a plain http page reached by its network address, where crypto.randomUUID is missing", () => {
    const real = globalThis.crypto;
    vi.stubGlobal("crypto", { getRandomValues: real.getRandomValues.bind(real) });

    const ids = new Set(Array.from({ length: 50 }, () => newId()));

    expect(ids.size).toBe(50);
    for (const id of ids) expect(id).toMatch(agentId);
  });
});

describe("transcribe", () => {
  it("sends the clip as multipart to the relay and returns the transcript", async () => {
    const sent: { url: string; init: RequestInit }[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (url: string, init: RequestInit) => {
        sent.push({ url, init });
        return new Response(
          JSON.stringify({ transcriptionId: "tr-1", text: "Sales of my area", language: "en", codeMix: false, confidence: 0.95, lowConfidence: false, durationMs: 2100 }),
          { status: 200, headers: { "Content-Type": "application/json" } },
        );
      }),
    );

    const clip = new Blob([new Uint8Array([0x1a, 0x45, 0xdf, 0xa3])], { type: "audio/webm" });
    const transcript = await transcribe(clip, "question.webm", "thread-0001");

    expect(transcript.text).toBe("Sales of my area");
    expect(transcript.lowConfidence).toBe(false);
    expect(sent).toHaveLength(1);
    expect(sent[0]!.url).toBe("/relay/v1/voice/transcriptions");
    expect(sent[0]!.init.method).toBe("POST");
    // No Content-Type of our own: the browser writes multipart/form-data with its boundary.
    expect(sent[0]!.init.headers).toBeUndefined();
    const form = sent[0]!.init.body as FormData;
    expect((form.get("audio") as File).name).toBe("question.webm");
    expect(form.get("languageHint")).toBe("auto");
    expect(form.get("threadId")).toBe("thread-0001");
  });

  it("turns a refusal into a RelayError with the agent's code and message", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(
        async () =>
          new Response(JSON.stringify({ error: { code: "STT_UNAVAILABLE", message: "Voice is not available right now. Please type your question." } }), {
            status: 503,
            headers: { "Content-Type": "application/json" },
          }),
      ),
    );

    const error = await transcribe(new Blob(["x"]), "question.webm").catch((e: unknown) => e);

    expect(error).toBeInstanceOf(RelayError);
    expect((error as RelayError).code).toBe("STT_UNAVAILABLE");
    expect((error as RelayError).message).toBe("Voice is not available right now. Please type your question.");
  });
});

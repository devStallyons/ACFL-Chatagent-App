import { afterEach, describe, expect, it, vi } from "vitest";
import { sse, type ScriptFrame } from "../test/fakeRelay";
import { readTimings, recordFrames, toNdjson, type Frame } from "./frames";

const stats = {
  runId: "r-1",
  llmCalls: 2,
  tokensIn: 12345,
  tokensCacheRead: 6789,
  tokensCacheWrite: 1011,
  tokensOut: 1213,
  costUsd: 0.04321,
  queryMs: 87,
  serverMs: 1500,
};

const script: ScriptFrame[] = [
  { raw: ": heartbeat" },
  { type: "RUN_STARTED", threadId: "t-1", runId: "r-1" },
  { type: "STEP_STARTED", stepName: "understanding" },
  { type: "CUSTOM", name: "colorfly.runStats", value: { llmCalls: "two" } },
  { type: "TEXT_MESSAGE_START", messageId: "m-1", role: "assistant" },
  { type: "TEXT_MESSAGE_CONTENT", messageId: "m-1", delta: "बिक्री ₹ 1,23,456" },
  { type: "CUSTOM", name: "colorfly.future", value: {} },
  { type: "FOO" },
  { type: "CUSTOM", name: "colorfly.runStats", value: stats },
  { type: "RUN_FINISHED", threadId: "t-1", runId: "r-1" },
];

async function record(frames: ScriptFrame[], chunkSize: number, clock: number[] = []): Promise<Frame[]> {
  const ticks = [...clock];
  vi.spyOn(performance, "now").mockImplementation(() => ticks.shift() ?? 0);
  const recorded: Frame[] = [];
  const response = recordFrames(sse(frames, chunkSize), 0, (frame) => recorded.push(frame));
  // The AG-UI client reads the same bytes: they must arrive unchanged.
  const passedOn = await response.text();
  expect(passedOn).toBe(await sse(frames).text());
  return recorded;
}

describe("developer panel frames", () => {
  afterEach(() => vi.restoreAllMocks());

  it("TC-API-074: lists every frame once, in arrival order, even when chunks cut through frames", async () => {
    const frames = await record(script, 7);

    expect(frames.map((frame) => frame.index)).toEqual(script.map((_, index) => index));
    expect(frames.map((frame) => frame.event?.type ?? frame.kind)).toEqual([
      "comment",
      "RUN_STARTED",
      "STEP_STARTED",
      "CUSTOM",
      "TEXT_MESSAGE_START",
      "TEXT_MESSAGE_CONTENT",
      "CUSTOM",
      "FOO",
      "CUSTOM",
      "RUN_FINISHED",
    ]);
    expect(frames.map((frame) => frame.event?.name ?? null)).toEqual([
      null,
      null,
      null,
      "colorfly.runStats",
      null,
      null,
      "colorfly.future",
      null,
      "colorfly.runStats",
      null,
    ]);
  });

  it("TC-API-074: records the size in bytes of each frame, multi-byte text included", async () => {
    const frames = await record(script, 5);
    const expected = script.map((frame) =>
      new TextEncoder().encode("raw" in frame ? `${String(frame.raw)}\n\n` : `data: ${JSON.stringify(frame)}\n\n`).length,
    );

    expect(frames.map((frame) => frame.bytes)).toEqual(expected);
  });

  it("TC-API-074: records the time since the request started", async () => {
    // One clock reading per frame, in milliseconds since the start (0).
    const frames = await record(script.slice(1, 4), 0, [120.4, 250.6, 980]);

    expect(frames.map((frame) => frame.atMs)).toEqual([120, 251, 980]);
  });

  it("TC-API-074: checks CUSTOM values against the bundled contract and names the failing path", async () => {
    const frames = await record(script, 0);
    const broken = frames[3]!;
    const valid = frames[8]!;

    expect(broken.schema.result).toBe("fail");
    expect(broken.schema.path).toMatch(/^\//);
    expect(valid.schema).toEqual({ result: "pass" });
    // Events without a schema of their own are not checked.
    expect(frames[1]!.schema.result).toBe("none");
  });

  it("TC-API-079: marks an unknown CUSTOM name and an unknown event type as unknown", async () => {
    const frames = await record(script, 0);

    expect(frames.filter((frame) => !frame.known).map((frame) => frame.event?.name ?? frame.event?.type)).toEqual([
      "colorfly.future",
      "FOO",
    ]);
  });

  it("TC-API-074: times RUN_STARTED, first visible content (DR-0107) and the terminal event", () => {
    const at = (atMs: number, event: Record<string, unknown>): Frame => ({
      index: 0,
      atMs,
      bytes: 1,
      data: JSON.stringify(event),
      event: event as Frame["event"],
      kind: "event",
      known: true,
      schema: { result: "none" },
    });

    expect(
      readTimings([
        at(40, { type: "RUN_STARTED" }),
        at(90, { type: "STEP_STARTED", stepName: "understanding" }),
        at(300, { type: "CUSTOM", name: "colorfly.runStats", value: {} }),
        at(700, { type: "CUSTOM", name: "colorfly.interpretation", value: {} }),
        at(900, { type: "TEXT_MESSAGE_CONTENT", delta: "x" }),
        at(1500, { type: "RUN_FINISHED" }),
      ]),
    ).toEqual({ runStarted: 40, firstContent: 700, total: 1500 });

    expect(readTimings([at(10, { type: "RUN_STARTED" }), at(60, { type: "RUN_ERROR", code: "SCOPE_UNRESOLVED" })])).toEqual(
      { runStarted: 10, firstContent: 60, total: 60 },
    );
    expect(readTimings([at(10, { type: "RUN_STARTED" })])).toEqual({ runStarted: 10, firstContent: null, total: null });
  });

  it("TC-API-074: exports the events as NDJSON, without heartbeats", async () => {
    const frames = await record(script, 0);
    const lines = toNdjson(frames).trimEnd().split("\n");

    expect(lines).toHaveLength(script.length - 1);
    expect(JSON.parse(lines[0]!)).toEqual(script[1]);
  });
});

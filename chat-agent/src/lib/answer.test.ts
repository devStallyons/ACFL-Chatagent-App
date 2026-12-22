import { describe, expect, it } from "vitest";
import type { Message } from "../data/types";
import { applyEvent, endAnswer, newAnswer } from "./answer";

function run(...events: Record<string, unknown>[]): Message {
  return events.reduce<Message>((answer, event) => applyEvent(answer, event as never), newAnswer("run-1"));
}

const custom = (name: string, value: unknown) => ({ type: "CUSTOM", name, value });

describe("applyEvent", () => {
  it("joins the text deltas of one message", () => {
    const answer = run(
      { type: "RUN_STARTED" },
      { type: "TEXT_MESSAGE_START", messageId: "t1", role: "assistant" },
      { type: "TEXT_MESSAGE_CONTENT", messageId: "t1", delta: "Net sales " },
      { type: "TEXT_MESSAGE_CONTENT", messageId: "t1", delta: "rose 8%." },
      { type: "TEXT_MESSAGE_END", messageId: "t1" },
    );
    expect(answer.blocks).toEqual([{ kind: "text", messageId: "t1", text: "Net sales rose 8%." }]);
    expect(answer.streaming).toBe(true);
  });

  it("shows the step the agent is on and clears it after", () => {
    const working = run({ type: "STEP_STARTED", stepName: "query_data" });
    expect(working.step).toBe("Query data");
    expect(applyEvent(working, { type: "STEP_FINISHED", stepName: "query_data" }).step).toBeNull();
  });

  it("says in plain words what the agent is doing at each of its steps", () => {
    expect(run({ type: "STEP_STARTED", stepName: "understanding" }).step).toBe("Understanding your question");
    expect(run({ type: "STEP_STARTED", stepName: "querying" }).step).toBe("Fetching the figures");
    expect(run({ type: "STEP_STARTED", stepName: "composing" }).step).toBe("Writing the answer");
    expect(run({ type: "STEP_STARTED", stepName: "exporting" }).step).toBe("Preparing the file");
  });

  it("formats a table: Indian grouping, money scale in the header, dates", () => {
    const answer = run(
      custom("colorfly.table", {
        resultHandle: "r1",
        title: "Net sales by region",
        columns: [
          { name: "region", label: "Region", type: "string", format: "text", unit: null, masked: false, role: "dimension" },
          { name: "month", label: "Month", type: "month", format: "month", unit: null, masked: false, role: "dimension" },
          {
            name: "net",
            label: "Net sales",
            type: "decimal",
            format: "currency_inr",
            unit: "INR",
            displayScale: "Cr",
            masked: false,
            role: "measure",
          },
          { name: "qty", label: "Qty", type: "integer", format: "integer", unit: null, masked: false, role: "measure" },
        ],
        rows: [
          ["North", "2026-11", 16_400_000, 1234567],
          ["South", "2026-11", null, 12],
        ],
        totalRows: 2,
        truncated: false,
        page: { offset: 0, size: 2, hasMore: false },
      }),
    );

    expect(answer.blocks).toEqual([
      {
        kind: "table",
        caption: "Net sales by region",
        columns: ["Region", "Month", "Net sales (₹ Cr)", "Qty"],
        numeric: [false, false, true, true],
        rows: [
          ["North", "Nov 2026", "1.64", "12,34,567"],
          ["South", "Nov 2026", "-", "12"],
        ],
      },
    ]);
  });

  it("says when a table shows only part of the rows", () => {
    const answer = run(
      custom("colorfly.table", {
        title: "Dealers",
        columns: [{ name: "d", label: "Dealer", type: "string", format: "text", unit: null, masked: false }],
        rows: [["A"], ["B"]],
        totalRows: 250,
        truncated: true,
        page: { offset: 0, size: 2, hasMore: true },
      }),
    );
    expect(answer.blocks[1]).toEqual({ kind: "note", level: "info", text: "Showing 2 of 250 rows." });
  });

  it("shows a one-row table of measures as figures", () => {
    const answer = run(
      custom("colorfly.table", {
        title: "Last month",
        columns: [
          { name: "net", label: "Net sales", type: "decimal", format: "currency_inr", unit: "INR", displayScale: "lakh", masked: false, role: "measure" },
          { name: "share", label: "Growth", type: "decimal", format: "percent", decimals: 1, unit: null, masked: false, role: "measure" },
        ],
        rows: [[4_820_000, 0.084]],
        totalRows: 1,
        truncated: false,
        page: { offset: 0, size: 1, hasMore: false },
      }),
    );
    expect(answer.blocks).toEqual([
      {
        kind: "figures",
        items: [
          { label: "Net sales (₹ lakh)", value: "48.20" },
          { label: "Growth", value: "8.4%" },
        ],
      },
    ]);
  });

  it("draws the first series of a chart as bars", () => {
    const answer = run(
      custom("colorfly.chart", {
        chartId: "c1",
        kind: "bar",
        title: "Sales by month",
        x: { field: "m", label: "Month", type: "month", values: ["2026-10", "2026-11"] },
        y: [{ field: "net", label: "Net sales", format: "currency_inr", unit: "INR", displayScale: "Cr" }],
        series: [{ key: "s1", label: "Net sales", yField: "net", data: [20_000_000, 40_000_000] }],
        altText: "Net sales doubled from October to November.",
      }),
    );
    expect(answer.blocks).toEqual([
      {
        kind: "bars",
        caption: "Sales by month (₹ Cr)",
        alt: "Net sales doubled from October to November.",
        items: [
          { label: "Oct 2026", value: "2.00", share: 50 },
          { label: "Nov 2026", value: "4.00", share: 100 },
        ],
      },
    ]);
  });

  it("keeps the interpretation with the newest data date", () => {
    const answer = run(
      custom("colorfly.interpretation", {
        text: "Net sales of your area, November 2026",
        tier: 1,
        tierLabel: "Report",
        dataAsOf: [
          { dataset: "sales", asOf: "2026-12-14" },
          { dataset: "stock", asOf: "2026-12-15" },
          { dataset: "targets", asOf: null },
        ],
      }),
    );
    expect(answer.blocks).toEqual([{ kind: "interpretation", text: "Net sales of your area, November 2026", asOf: "2026-12-15" }]);
  });

  it("turns notices, clarifications and files into blocks", () => {
    const answer = run(
      custom("colorfly.notice", { level: "warning", code: "TRUNCATED", text: "Only the first 5,000 rows were read." }),
      custom("colorfly.clarification", {
        clarificationId: "q1",
        messageId: "m1",
        question: "Which month?",
        options: [
          { id: "o1", label: "November" },
          { id: "o2", label: "December" },
        ],
        allowFreeText: true,
      }),
      custom("colorfly.file", { fileId: "f1", format: "xlsx", fileName: "sales.xlsx", sizeBytes: 2048, rowCount: 40, expiresAt: "2026-12-16T00:00:00Z" }),
    );
    expect(answer.blocks).toEqual([
      { kind: "note", level: "warning", text: "Only the first 5,000 rows were read." },
      {
        kind: "clarification",
        clarificationId: "q1",
        question: "Which month?",
        options: [
          { id: "o1", label: "November" },
          { id: "o2", label: "December" },
        ],
        allowFreeText: true,
        answered: false,
      },
      { kind: "file", fileId: "f1", fileName: "sales.xlsx", detail: "XLSX · 2.0 KB · 40 rows", expired: false },
    ]);
  });

  it("ignores events it does not know and malformed values", () => {
    const answer = run(
      { type: "SOMETHING_NEW" },
      custom("colorfly.runStats", { llmCalls: 2 }),
      custom("colorfly.table", "not an object"),
      custom("colorfly.notice", { level: "info" }),
    );
    expect(answer.blocks).toEqual([]);
  });

  it("ends with RUN_FINISHED and allows feedback", () => {
    const answer = run({ type: "TEXT_MESSAGE_CONTENT", messageId: "t1", delta: "Done." }, { type: "RUN_FINISHED", result: {} });
    expect(answer.streaming).toBe(false);
    expect(answer.finished).toBe(true);
  });

  it("ends with RUN_ERROR and shows its message", () => {
    const answer = run({ type: "RUN_ERROR", code: "SCOPE_EMPTY", message: "No dealers are assigned to you." });
    expect(answer.streaming).toBe(false);
    expect(answer.finished).toBeFalsy();
    expect(answer.blocks).toEqual([{ kind: "error", text: "No dealers are assigned to you." }]);
  });

  it("shows nothing that arrives after the end", () => {
    const answer = run({ type: "RUN_FINISHED" }, { type: "TEXT_MESSAGE_CONTENT", messageId: "t1", delta: "late" });
    expect(answer.blocks).toEqual([]);
  });
});

describe("endAnswer", () => {
  it("adds a note to an answer that was still on its way", () => {
    const answer = endAnswer(run({ type: "TEXT_MESSAGE_CONTENT", messageId: "t1", delta: "Half" }), "Stopped.");
    expect(answer.streaming).toBe(false);
    expect(answer.blocks.at(-1)).toEqual({ kind: "note", level: "info", text: "Stopped." });
  });

  it("leaves a finished answer alone", () => {
    const finished = run({ type: "RUN_FINISHED" });
    expect(endAnswer(finished, "Stopped.")).toBe(finished);
  });

  it("shows a proposed send as a card to approve", () => {
    const answer = run(
      custom("colorfly.confirmation", {
        confirmationId: "cf_01HZX4Q3V8W2M5N7P9R1S3T5V7",
        kind: "delivery",
        summary: "Send Top models as xlsx to +91******1234 on WhatsApp?",
        details: { channel: "whatsapp", recipientMasked: "+91******1234", format: "xlsx", fileName: "Top_models.xlsx", mode: "document" },
        expiresAt: "2026-12-16T10:15:00Z",
      }),
    );
    expect(answer.blocks).toEqual([
      {
        kind: "confirmation",
        confirmationId: "cf_01HZX4Q3V8W2M5N7P9R1S3T5V7",
        summary: "Send Top models as xlsx to +91******1234 on WhatsApp?",
        channel: "WhatsApp",
        recipient: "+91******1234",
        detail: "XLSX · Top_models.xlsx",
        expiresAt: "2026-12-16T10:15:00Z",
      },
    ]);
  });

  it("leaves out a card whose id is not a confirmation id", () => {
    const answer = run(
      custom("colorfly.confirmation", { confirmationId: "../admin", summary: "Send?", details: {}, expiresAt: "2026-12-16T10:15:00Z" }),
    );
    expect(answer.blocks).toEqual([]);
  });
});

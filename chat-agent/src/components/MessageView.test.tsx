import { act, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Block, Message } from "../data/types";
import { MessageView } from "./MessageView";

const words = "Net sales this month are 4,20,000 across 12 dealers, up 8% on last month.";
const text: Block = { kind: "text", messageId: "t1", text: words };
const table: Block = { kind: "table", caption: "Sales by dealer", columns: ["Dealer"], numeric: [false], rows: [["D1"]] };

function answer(change: Partial<Message>): Message {
  return { id: "a-run-1", role: "assistant", blocks: [], time: "10:00", runId: "run-1", ...change };
}

describe("MessageView", () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("says what the agent is doing while nothing has arrived yet", () => {
    render(<MessageView message={answer({ streaming: true, step: "Fetching the figures" })} />);
    expect(screen.getByRole("status").textContent).toContain("Fetching the figures");
  });

  it("types a live answer out word by word and shows the table after the text", () => {
    const view = render(<MessageView message={answer({ streaming: true })} />);
    view.rerender(<MessageView message={answer({ streaming: false, finished: true, blocks: [text, table] })} />);

    expect(screen.getByLabelText("Assistant said").textContent).not.toContain(words);
    expect(screen.queryByRole("table")).toBeNull();
    expect(screen.queryByRole("button", { name: "Copy answer" })).toBeNull();

    act(() => {
      vi.advanceTimersByTime(3000);
    });

    expect(screen.getByLabelText("Assistant said").textContent).toContain(words);
    expect(screen.getByRole("table")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Copy answer" })).toBeTruthy();
  });

  it("shows an answer from the history at once", () => {
    render(<MessageView message={answer({ streaming: false, finished: true, blocks: [text, table] })} />);
    expect(screen.getByLabelText("Assistant said").textContent).toContain(words);
    expect(screen.getByRole("table")).toBeTruthy();
  });

  it("shows a live answer at once when the reader asked for less motion", () => {
    const matchMedia = vi.fn().mockReturnValue({ matches: true });
    vi.stubGlobal("matchMedia", matchMedia);
    try {
      const view = render(<MessageView message={answer({ streaming: true })} />);
      view.rerender(<MessageView message={answer({ streaming: false, finished: true, blocks: [text] })} />);
      expect(screen.getByLabelText("Assistant said").textContent).toContain(words);
      expect(matchMedia).toHaveBeenCalledWith("(prefers-reduced-motion: reduce)");
    } finally {
      vi.unstubAllGlobals();
    }
  });
});

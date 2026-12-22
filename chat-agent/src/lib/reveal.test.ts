import { describe, expect, it } from "vitest";
import type { Block } from "../data/types";
import { revealBlocks, revealStep, unitsOf } from "./reveal";

const text = (value: string): Block => ({ kind: "text", messageId: "t1", text: value });
const table: Block = { kind: "table", caption: "Sales", columns: ["Dealer"], numeric: [false], rows: [["D1"]] };

describe("revealBlocks", () => {
  it("shows the text word by word and keeps the spaces with the words", () => {
    const blocks = [text("Net sales rose 8%.")];
    expect(revealBlocks(blocks, 0)).toEqual([]);
    expect(revealBlocks(blocks, 2)).toEqual([text("Net sales ")]);
    expect(revealBlocks(blocks, 4)).toEqual([text("Net sales rose 8%.")]);
  });

  it("holds back a table until the text before it has been typed", () => {
    const blocks = [text("Two dealers."), table];
    expect(revealBlocks(blocks, 1)).toEqual([text("Two ")]);
    expect(revealBlocks(blocks, 2)).toEqual([text("Two dealers.")]);
    expect(revealBlocks(blocks, 3)).toEqual([text("Two dealers."), table]);
  });

  it("types Hindi by whole words, never splitting a letter from its vowel sign", () => {
    const blocks = [text("इस महीने बिक्री बढ़ी")];
    expect(revealBlocks(blocks, 2)).toEqual([text("इस महीने ")]);
  });

  it("keeps line breaks and leading spaces", () => {
    const blocks = [text("  First line.\nSecond line.")];
    expect(unitsOf(blocks)).toBe(4);
    expect(revealBlocks(blocks, 2)).toEqual([text("  First line.\n")]);
    expect(revealBlocks(blocks, 4)).toEqual(blocks);
  });

  it("counts a text block with no words as one step", () => {
    expect(unitsOf([text(""), table])).toBe(2);
    expect(revealBlocks([text(""), table], 1)).toEqual([text("")]);
  });
});

describe("revealStep", () => {
  it("types at least one word at a time", () => {
    expect(revealStep(1)).toBe(1);
    expect(revealStep(0)).toBe(0);
  });

  it("speeds up so a long backlog is typed within about a second and a half", () => {
    const backlog = 600;
    let left = backlog;
    let ticks = 0;
    while (left > 0) {
      left -= revealStep(left);
      ticks++;
    }
    expect(ticks).toBeLessThanOrEqual(60);
  });
});

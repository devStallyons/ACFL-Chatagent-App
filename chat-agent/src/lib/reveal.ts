// Types a live answer out word by word. The agent sends the checked answer text in one burst (it must pass the number
// check before anyone sees it, DR-0107), so the typing happens here. A word is a run of non-space characters with the
// spaces around it, which also keeps a Devanagari letter with its vowel signs. Any other block (a table, a chart, a
// note) counts as one step and appears only when the text before it has been typed.
import type { Block } from "../data/types";

const word = /\s*\S+\s*/gu;

function wordsOf(value: string): string[] {
  return value.match(word) ?? [];
}

function unitsOfBlock(block: Block): number {
  return block.kind === "text" ? Math.max(1, wordsOf(block.text).length) : 1;
}

/** How many steps it takes to show every block. */
export function unitsOf(blocks: Block[]): number {
  return blocks.reduce((sum, block) => sum + unitsOfBlock(block), 0);
}

/** The blocks as they look after `shown` steps; a text block that is being typed is cut after a whole word. */
export function revealBlocks(blocks: Block[], shown: number): Block[] {
  const visible: Block[] = [];
  let left = shown;
  for (const block of blocks) {
    if (left <= 0) {
      break;
    }
    const units = unitsOfBlock(block);
    if (block.kind === "text" && left < units) {
      visible.push({ ...block, text: wordsOf(block.text).slice(0, left).join("") });
      break;
    }
    visible.push(block);
    left -= units;
  }
  return visible;
}

/** How many words to add on the next tick: one at a time, faster while much is still waiting. */
export function revealStep(backlog: number): number {
  return backlog <= 0 ? 0 : Math.max(1, Math.ceil(backlog / 12));
}

/** Milliseconds between two ticks. */
export const revealTickMs = 30;

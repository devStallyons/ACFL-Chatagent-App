import { customName, isTerminal, type Frame } from "./frames";

export interface OrderIssue {
  frame: number;
  message: string;
}

/** Order of the content parts in E03 section 5.4. Notices have no fixed place and are not listed. */
const CONTENT_RANK: Record<string, number> = {
  "colorfly.interpretation": 1,
  TEXT: 2,
  "colorfly.clarification": 3,
  "colorfly.table": 3,
  "colorfly.chart": 4,
  "colorfly.file": 5,
  "colorfly.confirmation": 5,
  STATE_SNAPSHOT: 6,
  "colorfly.runStats": 7,
};

/** Parts of a data answer, which belong to the composing step. */
const COMPOSED = new Set(["colorfly.interpretation", "colorfly.table", "colorfly.chart", "colorfly.file"]);

/** Reports every event that breaks the order rule, with the number of its frame. */
export function checkOrder(frames: Frame[]): OrderIssue[] {
  const issues: OrderIssue[] = [];
  const openTexts = new Set<unknown>();
  let openStep: unknown = null;
  let started = false;
  let ended = false;
  let rank = 0;
  let previousType = "";

  for (const { event, index } of frames) {
    if (!event) {
      continue;
    }

    const report = (message: string) => issues.push({ frame: index, message });
    const part = event.type === "TEXT_MESSAGE_START" ? "TEXT" : (customName(event) ?? event.type);

    if (ended) {
      report(`${part} after the terminal event`);
      continue;
    }

    if (!started && event.type !== "RUN_STARTED") {
      report(`${part} before RUN_STARTED`);
    }

    switch (event.type) {
      case "RUN_STARTED":
        if (started) {
          report("second RUN_STARTED");
        }
        started = true;
        break;
      case "STEP_STARTED":
        if (openStep !== null) {
          report(`step ${String(event.stepName)} starts inside step ${String(openStep)}`);
        }
        openStep = event.stepName;
        break;
      case "STEP_FINISHED":
        if (openStep !== event.stepName) {
          report(`step ${String(event.stepName)} finishes but is not open`);
        }
        openStep = null;
        break;
      case "TEXT_MESSAGE_START":
        openTexts.add(event.messageId);
        break;
      case "TEXT_MESSAGE_CONTENT":
        if (!openTexts.has(event.messageId)) {
          report("text content without TEXT_MESSAGE_START");
        }
        break;
      case "TEXT_MESSAGE_END":
        if (!openTexts.delete(event.messageId)) {
          report("TEXT_MESSAGE_END without TEXT_MESSAGE_START");
        }
        break;
      case "MESSAGES_SNAPSHOT":
        if (previousType !== "RUN_STARTED") {
          report("MESSAGES_SNAPSHOT must follow RUN_STARTED");
        }
        break;
      case "RUN_FINISHED":
        if (openStep !== null) {
          report(`step ${String(openStep)} is still open`);
        }
        if (openTexts.size > 0) {
          report("a text message is still open");
        }
        break;
      default:
        break;
    }

    const partRank = CONTENT_RANK[part];
    if (partRank !== undefined) {
      if (partRank < rank) {
        report(`${part === "TEXT" ? "narrative text" : part} comes too late in the answer`);
      }
      rank = Math.max(rank, partRank);
    }

    if (COMPOSED.has(part) && openStep !== "composing") {
      report(`${part} outside the composing step`);
    }

    ended = isTerminal(event);
    previousType = event.type;
  }

  return issues;
}

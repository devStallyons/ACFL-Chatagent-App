// Turns the agent's AG-UI events into the blocks of one answer. The stream is not trusted: every field is checked
// where it is used, and anything unknown or malformed is left out.
import type { Bar, Block, ClarificationOption, Figure, Message } from "../data/types";
import { formatBytes, formatDate, formatMonth, formatNumber, formatValue, unitOf, type CellValue } from "./format";

/** One AG-UI event as it arrived. */
export interface WireEvent {
  type: string;
  [field: string]: unknown;
}

type Json = Record<string, unknown>;

const isObject = (value: unknown): value is Json => typeof value === "object" && value !== null && !Array.isArray(value);
const text = (value: unknown): string => (typeof value === "string" ? value : "");
const list = (value: unknown): unknown[] => (Array.isArray(value) ? value : []);

export function clock(): string {
  return new Date().toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
}

/** An empty answer, waiting for its first event. */
export function newAnswer(runId: string): Message {
  return { id: `a-${runId}`, role: "assistant", blocks: [], time: clock(), streaming: true, step: null, runId };
}

export function applyEvent(answer: Message, event: WireEvent): Message {
  if (!answer.streaming) {
    return answer;
  }

  switch (event.type) {
    case "STEP_STARTED":
      return { ...answer, step: stepLabel(text(event.stepName)) };
    case "STEP_FINISHED":
      return { ...answer, step: null };
    case "TEXT_MESSAGE_START":
      return { ...answer, blocks: [...answer.blocks, { kind: "text", messageId: text(event.messageId), text: "" }] };
    case "TEXT_MESSAGE_CONTENT":
      return { ...answer, blocks: appendText(answer.blocks, text(event.messageId), text(event.delta)) };
    case "CUSTOM": {
      const blocks = isObject(event.value) ? customBlocks(text(event.name), event.value) : [];
      return blocks.length > 0 ? { ...answer, blocks: [...answer.blocks, ...blocks] } : answer;
    }
    case "RUN_FINISHED":
      return { ...answer, streaming: false, finished: true, step: null };
    case "RUN_ERROR":
      return {
        ...answer,
        streaming: false,
        step: null,
        blocks: [...answer.blocks, { kind: "error", text: text(event.message) || `The answer failed (${text(event.code) || "unknown error"}).` }],
      };
    default:
      return answer;
  }
}

/** Ends an answer whose stream stopped without RUN_FINISHED or RUN_ERROR, and says why. */
export function endAnswer(answer: Message, reason: string): Message {
  return answer.streaming
    ? { ...answer, streaming: false, step: null, blocks: [...answer.blocks, { kind: "note", level: "info", text: reason }] }
    : answer;
}

/** The agent's steps (its RunStep names) in plain words. */
const stepLabels: Record<string, string> = {
  understanding: "Understanding your question",
  querying: "Fetching the figures",
  composing: "Writing the answer",
  exporting: "Preparing the file",
};

/** A known step gets its plain words; any other name, such as query_data, becomes "Query data". */
function stepLabel(name: string): string {
  const known = Object.hasOwn(stepLabels, name) ? stepLabels[name] : undefined;
  if (known) {
    return known;
  }
  const words = name.replace(/[_-]+/g, " ").trim();
  return words ? words[0]!.toUpperCase() + words.slice(1) : "Working";
}

function appendText(blocks: Block[], messageId: string, delta: string): Block[] {
  const index = blocks.findIndex((block) => block.kind === "text" && block.messageId === messageId);
  if (index < 0) {
    return [...blocks, { kind: "text", messageId, text: delta }];
  }
  return blocks.map((block, i) => (i === index && block.kind === "text" ? { ...block, text: block.text + delta } : block));
}

function customBlocks(name: string, value: Json): Block[] {
  switch (name) {
    case "colorfly.interpretation":
      return text(value.text) ? [{ kind: "interpretation", text: text(value.text), asOf: newestAsOf(value.dataAsOf) }] : [];
    case "colorfly.table":
      return tableBlocks(value);
    case "colorfly.chart": {
      const bars = chartBlock(value);
      return bars ? [bars] : [];
    }
    case "colorfly.notice":
      return text(value.text) ? [{ kind: "note", level: value.level === "warning" ? "warning" : "info", text: text(value.text) }] : [];
    case "colorfly.clarification": {
      const options: ClarificationOption[] = list(value.options)
        .filter(isObject)
        .map((option) => ({ id: text(option.id), label: text(option.label) }))
        .filter((option) => option.id && option.label);
      return text(value.clarificationId) && text(value.question)
        ? [
            {
              kind: "clarification",
              clarificationId: text(value.clarificationId),
              question: text(value.question),
              options,
              allowFreeText: value.allowFreeText === true,
              answered: false,
            },
          ]
        : [];
    }
    case "colorfly.file": {
      if (!text(value.fileId) || !text(value.fileName)) {
        return [];
      }
      const parts = [text(value.format).toUpperCase(), typeof value.sizeBytes === "number" ? formatBytes(value.sizeBytes) : ""];
      if (typeof value.rowCount === "number") {
        parts.push(`${formatNumber(value.rowCount)} rows`);
      }
      return [
        {
          kind: "file",
          fileId: text(value.fileId),
          fileName: text(value.fileName),
          detail: parts.filter(Boolean).join(" · "),
          expired: value.expired === true,
        },
      ];
    }
    case "colorfly.confirmation": {
      const details = isObject(value.details) ? value.details : {};
      if (!/^cf_[0-9A-Z]{26}$/.test(text(value.confirmationId)) || !text(value.summary) || !text(value.expiresAt)) {
        return [];
      }
      const channel = text(details.channel);
      return [
        {
          kind: "confirmation",
          confirmationId: text(value.confirmationId),
          summary: text(value.summary),
          channel: channel === "whatsapp" ? "WhatsApp" : channel === "email" ? "Email" : channel,
          recipient: text(details.recipientMasked),
          detail: [text(details.format).toUpperCase(), text(details.fileName)].filter(Boolean).join(" · "),
          expiresAt: text(value.expiresAt),
        },
      ];
    }
    default:
      // runStats and names added later are not shown here.
      return [];
  }
}

function newestAsOf(value: unknown): string | null {
  const dates = list(value)
    .filter(isObject)
    .map((entry) => text(entry.asOf))
    .filter(Boolean)
    .sort();
  return dates.at(-1) ?? null;
}

interface Column {
  label: string;
  type: string;
  format: string;
  decimals?: number;
  unit: string | null;
  displayScale: string | null;
  role?: string;
}

function readColumn(value: Json): Column {
  return {
    label: text(value.label) || text(value.name),
    type: text(value.type),
    format: text(value.format),
    ...(typeof value.decimals === "number" ? { decimals: value.decimals } : {}),
    unit: typeof value.unit === "string" ? value.unit : null,
    displayScale: typeof value.displayScale === "string" ? value.displayScale : null,
    ...(typeof value.role === "string" ? { role: value.role } : {}),
  };
}

const header = (column: Column): string => {
  const unit = unitOf(column);
  return unit ? `${column.label} (${unit})` : column.label;
};

const isNumeric = (column: Column): boolean =>
  ["integer", "decimal"].includes(column.type) || ["integer", "decimal", "currency_inr", "percent"].includes(column.format);

function tableBlocks(value: Json): Block[] {
  const columns = list(value.columns).filter(isObject).map(readColumn);
  if (columns.length === 0) {
    return [];
  }

  const rows = list(value.rows)
    .filter(Array.isArray)
    .map((row) => columns.map((column, i) => formatValue(row[i] as CellValue | undefined, column)));
  const title = text(value.title);

  // One row of measures reads better as figures, e.g. "total sales last month".
  if (rows.length === 1 && columns.length <= 6 && columns.some((c) => c.role === "measure")) {
    const figures: Figure[] = columns.map((column, i) => ({ label: header(column), value: rows[0]![i]! }));
    return [{ kind: "figures", items: figures }];
  }

  const blocks: Block[] = [
    { kind: "table", caption: title, columns: columns.map(header), numeric: columns.map(isNumeric), rows },
  ];
  const total = typeof value.totalRows === "number" ? value.totalRows : rows.length;
  if (value.truncated === true || total > rows.length) {
    blocks.push({ kind: "note", level: "info", text: `Showing ${formatNumber(rows.length)} of ${formatNumber(total)} rows.` });
  }
  return blocks;
}

function chartBlock(value: Json): Block | null {
  const series = list(value.series).filter(isObject);
  const first = series[0];
  const x = isObject(value.x) ? value.x : null;
  if (!first || !x) {
    return null;
  }

  const measures = list(value.y).filter(isObject);
  const measure = measures.find((m) => m.field === first.yField) ?? measures[0] ?? {};
  const column = readColumn(measure);
  const labels = list(x.values).map((label) => {
    const raw = text(label);
    return x.type === "month" ? formatMonth(raw) : x.type === "date" ? formatDate(raw) : raw;
  });
  const data = list(first.data).map((v) => (typeof v === "number" ? v : null));
  const largest = Math.max(0, ...data.map((v) => Math.abs(v ?? 0)));

  const items: Bar[] = labels.map((label, i) => {
    const v = data[i] ?? null;
    return {
      label,
      value: formatValue(v, column),
      share: largest > 0 && v !== null ? Math.round((Math.abs(v) / largest) * 1000) / 10 : 0,
    };
  });
  if (items.length === 0) {
    return null;
  }

  const unit = unitOf(column);
  const title = text(value.title) || column.label;
  const caption = [title, series.length > 1 ? `: ${text(first.label)}` : "", unit ? ` (${unit})` : ""].join("");
  return { kind: "bars", caption, alt: text(value.altText), items };
}

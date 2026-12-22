// The user's earlier chats, as the agent keeps them (FSD E03 §3.4, §5.7): list, replay and delete through the relay.
// Replayed parts go through the same renderer as live events, so an old answer looks like it did.
import type { Block, Message } from "../data/types";
import { problemOf } from "./agent";
import { applyEvent, newAnswer } from "./answer";
import { formatDateTime } from "./format";
import { RelayError } from "./relay";

/** One chat in the list. */
export interface ThreadSummary {
  id: string;
  title: string;
  /** ISO time of the last question or answer. */
  lastActivityAt: string;
}

export interface ThreadPage {
  threads: ThreadSummary[];
  /** Null on the last page. */
  nextCursor: string | null;
}

/** A message as the agent stores it. */
export interface StoredMessage {
  messageId: string;
  runId: string;
  role: "user" | "assistant";
  createdAt: string;
  status: "complete" | "cancelled" | "error";
  parts: StoredPart[];
}

type StoredPart = { type: "text"; text: string } | { type: "custom"; name: string; value: unknown };

const pageSize = 50;
const messagePageSize = 100;
/** A chat longer than this many messages shows its newest ones only. */
const maxMessages = 500;

const isObject = (value: unknown): value is Record<string, unknown> => typeof value === "object" && value !== null && !Array.isArray(value);
const text = (value: unknown): string => (typeof value === "string" ? value : "");

async function getJson(url: string, init?: RequestInit): Promise<unknown> {
  let response: Response;
  try {
    response = await fetch(url, { cache: "no-store", ...init });
  } catch {
    throw new RelayError(0, "RELAY_UNREACHABLE", "The agent cannot be reached right now. Try again in a moment.");
  }
  if (!response.ok) {
    throw await problemOf(response);
  }
  return response.status === 204 ? null : response.json().catch(() => null);
}

/** One page of the user's chats, the latest activity first. */
export async function listThreads(cursor?: string | null): Promise<ThreadPage> {
  const body = await getJson(`/relay/v1/threads?limit=${pageSize}${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ""}`);
  const items = isObject(body) && Array.isArray(body.items) ? body.items : [];
  return {
    threads: items.filter(isObject).flatMap((item) =>
      text(item.threadId) ? [{ id: text(item.threadId), title: text(item.title) || "Untitled chat", lastActivityAt: text(item.lastActivityAt) }] : [],
    ),
    nextCursor: isObject(body) && typeof body.nextCursor === "string" && body.nextCursor ? body.nextCursor : null,
  };
}

/** All messages of a chat (up to the newest 500), oldest first, ready to show. */
export async function loadThread(threadId: string): Promise<Message[]> {
  const stored: StoredMessage[] = [];
  let cursor: string | null = null;
  do {
    const url: string = `/relay/v1/threads/${encodeURIComponent(threadId)}/messages?limit=${messagePageSize}${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ""}`;
    const body = await getJson(url);
    if (isObject(body) && Array.isArray(body.items)) {
      stored.push(...(body.items as StoredMessage[]));
    }
    cursor = isObject(body) && typeof body.nextCursor === "string" && body.nextCursor ? body.nextCursor : null;
  } while (cursor && stored.length < maxMessages);
  return toMessages(stored);
}

/** Deletes a chat at the agent. A chat that is already gone counts as deleted. */
export async function deleteThread(threadId: string): Promise<void> {
  try {
    await getJson(`/relay/v1/threads/${encodeURIComponent(threadId)}`, { method: "DELETE" });
  } catch (error) {
    if (!(error instanceof RelayError && error.status === 404)) {
      throw error;
    }
  }
}

/** Stored messages (newest first, as the agent sends them) become chat messages, oldest first. */
export function toMessages(stored: readonly StoredMessage[]): Message[] {
  const messages = [...stored]
    .filter((m) => isObject(m) && (m.role === "user" || m.role === "assistant"))
    .reverse()
    .map((m) => (m.role === "user" ? question(m) : answer(m)));

  // A clarification that a later question followed has been answered.
  let laterQuestion = false;
  for (let i = messages.length - 1; i >= 0; i--) {
    const message = messages[i]!;
    if (message.role === "user") {
      laterQuestion = true;
    } else if (laterQuestion) {
      messages[i] = { ...message, blocks: message.blocks.map((b): Block => (b.kind === "clarification" ? { ...b, answered: true } : b)) };
    }
  }
  return messages;
}

function partsOf(message: StoredMessage): Record<string, unknown>[] {
  return Array.isArray(message.parts) ? message.parts.filter(isObject) : [];
}

function question(message: StoredMessage): Message {
  const said = partsOf(message)
    .filter((p) => p.type === "text")
    .map((p) => text(p.text))
    .join("\n");
  return { id: `q-${message.messageId}`, role: "user", time: formatDateTime(message.createdAt), runId: message.runId, blocks: [{ kind: "text", text: said }] };
}

function answer(message: StoredMessage): Message {
  let result: Message = { ...newAnswer(message.runId), id: `a-${message.messageId}`, time: formatDateTime(message.createdAt) };
  partsOf(message).forEach((part, index) => {
    if (part.type === "text" && text(part.text)) {
      const messageId = `${message.messageId}-${index}`;
      result = applyEvent(result, { type: "TEXT_MESSAGE_START", messageId });
      result = applyEvent(result, { type: "TEXT_MESSAGE_CONTENT", messageId, delta: text(part.text) });
    } else if (part.type === "custom") {
      result = applyEvent(result, { type: "CUSTOM", name: text(part.name), value: part.value });
    }
  });

  switch (message.status) {
    case "complete":
      return applyEvent(result, { type: "RUN_FINISHED" });
    case "cancelled":
      return { ...result, streaming: false, step: null, blocks: [...result.blocks, { kind: "note", level: "info", text: "You stopped this answer." }] };
    default:
      return applyEvent(result, { type: "RUN_ERROR", message: "This answer failed." });
  }
}

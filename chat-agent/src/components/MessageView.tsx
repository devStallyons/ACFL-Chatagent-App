import { useEffect, useRef, useState } from "react";
import type { Block, ClarificationOption, Message } from "../data/types";
import { decideConfirmation, fileUrl, sendFeedback } from "../lib/agent";
import { RelayError } from "../lib/relay";
import { revealBlocks, revealStep, revealTickMs, unitsOf } from "../lib/reveal";
import { AlertIcon, CheckIcon, CopyIcon, DownloadIcon, FilterIcon, LogoMark, ThumbDownIcon, ThumbUpIcon } from "./Icons";

export type ClarifyHandler = (clarificationId: string, option: ClarificationOption) => void;

interface BlockProps {
  block: Block;
  last: boolean;
  streaming: boolean;
  onClarify?: ClarifyHandler | undefined;
}

function BlockView({ block, last, streaming, onClarify }: BlockProps) {
  switch (block.kind) {
    case "text":
      return (
        <p className="block-text">
          {block.text}
          {last && streaming && <span className="caret" aria-hidden="true" />}
        </p>
      );
    case "interpretation":
      return (
        <p className="block-interpretation">
          <FilterIcon width={15} height={15} />
          <span>{block.text}</span>
        </p>
      );
    case "note":
      return <p className={`block-note${block.level === "warning" ? " warning" : ""}`}>{block.text}</p>;
    case "error":
      return (
        <p className="block-error" role="alert">
          <AlertIcon width={16} height={16} />
          <span>{block.text}</span>
        </p>
      );
    case "figures":
      return (
        <dl className="figures">
          {block.items.map((item) => (
            <div key={item.label} className="figure">
              <dt>{item.label}</dt>
              <dd className="figure-value">{item.value}</dd>
            </div>
          ))}
        </dl>
      );
    case "bars":
      return (
        <figure className="bars">
          <figcaption>{block.caption}</figcaption>
          <ul aria-label={block.caption}>
            {block.items.map((bar, i) => (
              <li key={`${bar.label}-${i}`}>
                <span className="bar-label">{bar.label}</span>
                <span className="bar-track" aria-hidden="true">
                  <span className="bar-fill" style={{ width: `${bar.share}%`, animationDelay: `${Math.min(i, 12) * 50}ms` }} />
                </span>
                <span className="bar-value">{bar.value}</span>
              </li>
            ))}
          </ul>
          {block.alt && <p className="bars-alt">{block.alt}</p>}
        </figure>
      );
    case "table":
      return (
        <div className="table-wrap">
          <table>
            {block.caption && <caption>{block.caption}</caption>}
            <thead>
              <tr>
                {block.columns.map((column, i) => (
                  <th key={`${column}-${i}`} scope="col" className={block.numeric[i] ? "num" : undefined}>
                    {column}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {block.rows.map((row, r) => (
                <tr key={r}>
                  {row.map((cell, i) => (
                    <td key={i} className={block.numeric[i] ? "num" : undefined}>
                      {cell}
                    </td>
                  ))}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      );
    case "clarification":
      return (
        <div className="clarification">
          <p className="clarification-question">{block.question}</p>
          {block.options.length > 0 && (
            <ul className="clarification-options" aria-label="Answer options">
              {block.options.map((option) => (
                <li key={option.id}>
                  <button
                    type="button"
                    className="follow-up"
                    disabled={block.answered || !onClarify}
                    onClick={() => onClarify?.(block.clarificationId, option)}
                  >
                    {option.label}
                  </button>
                </li>
              ))}
            </ul>
          )}
          {block.allowFreeText && !block.answered && <p className="clarification-hint">Or type your answer below.</p>}
        </div>
      );
    case "confirmation":
      return <ConfirmationCard block={block} />;
    case "file":
      return block.expired ? (
        <p className="block-note">{block.fileName} has expired. Ask again to get a new file.</p>
      ) : (
        <a className="file-card" href={fileUrl(block.fileId)} download={block.fileName}>
          <span className="file-icon">
            <DownloadIcon />
          </span>
          <span className="file-text">
            <span className="file-name">{block.fileName}</span>
            <span className="file-detail">{block.detail}</span>
          </span>
        </a>
      );
  }
}

type ConfirmationBlock = Extract<Block, { kind: "confirmation" }>;

const secondsLeft = (expiresAt: string): number => Math.max(0, Math.floor((Date.parse(expiresAt) - Date.now()) / 1000));

/**
 * A proposed send: Approve or Reject (E03 "Confirmation cards"). The agent's answer replaces the buttons. After
 * expiresAt the buttons are disabled; a 404 means the card is somebody else's or gone.
 */
function ConfirmationCard({ block }: { block: ConfirmationBlock }) {
  const [state, setState] = useState<"open" | "saving" | "done" | "failed">("open");
  const [result, setResult] = useState("");
  const [left, setLeft] = useState(() => secondsLeft(block.expiresAt));

  useEffect(() => {
    if (state !== "open" || left === 0) {
      return;
    }
    const timer = window.setInterval(() => setLeft(secondsLeft(block.expiresAt)), 1000);
    return () => window.clearInterval(timer);
  }, [state, left, block.expiresAt]);

  async function decide(decision: "approve" | "reject") {
    setState("saving");
    try {
      const answer = await decideConfirmation(block.confirmationId, decision);
      const fallback = answer.status === "rejected" ? "Rejected. Nothing was sent." : "Approved. The report is on its way.";
      setResult(answer.message || fallback);
      setState("done");
    } catch (error) {
      const status = error instanceof RelayError ? error.status : 0;
      setResult(
        status === 404
          ? "This confirmation is not yours or no longer exists."
          : error instanceof Error && error.message
            ? error.message
            : "The decision could not be sent. Try again.",
      );
      setState(status === 404 || status === 400 ? "done" : "failed");
    }
  }

  const expired = state === "open" && left === 0;
  const countdown = `${Math.floor(left / 60)}:${String(left % 60).padStart(2, "0")}`;
  return (
    <div className="clarification confirmation">
      <p className="clarification-question">{block.summary}</p>
      <dl className="confirmation-details">
        <div>
          <dt>Channel</dt>
          <dd>{block.channel}</dd>
        </div>
        <div>
          <dt>To</dt>
          <dd>{block.recipient}</dd>
        </div>
        {block.detail && (
          <div>
            <dt>File</dt>
            <dd>{block.detail}</dd>
          </div>
        )}
      </dl>
      {state === "done" ? (
        <p className="confirmation-result" role="status">
          {result}
        </p>
      ) : (
        <>
          <div className="clarification-options">
            <button type="button" className="follow-up" disabled={expired || state === "saving"} onClick={() => void decide("approve")}>
              Approve
            </button>
            <button type="button" className="follow-up" disabled={expired || state === "saving"} onClick={() => void decide("reject")}>
              Reject
            </button>
          </div>
          <p className="clarification-hint" role={state === "failed" ? "alert" : undefined}>
            {state === "failed" ? result : expired ? "Expired, ask again." : `Nothing is sent before you approve. Expires in ${countdown}.`}
          </p>
        </>
      )}
    </div>
  );
}

function plainText(message: Message): string {
  return message.blocks
    .map((block) => {
      switch (block.kind) {
        case "text":
        case "note":
        case "error":
        case "interpretation":
          return block.text;
        case "figures":
          return block.items.map((i) => `${i.label}: ${i.value}`).join("\n");
        case "bars":
          return [block.caption, ...block.items.map((i) => `${i.label}: ${i.value}`)].join("\n");
        case "table":
          return [block.columns, ...block.rows].map((row) => row.join("\t")).join("\n");
        case "clarification":
          return block.question;
        case "confirmation":
          return block.summary;
        case "file":
          return block.fileName;
      }
    })
    .filter(Boolean)
    .join("\n\n");
}

function AssistantActions({ message }: { message: Message }) {
  const [copied, setCopied] = useState(false);
  const [rating, setRating] = useState<"up" | "down" | null>(null);
  const [feedback, setFeedback] = useState<"idle" | "saving" | "saved" | "failed">("idle");
  const timer = useRef<number | undefined>(undefined);

  useEffect(() => () => window.clearTimeout(timer.current), []);

  function copy() {
    void navigator.clipboard?.writeText(plainText(message)).catch(() => undefined);
    setCopied(true);
    window.clearTimeout(timer.current);
    timer.current = window.setTimeout(() => setCopied(false), 1500);
  }

  async function rate(next: "up" | "down") {
    if (!message.runId || next === rating) {
      return;
    }
    const before = rating;
    setRating(next);
    setFeedback("saving");
    try {
      await sendFeedback(message.runId, next);
      setFeedback("saved");
    } catch {
      setRating(before);
      setFeedback("failed");
    }
  }

  const canRate = message.finished === true && message.runId !== undefined;
  return (
    <div className="message-actions">
      <button type="button" className="icon-button small" onClick={copy} aria-label={copied ? "Copied" : "Copy answer"} title="Copy">
        {copied ? <CheckIcon /> : <CopyIcon />}
      </button>
      {canRate && (
        <>
          <button
            type="button"
            className="icon-button small"
            aria-label="Good answer"
            title="Good answer"
            aria-pressed={rating === "up"}
            disabled={feedback === "saving"}
            onClick={() => void rate("up")}
          >
            <ThumbUpIcon />
          </button>
          <button
            type="button"
            className="icon-button small"
            aria-label="Bad answer"
            title="Bad answer"
            aria-pressed={rating === "down"}
            disabled={feedback === "saving"}
            onClick={() => void rate("down")}
          >
            <ThumbDownIcon />
          </button>
        </>
      )}
      {feedback === "saved" && <span className="message-thanks">Thanks for the feedback</span>}
      {feedback === "failed" && <span className="message-thanks failed">The feedback could not be saved</span>}
      <span className="message-time">{message.time}</span>
    </div>
  );
}

export function MessageView({ message, onClarify }: { message: Message; onClarify?: ClarifyHandler | undefined }) {
  if (message.role === "user") {
    return (
      <article className="message user" aria-label="You said">
        <div className="bubble">
          {message.blocks.map((block, i) => (
            <BlockView key={i} block={block} last={false} streaming={false} />
          ))}
        </div>
        <span className="message-time">{message.time}</span>
      </article>
    );
  }

  return <AssistantMessage message={message} onClarify={onClarify} />;
}

function prefersLessMotion(): boolean {
  return typeof window.matchMedia === "function" && window.matchMedia("(prefers-reduced-motion: reduce)").matches;
}

/**
 * Types out an answer that arrives while it is on screen; an answer from the history, or any answer for a reader who
 * asked for less motion, shows at once.
 */
function useReveal(blocks: Block[], live: boolean): { visible: Block[]; typing: boolean } {
  const [animate] = useState(() => live && !prefersLessMotion());
  const [shown, setShown] = useState(0);
  const total = unitsOf(blocks);
  const done = shown >= total;

  useEffect(() => {
    if (!animate || done) {
      return undefined;
    }
    const timer = setInterval(() => setShown((now) => Math.min(total, now + revealStep(total - now))), revealTickMs);
    return () => clearInterval(timer);
  }, [animate, done, total]);

  return animate ? { visible: revealBlocks(blocks, Math.min(shown, total)), typing: !done } : { visible: blocks, typing: false };
}

function AssistantMessage({ message, onClarify }: { message: Message; onClarify?: ClarifyHandler | undefined }) {
  const { visible, typing } = useReveal(message.blocks, message.streaming === true);
  const streaming = message.streaming === true || typing;
  const waiting = streaming && !typing && (visible.length === 0 || message.step);
  return (
    <article className="message assistant" aria-label="Assistant said" aria-busy={streaming || undefined}>
      <span className={`assistant-avatar${streaming ? " thinking-avatar" : ""}`}>
        <LogoMark width={30} height={30} />
      </span>
      <div className="assistant-body">
        <span className="assistant-name">Colorfly Assistant</span>
        {visible.map((block, i) => (
          <BlockView
            key={i}
            block={block}
            last={i === visible.length - 1}
            streaming={streaming && !message.step}
            onClarify={onClarify}
          />
        ))}
        {waiting && (
          <div className="thinking" role="status">
            <span className="thinking-text">{message.step ?? "Thinking"}</span>
            <span className="typing" aria-hidden="true">
              <span />
              <span />
              <span />
            </span>
          </div>
        )}
        {!streaming && visible.length > 0 && <AssistantActions message={message} />}
      </div>
    </article>
  );
}

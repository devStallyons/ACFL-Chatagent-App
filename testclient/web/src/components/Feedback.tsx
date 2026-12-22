import { useState, type FormEvent } from "react";
import { sendFeedback, toProblem } from "../lib/relay";
import type { Identity } from "../lib/types";

type Rating = "up" | "down";

/** Thumbs up or down, and after that a comment if the user likes. Sending it again replaces the first one. */
export function Feedback({ identity, runId }: { identity: Identity; runId: string }) {
  const [rating, setRating] = useState<Rating | null>(null);
  const [comment, setComment] = useState("");
  const [state, setState] = useState<"idle" | "sending" | "commented">("idle");
  const [problem, setProblem] = useState<string | null>(null);

  async function send(next: Rating, text: string) {
    setState("sending");
    setProblem(null);
    try {
      await sendFeedback(identity, runId, next, text.trim());
      setRating(next);
      setState(text.trim() ? "commented" : "idle");
    } catch (failure) {
      setProblem(toProblem(failure).message);
      setState("idle");
    }
  }

  function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (rating) {
      void send(rating, comment);
    }
  }

  const busy = state === "sending";
  return (
    <span className="feedback">
      <Thumb way="up" label="Good answer" pressed={rating === "up"} disabled={busy} onClick={() => void send("up", comment)} />
      <Thumb way="down" label="Bad answer" pressed={rating === "down"} disabled={busy} onClick={() => void send("down", comment)} />
      {rating && state !== "commented" && (
        <form onSubmit={onSubmit}>
          <input
            type="text"
            maxLength={1000}
            value={comment}
            onChange={(event) => setComment(event.target.value)}
            aria-label="Comment on the answer"
            placeholder={rating === "down" ? "What was wrong? (optional)" : "Comment (optional)"}
          />
          <button type="submit" disabled={busy || !comment.trim()}>
            Send
          </button>
        </form>
      )}
      {state === "commented" && (
        <span className="muted" role="status">
          Thank you, the comment is saved.
        </span>
      )}
      {problem && (
        <span className="field-error" role="alert">
          Feedback not saved: {problem}
        </span>
      )}
    </span>
  );
}

function Thumb(props: { way: Rating; label: string; pressed: boolean; disabled: boolean; onClick: () => void }) {
  return (
    <button type="button" className={`thumb ${props.way}`} aria-pressed={props.pressed} disabled={props.disabled} onClick={props.onClick}>
      <svg viewBox="0 0 16 16" aria-hidden="true">
        <path d="M1.5 7h2.8v7H1.5zM4.3 7.4 7.4 1.5c1.2 0 1.9.8 1.7 2L8.6 6h4.1c1 0 1.7.9 1.5 1.8l-1 4.9c-.1.8-.8 1.3-1.5 1.3H4.3" />
      </svg>
      {props.label}
    </button>
  );
}

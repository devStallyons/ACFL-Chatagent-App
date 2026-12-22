import { useId, type Ref } from "react";
import type { Identity } from "../lib/types";

const MESSAGE_MAX = 2000;

interface Props {
  ref: Ref<HTMLTextAreaElement>;
  draft: string;
  onDraftChange: (text: string) => void;
  running: boolean;
  stopping: boolean;
  /** Why nothing can be sent now, or null. */
  blockedReason: string | null;
  /** Set when the message came from a quick pick of another role. No identity: no preset has that role. */
  suggestion: { role: string; identity: Identity | null } | null;
  onSwitchIdentity: (identity: Identity) => void;
  onSend: () => void;
  onStop: () => void;
  onOpenPicks: () => void;
}

export function Composer({
  ref,
  draft,
  onDraftChange,
  running,
  stopping,
  blockedReason,
  suggestion,
  onSwitchIdentity,
  onSend,
  onStop,
  onOpenPicks,
}: Props) {
  const id = useId();
  // Counted like the agent does: Unicode code points after trim and NFC.
  const length = [...draft.trim().normalize("NFC")].length;
  const tooLong = length > MESSAGE_MAX;
  const canSend = !running && !blockedReason && length > 0 && !tooLong;

  return (
    <form
      className="composer"
      onSubmit={(event) => {
        event.preventDefault();
        if (canSend) {
          onSend();
        }
      }}
    >
      {suggestion && (
        <div className="suggestion">
          <span>This question was recorded for role {suggestion.role}.</span>
          {suggestion.identity && (
            <button type="button" disabled={running} onClick={() => onSwitchIdentity(suggestion.identity!)}>
              Switch identity to {suggestion.identity.userCode} / {suggestion.role}
            </button>
          )}
        </div>
      )}

      <label htmlFor={`${id}-message`} className="sr-only">
        Message
      </label>
      <textarea
        ref={ref}
        id={`${id}-message`}
        value={draft}
        rows={2}
        placeholder="Ask a question"
        aria-describedby={`${id}-hint ${id}-count`}
        aria-invalid={tooLong}
        onChange={(event) => onDraftChange(event.target.value)}
        onKeyDown={(event) => {
          // Not while an input method is still composing a word, as Hindi keyboards do.
          if (event.key === "Enter" && !event.shiftKey && !event.nativeEvent.isComposing) {
            event.preventDefault();
            if (canSend) {
              onSend();
            }
          }
        }}
      />

      <div className="composer-row">
        <button type="button" onClick={onOpenPicks}>
          Quick picks
        </button>
        <span id={`${id}-hint`} className="muted hint">
          {blockedReason ?? "Enter sends, Shift+Enter starts a new line."}
        </span>
        <span id={`${id}-count`} className={tooLong ? "count field-error" : "count muted"}>
          {length} / {MESSAGE_MAX}
        </span>
        {running ? (
          <button type="button" className="stop" disabled={stopping} onClick={onStop}>
            {stopping ? "Stopping…" : "Stop"}
          </button>
        ) : (
          <button type="submit" className="primary" disabled={!canSend}>
            Send
          </button>
        )}
      </div>
    </form>
  );
}

import { useId, useState } from "react";
import type { ClarificationReply, ClarificationValue } from "../lib/types";

interface Props {
  value: ClarificationValue;
  /** False when the text message above already asks the question. */
  showQuestion: boolean;
  enabled: boolean;
  onReply: (answer: string, reply: ClarificationReply) => void;
}

/** The choice goes out as a new run whose message is the option label (E03 section 5.4 D). */
export function ClarificationCard({ value, showQuestion, enabled, onReply }: Props) {
  const [answer, setAnswer] = useState("");
  const id = useId();
  const { clarificationId, question, options, allowFreeText } = value;
  const text = answer.trim().normalize("NFC");

  return (
    <div className="card clarification" role="group" aria-label={question}>
      {showQuestion && <p dir="auto">{question}</p>}
      <div className="options">
        {options.map((option) => (
          <button
            key={option.id}
            type="button"
            disabled={!enabled}
            onClick={() => onReply(option.label, { clarificationId, optionId: option.id })}
          >
            {option.label}
          </button>
        ))}
      </div>
      {allowFreeText && (
        <form
          className="free-text"
          onSubmit={(event) => {
            event.preventDefault();
            if (enabled && text) {
              onReply(text, { clarificationId, optionId: null });
            }
          }}
        >
          <label htmlFor={`${id}-answer`}>Or type your answer</label>
          <input
            id={`${id}-answer`}
            value={answer}
            maxLength={2000}
            disabled={!enabled}
            onChange={(event) => setAnswer(event.target.value)}
          />
          <button type="submit" disabled={!enabled || !text}>
            Reply
          </button>
        </form>
      )}
    </div>
  );
}

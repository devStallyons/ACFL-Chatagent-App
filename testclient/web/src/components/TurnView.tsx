import { useCopy, useNow } from "../lib/hooks";
import { isRunning, type Part, type Turn } from "../lib/thread";
import type {
  ChartValue,
  ClarificationReply,
  ClarificationValue,
  ConfirmationValue,
  FileValue,
  Interpretation,
  NoticeValue,
  TableValue,
} from "../lib/types";
import { ChartView } from "./ChartView";
import { ClarificationCard } from "./ClarificationCard";
import { ErrorCard } from "./ErrorCard";
import { Feedback } from "./Feedback";
import { FileCard } from "./FileCard";
import { InterpretationLine } from "./InterpretationLine";
import { ConfirmationCard, NoticeStrip } from "./NoticeStrip";
import { PartBoundary } from "./PartBoundary";
import { ResultTable } from "./ResultTable";

interface Props {
  turn: Turn;
  /** True for the last turn while a new question can be sent. */
  interactive: boolean;
  blockedSeconds: number;
  onAskAgain: () => void;
  onClarify: (answer: string, reply: ClarificationReply) => void;
  onInspect: () => void;
}

export function TurnView({ turn, interactive, blockedSeconds, onAskAgain, onClarify, onInspect }: Props) {
  // The interpretation stands above the answer, whatever came first.
  const isInterpretation = (part: Part) => part.kind === "custom" && part.name === "colorfly.interpretation";
  const ordered = [...turn.parts.filter(isInterpretation), ...turn.parts.filter((part) => !isInterpretation(part))];

  return (
    <article className="turn" aria-label={`Question as ${turn.identity.userCode}`}>
      <div className="question">
        <p dir="auto">{turn.question}</p>
        <span className="asked-as">
          {turn.identity.userCode} / {turn.identity.role}
        </span>
      </div>

      <div className="answer">
        {ordered.map((part, index) => (
          <PartBoundary key={index}>
            <PartView part={part} turn={turn} interactive={interactive} onClarify={onClarify} />
          </PartBoundary>
        ))}

        {isRunning(turn) && <StatusLine turn={turn} />}

        {turn.status === "rejected" && turn.problem && (
          <ErrorCard problem={turn.problem} blockedSeconds={blockedSeconds} />
        )}
        {turn.status === "failed" && turn.error && <ErrorCard runError={turn.error} />}
        {turn.status === "disconnected" && (
          <div className="card error" role="alert">
            <p>
              <strong>Connection lost</strong>
            </p>
            <p>The stream closed before the answer was complete.</p>
            <button type="button" disabled={!interactive} onClick={onAskAgain}>
              Ask again
            </button>
          </div>
        )}

        {!isRunning(turn) && <TurnFooter turn={turn} onInspect={onInspect} />}
      </div>
    </article>
  );
}

function PartView({
  part,
  turn,
  interactive,
  onClarify,
}: {
  part: Part;
  turn: Turn;
  interactive: boolean;
  onClarify: Props["onClarify"];
}) {
  if (part.kind === "text") {
    // React escapes the text; nothing in an answer is ever read as HTML.
    return part.text ? (
      <p className="bubble" dir="auto">
        {part.text}
      </p>
    ) : null;
  }

  // The panel reports values that break the contract. Here a broken one at worst ends in the PartBoundary.
  const value: unknown = part.value;
  switch (part.name) {
    case "colorfly.interpretation":
      return <InterpretationLine value={value as Interpretation} />;
    case "colorfly.table":
      return <ResultTable value={value as TableValue} identity={turn.identity} />;
    case "colorfly.chart":
      return <ChartView value={value as ChartValue} />;
    case "colorfly.file":
      return <FileCard value={value as FileValue} identity={turn.identity} />;
    case "colorfly.clarification": {
      const clarification = value as ClarificationValue;
      const repeated = turn.parts.some(
        (other) => other.kind === "text" && other.text.trim() === clarification.question.trim(),
      );
      return (
        <ClarificationCard
          value={clarification}
          showQuestion={!repeated}
          enabled={interactive && turn.status === "finished"}
          onReply={onClarify}
        />
      );
    }
    case "colorfly.notice":
      return <NoticeStrip value={value as NoticeValue} />;
    case "colorfly.confirmation":
      return <ConfirmationCard value={value as ConfirmationValue} />;
    default:
      return null;
  }
}

function StatusLine({ turn }: { turn: Turn }) {
  const now = useNow(true, 1000);
  const seconds = Math.max(0, Math.floor((now - turn.startedAt) / 1000));
  const label = turn.status === "stopping" ? "Stopping…" : turn.status === "sending" ? "Sending" : (turn.step ?? "working");

  return (
    <p className="status-line">
      <span className="pulse" aria-hidden="true" />
      {label}, {seconds} s
    </p>
  );
}

function TurnFooter({ turn, onInspect }: { turn: Turn; onInspect: () => void }) {
  const [copyState, copy] = useCopy();
  const answer = turn.parts
    .map((part) => (part.kind === "text" ? part.text : part.name === "colorfly.interpretation" ? part.value.text : ""))
    .filter((text) => typeof text === "string" && text !== "")
    .join("\n\n");

  return (
    <footer className="turn-footer">
      {turn.result && (
        <span className="muted">
          {turn.result.outcome ?? "no outcome"}
          {turn.result.tier ? `, tier ${turn.result.tier}` : ""}
          {turn.result.auditId ? `, ${turn.result.auditId}` : ""}
        </span>
      )}
      {turn.status === "finished" && <Feedback identity={turn.identity} runId={turn.runId} />}
      {answer && (
        <button type="button" onClick={() => copy(answer)}>
          {copyState === "copied" ? "Copied" : copyState === "failed" ? "Copy failed" : "Copy answer"}
        </button>
      )}
      <button type="button" onClick={onInspect}>
        Inspect
      </button>
    </footer>
  );
}

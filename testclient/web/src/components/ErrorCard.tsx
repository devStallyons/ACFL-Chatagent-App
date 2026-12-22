import type { HttpProblem } from "../lib/types";

type Props =
  | { runError: { code: string; message: string } }
  | {
      problem: HttpProblem;
      /** Seconds until the rate limit ends, counted down by the page. */
      blockedSeconds?: number;
    };

/** An error of the stream (`runError`) or an answer that was not a stream (`problem`). */
export function ErrorCard(props: Props) {
  if ("runError" in props) {
    const { code, message } = props.runError;
    if (code === "CANCELLED") {
      return (
        <div className="card" role="status">
          <p>{message || "Stopped."}</p>
        </div>
      );
    }

    return (
      <div className="card error" role="alert">
        <p>
          <strong>{code}</strong>
        </p>
        <p>{message}</p>
        {code === "SCOPE_UNRESOLVED" && <p>Hint: check USER_CODE and role in the identity simulator.</p>}
      </div>
    );
  }

  const { problem, blockedSeconds = 0 } = props;
  const reference = problem.auditId ?? problem.relayRequestId;
  return (
    <div className="card error">
      {/* Only this part is announced, not every second of the countdown. */}
      <div role="alert">
        <p>
          <strong>{problem.code}</strong>
          {problem.status > 0 && ` (HTTP ${problem.status})`}
        </p>
        <p>{problem.message}</p>
      </div>
      {problem.details.length > 0 && (
        <ul>
          {problem.details.map((detail, index) => (
            <li key={index}>
              {detail.field && <code>{detail.field}</code>} {detail.issue}
            </li>
          ))}
        </ul>
      )}
      {blockedSeconds > 0 && <p>You can send again in {blockedSeconds} s.</p>}
      {reference && (
        <p className="muted">
          {problem.auditId ? "Audit" : "Relay request"} <code>{reference}</code>
        </p>
      )}
    </div>
  );
}

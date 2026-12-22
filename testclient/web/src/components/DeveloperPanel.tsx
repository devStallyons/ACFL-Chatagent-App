import { memo, useState } from "react";
import { formatNumber } from "../lib/format";
import { customName, readTimings, toNdjson, type Frame } from "../lib/frames";
import { useCopy } from "../lib/hooks";
import { checkOrder } from "../lib/orderCheck";
import { saveBlob } from "../lib/relay";
import { isRunning, type Turn } from "../lib/thread";
import type { RunStats } from "../lib/types";

interface Props {
  turns: Turn[];
  inspected: Turn | undefined;
  version: string;
  onInspect: (runId: string) => void;
  onClose: () => void;
}

/** Everything that arrived for one run, as it arrived (E03 section 5.11.4). A bottom sheet on phones. */
export function DeveloperPanel({ turns, inspected, version, onInspect, onClose }: Props) {
  return (
    <aside
      id="developer-panel"
      className="panel"
      aria-label="Developer panel"
      onKeyDown={(event) => {
        if (event.key === "Escape") {
          onClose();
        }
      }}
    >
      <div className="panel-head">
        <h2>Developer panel</h2>
        <button type="button" onClick={onClose}>
          Close
        </button>
      </div>

      {inspected ? (
        <>
          <label>
            <span>Run</span>
            <select value={inspected.runId} onChange={(event) => onInspect(event.target.value)}>
              {turns.map((turn, index) => (
                <option key={turn.runId} value={turn.runId}>
                  {index + 1}. {turn.question.slice(0, 60)}
                </option>
              ))}
            </select>
          </label>
          <RunDetails key={inspected.runId} turn={inspected} version={version} />
        </>
      ) : (
        <p className="muted">Ask a question to see its events, timings and request here.</p>
      )}
    </aside>
  );
}

function RunDetails({ turn, version }: { turn: Turn; version: string }) {
  const { frames } = turn;
  const timings = readTimings(frames);
  const orderIssues = checkOrder(frames);
  const schemaFailures = frames.filter((frame) => frame.schema.result === "fail").length;
  const stats = frames.find((frame) => customName(frame.event) === "colorfly.runStats")?.event?.value as
    | RunStats
    | undefined;

  return (
    <>
      <section>
        <h3>Checks</h3>
        <p className={schemaFailures > 0 ? "check bad" : "check good"}>{schemaFailures} schema failures</p>
        <p className={orderIssues.length > 0 ? "check bad" : "check good"}>{orderIssues.length} order violations</p>
        {orderIssues.length > 0 && (
          <ul>
            {orderIssues.map((issue, index) => (
              <li key={index}>
                Frame {issue.frame + 1}: {issue.message}
              </li>
            ))}
          </ul>
        )}
      </section>

      <section>
        <h3>Timings</h3>
        <Facts
          facts={[
            ["RUN_STARTED", milliseconds(timings.runStarted)],
            ["First visible content", milliseconds(timings.firstContent)],
            ["Total", milliseconds(timings.total)],
          ]}
        />
      </section>

      <section>
        <h3>Run stats</h3>
        {stats ? (
          <Facts
            facts={[
              ["LLM calls", count(stats.llmCalls)],
              ["Tokens in", count(stats.tokensIn)],
              ["Cache read", count(stats.tokensCacheRead)],
              ["Cache write", count(stats.tokensCacheWrite)],
              ["Tokens out", count(stats.tokensOut)],
              ["Cost", typeof stats.costUsd === "number" ? `USD ${stats.costUsd.toFixed(5)}` : "?"],
              ["Query", milliseconds(stats.queryMs)],
              ["Server", milliseconds(stats.serverMs)],
            ]}
          />
        ) : (
          <p className="muted">not available</p>
        )}
      </section>

      <section>
        <h3>Events ({frames.length})</h3>
        <ol className="frames">
          {frames.map((frame) => (
            <FrameRow key={frame.index} frame={frame} />
          ))}
        </ol>
      </section>

      <section>
        <h3>Request</h3>
        {turn.sent ? (
          <details>
            <summary>Headers and body sent to the relay</summary>
            <pre tabIndex={0}>
              {Object.entries(turn.sent.headers)
                .map(([name, value]) => `${name}: ${value}`)
                .join("\n")}
              {"\n\n"}
              {prettyJson(turn.sent.body)}
            </pre>
          </details>
        ) : (
          <p className="muted">not sent yet</p>
        )}
      </section>

      <ExportButtons turn={turn} version={version} />
    </>
  );
}

const FrameRow = memo(function FrameRow({ frame }: { frame: Frame }) {
  const [open, setOpen] = useState(false);
  const name = customName(frame.event);
  const title = frame.kind === "comment" ? "heartbeat" : frame.kind === "unreadable" ? "unreadable frame" : frame.event?.type;

  return (
    <li>
      <details onToggle={(event) => setOpen(event.currentTarget.open)}>
        <summary>
          <span className="frame-time">{formatNumber(frame.atMs)} ms</span>
          <span className="frame-type">
            {title}
            {name && <b> {name}</b>}
          </span>
          <span className="frame-info">
            {frame.bytes} B
            {!frame.known && <span className="tag bad">unknown event</span>}
            {name === "colorfly.chart" && <span className="tag">not rendered (MVP)</span>}
            {frame.schema.result === "pass" && <span className="tag good">schema pass</span>}
            {frame.schema.result === "fail" && (
              <span className="tag bad">
                schema fail {frame.schema.path}: {frame.schema.message}
              </span>
            )}
          </span>
        </summary>
        {open && <pre tabIndex={0}>{frame.event ? prettyJson(frame.data) : frame.data}</pre>}
      </details>
    </li>
  );
});

function ExportButtons({ turn, version }: { turn: Turn; version: string }) {
  const [ndjsonState, copyNdjson] = useCopy();
  const [curlState, copyCurl] = useCopy();
  const label = (state: "idle" | "copied" | "failed", idle: string) =>
    state === "copied" ? "Copied" : state === "failed" ? "Copy failed" : idle;

  return (
    <section>
      <h3>Export</h3>
      <div className="button-row">
        <button type="button" disabled={turn.frames.length === 0} onClick={() => copyNdjson(toNdjson(turn.frames))}>
          {label(ndjsonState, "Copy NDJSON")}
        </button>
        <button
          type="button"
          disabled={turn.frames.length === 0 || isRunning(turn)}
          onClick={() =>
            saveBlob(new Blob([toNdjson(turn.frames)], { type: "application/x-ndjson" }), `run-${turn.runId}.ndjson`)
          }
        >
          Download NDJSON
        </button>
        <button type="button" disabled={!turn.sent} onClick={() => copyCurl(toCurl(turn, version))}>
          {label(curlState, "Copy curl")}
        </button>
      </div>
    </section>
  );
}

function Facts({ facts }: { facts: [name: string, value: string][] }) {
  return (
    <dl className="facts">
      {facts.map(([name, value]) => (
        <div key={name}>
          <dt>{name}</dt>
          <dd>{value}</dd>
        </div>
      ))}
    </dl>
  );
}

function milliseconds(value: number | null | undefined): string {
  return typeof value === "number" ? `${formatNumber(value)} ms` : "-";
}

function count(value: number | undefined): string {
  return typeof value === "number" ? formatNumber(value) : "?";
}

function prettyJson(text: string): string {
  try {
    return JSON.stringify(JSON.parse(text), null, 2);
  } catch {
    return text;
  }
}

/** A direct call to the agent. Credentials are placeholders, because the browser does not have them. */
function toCurl(turn: Turn, version: string): string {
  const { identity, sent } = turn;
  const quote = (text: string) => `'${text.replaceAll("'", `'\\''`)}'`;
  const headers = [
    "Authorization: Bearer <secret>",
    `X-Colorfly-Tenant: <identifier of ${identity.tenant}>`,
    `X-Colorfly-User: ${identity.userCode}`,
    `X-Colorfly-Role: ${identity.role}`,
    `X-Colorfly-Client: ${identity.client}/testclient-${version}`,
    "Accept: text/event-stream",
    "Content-Type: application/json; charset=utf-8",
  ];
  return [
    "curl -N -X POST 'http://localhost:8080/v1/agent/runs'",
    ...headers.map((header) => `-H ${quote(header)}`),
    `--data-raw ${quote(sent?.body ?? "")}`,
  ].join(" \\\n  ");
}

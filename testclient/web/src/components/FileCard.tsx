import { useState } from "react";
import { formatBytes, formatDateTime, formatNumber } from "../lib/format";
import { useNow } from "../lib/hooks";
import { downloadFile, toProblem } from "../lib/relay";
import type { FileValue, HttpProblem, Identity } from "../lib/types";
import { ErrorCard } from "./ErrorCard";

export function FileCard({ value, identity }: { value: FileValue; identity: Identity }) {
  const [loading, setLoading] = useState(false);
  const [problem, setProblem] = useState<HttpProblem | null>(null);
  const now = useNow(true, 60_000);
  const expired = value.expired === true || Date.parse(value.expiresAt) <= now;

  async function download() {
    setLoading(true);
    setProblem(null);
    try {
      await downloadFile(identity, value.fileId, value.fileName);
    } catch (failure) {
      setProblem(toProblem(failure));
    } finally {
      setLoading(false);
    }
  }

  return (
    <div className="card file">
      <div>
        <p className="file-name">{value.fileName}</p>
        <p className="muted">
          {value.format.toUpperCase()}, {formatBytes(value.sizeBytes)}
          {value.rowCount !== undefined && `, ${formatNumber(value.rowCount)} rows`}
          {value.truncated && ", cut at the export limit"}
        </p>
        <p className="muted">{expired ? "Expired, ask again" : `Available until ${formatDateTime(value.expiresAt)}`}</p>
      </div>
      <button type="button" className="primary" disabled={expired || loading} onClick={() => void download()}>
        {loading ? "Downloading" : "Download"}
      </button>
      {problem && <ErrorCard problem={problem} />}
    </div>
  );
}

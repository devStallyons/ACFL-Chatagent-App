import { formatDateTime } from "../lib/format";
import { useNow } from "../lib/hooks";
import type { ConfirmationValue, NoticeValue } from "../lib/types";

export function NoticeStrip({ value }: { value: NoticeValue }) {
  return (
    <p className={value.level === "warning" ? "notice warning" : "notice"} dir="auto">
      {value.text}
    </p>
  );
}

/** Read-only in the PoC: approving and rejecting come with the MVP (E03 section 5.11.3). */
export function ConfirmationCard({ value }: { value: ConfirmationValue }) {
  const now = useNow(true, 1000);
  const expired = Date.parse(value.expiresAt) <= now;
  const { channel, recipientMasked, format, schedule } = value.details ?? {};
  const facts = [channel, recipientMasked, format?.toUpperCase(), schedule?.humanText].filter(Boolean);

  return (
    <div className="card confirmation">
      <p>
        <strong>{value.summary}</strong>
      </p>
      {facts.length > 0 && <p className="muted">{facts.join(", ")}</p>}
      <p className="muted">
        {expired ? "Expired" : `Valid until ${formatDateTime(value.expiresAt)}`}. Shown for reading only, this test client
        cannot approve or reject yet.
      </p>
    </div>
  );
}

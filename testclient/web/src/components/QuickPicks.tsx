import { useEffect, useRef, useState } from "react";
import quickPicks, { type QuickPick } from "virtual:quick-picks";
import { ROLES } from "../lib/identity";
import type { Identity } from "../lib/types";

const LANGUAGES = [
  ["en", "English"],
  ["hi", "Hindi"],
  ["hinglish", "Hinglish"],
] as const;

const TIERS = [
  ["T1", "Tier 1"],
  ["T2", "Tier 2"],
  ["T3", "Tier 3"],
  ["other", "Other"],
] as const;

interface Props {
  open: boolean;
  currentRole: string;
  canSend: boolean;
  /** The first allowed preset with a role, or null. */
  identityFor: (role: string) => Identity | null;
  onClose: () => void;
  onFill: (pick: QuickPick) => void;
  onSendAs: (pick: QuickPick, identity: Identity) => void;
}

/** A modal dialog, so the browser keeps the focus inside and closes it with Escape. */
export function QuickPicks({ open, currentRole, canSend, identityFor, onClose, onFill, onSendAs }: Props) {
  const dialog = useRef<HTMLDialogElement>(null);
  const [goldenOnly, setGoldenOnly] = useState(true);
  const [language, setLanguage] = useState("");
  const [role, setRole] = useState("");
  const [tier, setTier] = useState("");
  const [search, setSearch] = useState("");

  useEffect(() => {
    if (open) {
      dialog.current?.showModal();
    } else {
      dialog.current?.close();
    }
  }, [open]);

  const needle = search.trim().toLowerCase();
  const matches = quickPicks.filter(
    (pick) =>
      (!goldenOnly || pick.golden) &&
      (!language || pick.language === language) &&
      (!role || pick.role === role) &&
      (!tier || pick.tier === tier) &&
      (!needle || `${pick.question} ${pick.intent} ${pick.id}`.toLowerCase().includes(needle)),
  );

  return (
    <dialog ref={dialog} className="drawer" aria-labelledby="quick-picks-title" onClose={onClose}>
      <div className="panel-head">
        <h2 id="quick-picks-title">Quick picks</h2>
        <button type="button" onClick={onClose}>
          Close
        </button>
      </div>

      <div className="filters">
        <label className="search">
          <span>Search</span>
          <input type="search" value={search} onChange={(event) => setSearch(event.target.value)} />
        </label>
        <Filter label="Language" value={language} options={LANGUAGES} onChange={setLanguage} />
        <Filter label="Role" value={role} options={ROLES.map((name) => [name, name] as const)} onChange={setRole} />
        <Filter label="Tier" value={tier} options={TIERS} onChange={setTier} />
        <label className="checkbox">
          <input type="checkbox" checked={goldenOnly} onChange={(event) => setGoldenOnly(event.target.checked)} />
          <span>Golden candidates only</span>
        </label>
      </div>

      <p className="muted" role="status">
        {matches.length === 0 ? "No question matches the filters." : `${matches.length} questions`}
      </p>

      <ul className="picks">
        {matches.map((pick) => {
          const other = pick.role === currentRole ? null : identityFor(pick.role);
          return (
            <li key={pick.id}>
              <button type="button" className="pick" onClick={() => onFill(pick)}>
                <span className="pick-question" lang={pick.language === "hi" ? "hi" : "en"}>
                  {pick.question}
                </span>
                <span className="muted">
                  {pick.language}, {pick.role}, {pick.intent}
                </span>
              </button>
              {pick.role !== currentRole && (
                <div className="pick-role">
                  <span className="tag">role differs</span>
                  <button
                    type="button"
                    disabled={!other || !canSend}
                    title={other ? `${other.userCode} / ${other.role}` : "No allowed preset has this role"}
                    onClick={() => other && onSendAs(pick, other)}
                  >
                    Send as {pick.role} preset
                  </button>
                </div>
              )}
            </li>
          );
        })}
      </ul>
    </dialog>
  );
}

function Filter({
  label,
  value,
  options,
  onChange,
}: {
  label: string;
  value: string;
  options: readonly (readonly [value: string, label: string])[];
  onChange: (value: string) => void;
}) {
  return (
    <label>
      <span>{label}</span>
      <select value={value} onChange={(event) => onChange(event.target.value)}>
        <option value="">All</option>
        {options.map(([option, text]) => (
          <option key={option} value={option}>
            {text}
          </option>
        ))}
      </select>
    </label>
  );
}

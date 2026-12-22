import { useEffect, useRef, useState } from "react";
import type { BankQuestion } from "../lib/questions";

const languages = [
  ["en", "English"],
  ["hi", "Hindi"],
  ["hinglish", "Hinglish"],
] as const;

interface QuestionPanelProps {
  questions: readonly BankQuestion[];
  /** The signed-in user's role: the role filter starts there. */
  role: string;
  onPick: (question: BankQuestion) => void;
  onClose: () => void;
}

/** The question bank beside the chat: search, filters, and a click puts the question in the message box. */
export function QuestionPanel({ questions, role, onPick, onClose }: QuestionPanelProps) {
  const roles = [...new Set(questions.map((q) => q.role))].sort();
  const [search, setSearch] = useState("");
  const [language, setLanguage] = useState("");
  const [roleFilter, setRoleFilter] = useState(roles.includes(role) ? role : "");
  const [goldenOnly, setGoldenOnly] = useState(true);
  const searchBox = useRef<HTMLInputElement>(null);

  useEffect(() => searchBox.current?.focus(), []);

  const needle = search.trim().toLowerCase();
  const matches = questions.filter(
    (q) =>
      (!goldenOnly || q.golden) &&
      (!language || q.language === language) &&
      (!roleFilter || q.role === roleFilter) &&
      (!needle || `${q.question} ${q.intent} ${q.id}`.toLowerCase().includes(needle)),
  );

  return (
    <div
      className="question-panel"
      role="dialog"
      aria-label="Question bank"
      onKeyDown={(event) => {
        if (event.key === "Escape") {
          onClose();
        }
      }}
    >
      <div className="question-panel-head">
        <h2>Questions</h2>
        <button type="button" className="button" onClick={onClose}>
          Close
        </button>
      </div>

      <div className="question-filters">
        <label className="question-search">
          <span>Search</span>
          <input ref={searchBox} type="search" value={search} onChange={(event) => setSearch(event.target.value)} />
        </label>
        <label>
          <span>Language</span>
          <select value={language} onChange={(event) => setLanguage(event.target.value)}>
            <option value="">All</option>
            {languages.map(([value, text]) => (
              <option key={value} value={value}>
                {text}
              </option>
            ))}
          </select>
        </label>
        <label>
          <span>Role</span>
          <select value={roleFilter} onChange={(event) => setRoleFilter(event.target.value)}>
            <option value="">All</option>
            {roles.map((name) => (
              <option key={name} value={name}>
                {name}
              </option>
            ))}
          </select>
        </label>
        <label className="question-check">
          <input type="checkbox" checked={goldenOnly} onChange={(event) => setGoldenOnly(event.target.checked)} />
          <span>Golden candidates only</span>
        </label>
      </div>

      <p className="muted question-count" role="status">
        {matches.length === 0 ? "No question matches the filters." : `${matches.length} question${matches.length === 1 ? "" : "s"}`}
      </p>

      <ul className="question-list">
        {matches.map((q) => (
          <li key={q.id}>
            <button type="button" className="question-item" onClick={() => onPick(q)}>
              <span className="question-text" lang={q.language === "hi" ? "hi" : "en"}>
                {q.question}
              </span>
              <span className="question-meta">
                <span className={q.role === role ? "tag" : "tag tag-other"} title={q.role === role ? "Your role" : "Written for another role: it runs with your role's data"}>
                  {q.role}
                </span>
                <span>{q.language}</span>
                {q.intent && <span className="question-intent">{q.intent}</span>}
              </span>
            </button>
          </li>
        ))}
      </ul>
    </div>
  );
}

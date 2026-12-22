import { memo, useState } from "react";
import { formatCell, formatNumber, headerUnit } from "../lib/format";
import { fetchResultPage, toProblem } from "../lib/relay";
import type { CellNote, CellValue, HttpProblem, Identity, TableColumn, TableValue } from "../lib/types";
import { ErrorCard } from "./ErrorCard";

const NUMERIC = new Set(["integer", "decimal", "currency_inr", "percent"]);

/** Memoised: typing in the message box must not render hundreds of rows again. */
export const ResultTable = memo(function ResultTable({ value, identity }: { value: TableValue; identity: Identity }) {
  const [rows, setRows] = useState<CellValue[][]>(value.rows);
  const [notes, setNotes] = useState<CellNote[]>(value.cellNotes ?? []);
  const [hasMore, setHasMore] = useState(value.page.hasMore);
  const [loading, setLoading] = useState(false);
  const [problem, setProblem] = useState<HttpProblem | null>(null);

  // The first page came with the event; its size is the page size of the following ones.
  const pageSize = value.page.size || value.rows.length;

  async function loadMore() {
    setLoading(true);
    setProblem(null);
    try {
      const next = await fetchResultPage(identity, value.resultHandle, Math.floor(rows.length / pageSize), pageSize);
      setRows([...rows, ...next.rows]);
      setNotes([...notes, ...(next.cellNotes ?? []).map((note) => ({ ...note, row: note.row + rows.length }))]);
      setHasMore(next.page.hasMore);
    } catch (failure) {
      setProblem(toProblem(failure));
    } finally {
      setLoading(false);
    }
  }

  const noteTexts = new Map(notes.map((note) => [`${note.row}|${note.column}`, note.text]));

  return (
    <div className="result">
      <div className="table-scroll" tabIndex={0} role="region" aria-label={value.title ?? "Result table"}>
        <table>
          <caption>{value.title ?? "Result"}</caption>
          <thead>
            <tr>
              {value.columns.map((column) => (
                <HeaderCell key={column.name} column={column} />
              ))}
            </tr>
          </thead>
          <tbody>
            {rows.map((row, rowIndex) => (
              <tr key={rowIndex}>
                {value.columns.map((column, columnIndex) => (
                  <Cell
                    key={column.name}
                    value={row[columnIndex]}
                    column={column}
                    note={noteTexts.get(`${rowIndex}|${column.name}`)}
                  />
                ))}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <div className="table-footer">
        <span className="muted">
          {formatNumber(rows.length)} of {formatNumber(value.totalRows)} rows
          {value.truncated && ", cut at the chat limit"}
        </span>
        {hasMore && pageSize > 0 && (
          <button type="button" disabled={loading} onClick={() => void loadMore()}>
            {loading ? "Loading" : "Load more"}
          </button>
        )}
      </div>
      {problem && <ErrorCard problem={problem} />}
    </div>
  );
});

function HeaderCell({ column }: { column: TableColumn }) {
  const unit = headerUnit(column);
  return (
    <th scope="col" className={NUMERIC.has(column.format) ? "number" : undefined}>
      {column.label}
      {unit && <span className="unit"> ({unit})</span>}
    </th>
  );
}

function Cell({ value, column, note }: { value: CellValue | undefined; column: TableColumn; note: string | undefined }) {
  if (note !== undefined && (value === null || value === undefined)) {
    return <td className="cell-note">{note}</td>;
  }

  if (column.masked) {
    return (
      <td className="masked" title="Masked for this role">
        {formatCell(value, column)}
      </td>
    );
  }

  return (
    <td className={NUMERIC.has(column.format) ? "number" : undefined} dir="auto">
      {formatCell(value, column)}
    </td>
  );
}

import { formatDate } from "../lib/format";
import type { Interpretation } from "../lib/types";

export function InterpretationLine({ value }: { value: Interpretation }) {
  const units = [...new Set((value.unit ?? []).map((entry) => describeUnit(entry.unit, entry.displayScale)))];

  return (
    <div className="interpretation">
      <p dir="auto">
        <span className={`tier tier-${value.tier}`}>{value.tierLabel}</span> {value.text}
      </p>
      <ul className="chips" aria-label="How the question was understood">
        {value.kpi && (
          <li>
            KPI: {value.kpi.label}
            {value.kpi.reason === "role_default" && <em> (role default)</em>}
          </li>
        )}
        {value.scope && (
          <li>
            Scope: {value.scope.role} / {value.scope.userCode}, {value.scope.node}
          </li>
        )}
        {units.length > 0 && <li>Unit: {units.join(", ")}</li>}
        {(value.dataAsOf ?? []).map((entry) => (
          <li key={entry.dataset}>
            Data: {entry.dataset} {entry.asOf ? `up to ${formatDate(entry.asOf)}` : "date unknown"}
          </li>
        ))}
      </ul>
      {value.staleWarning && (
        <p className="notice warning">
          Old data: {value.staleWarning.datasets.join(", ")} is up to {value.staleWarning.maxAgeDays} days old.
        </p>
      )}
    </div>
  );
}

function describeUnit(unit: string, displayScale: string | null): string {
  if (unit !== "INR") {
    return unit;
  }

  return displayScale && displayScale !== "INR" ? `₹ ${displayScale}` : "₹";
}

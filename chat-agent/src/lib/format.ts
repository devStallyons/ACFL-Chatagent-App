// Display rules of E08 section 5.4, as in the web test client (testclient/web/src/lib/format.ts): Indian digit
// grouping, one scale per money column, dates in IST.

const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

const istDateTime = new Intl.DateTimeFormat("en-GB", {
  timeZone: "Asia/Kolkata",
  year: "numeric",
  month: "2-digit",
  day: "2-digit",
  hour: "2-digit",
  minute: "2-digit",
  hourCycle: "h23",
});

export type CellValue = string | number | boolean | null;

/** The column fields that decide how a value is shown (colorfly.table and colorfly.chart). */
export interface ValueFormat {
  format: string;
  decimals?: number;
  unit?: string | null;
  displayScale?: string | null;
}

export function formatNumber(value: number, decimals = 0): string {
  return value.toLocaleString("en-IN", { minimumFractionDigits: decimals, maximumFractionDigits: decimals });
}

/** 2026-12-09 becomes 09-Dec-2026. */
export function formatDate(value: string): string {
  const [, year, month, day] = /^(\d{4})-(\d{2})-(\d{2})/.exec(value) ?? [];
  const name = MONTHS[Number(month) - 1];
  return name ? `${day}-${name}-${year}` : value;
}

export function formatDateTime(value: string): string {
  const time = new Date(value);
  if (Number.isNaN(time.getTime())) {
    return value;
  }

  const parts = Object.fromEntries(istDateTime.formatToParts(time).map((part) => [part.type, part.value]));
  return `${formatDate(`${parts.year}-${parts.month}-${parts.day}`)} ${parts.hour}:${parts.minute} IST`;
}

/** 2026-11 becomes Nov 2026. */
export function formatMonth(value: string): string {
  const [, year, month] = /^(\d{4})-(\d{2})$/.exec(value) ?? [];
  const name = MONTHS[Number(month) - 1];
  return name ? `${name} ${year}` : value;
}

/** A date, or a date and time, from the agent. */
export function formatWhen(value: string): string {
  return value.includes("T") ? formatDateTime(value) : formatDate(value);
}

function formatMoney(value: number, column: ValueFormat): string {
  switch (column.displayScale) {
    case "Cr":
      return formatNumber(value / 1e7, 2);
    case "lakh":
      return formatNumber(value / 1e5, 2);
    default:
      return formatNumber(value, column.decimals ?? 0);
  }
}

/** The text of a value. The unit is in the header, never in the cell, except for the percent sign. */
export function formatValue(value: CellValue | undefined, column: ValueFormat): string {
  if (value === null || value === undefined) {
    return "-";
  }

  if (typeof value === "boolean") {
    return value ? "Yes" : "No";
  }

  if (typeof value === "number") {
    switch (column.format) {
      case "currency_inr":
        return formatMoney(value, column);
      case "percent":
        return `${formatNumber(value * 100, column.decimals ?? 1)}%`;
      case "decimal":
        return formatNumber(value, column.decimals ?? 2);
      case "integer":
        return formatNumber(value);
      default:
        return String(value);
    }
  }

  switch (column.format) {
    case "date":
      return formatDate(value);
    case "datetime":
      return formatDateTime(value);
    case "month":
      return formatMonth(value);
    default:
      return value;
  }
}

/** The unit for a header, or null when the label already names it. */
export function unitOf(column: ValueFormat & { label: string; role?: string }): string | null {
  if (column.role === "measure" && column.format !== "currency_inr") {
    return null;
  }

  const unit =
    column.format === "currency_inr"
      ? column.displayScale === "Cr" || column.displayScale === "lakh"
        ? `₹ ${column.displayScale}`
        : "₹"
      : (column.unit ?? null);
  return unit && !column.label.includes(unit) ? unit : null;
}

export function formatBytes(bytes: number): string {
  if (bytes < 1024) {
    return `${bytes} B`;
  }

  return bytes < 1024 * 1024 ? `${formatNumber(bytes / 1024, 1)} KB` : `${formatNumber(bytes / 1024 / 1024, 1)} MB`;
}

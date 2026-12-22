import { formatCell, formatDate, formatMonth, formatNumber } from "./format";
import type { ChartMeasure, ChartSeries, ChartValue } from "./types";

/** Scales and texts of the chart. Everything that can be read comes from the event; nothing is calculated but positions. */

/** Colours of the series in a fixed order; from the ninth on they start again with a pattern (see styles.css). */
export function seriesClass(chart: ChartValue, index: number): string {
  return chart.series[index]?.key === "other" ? "s-other" : `s${(index % 8) + 1}${index >= 8 ? " again" : ""}`;
}

/** A pie has one series, so there the slices have the colours. */
export function sliceClass(chart: ChartValue, index: number): string {
  return chart.otherBucket?.applied && index === chart.x.values.length - 1 ? "s-other" : `s${(index % 8) + 1}`;
}

/** What a value is divided by on the axis. A percentage comes as a ratio. */
function factorOf(measure: ChartMeasure): number {
  return measure.format === "percent" ? 0.01 : measure.displayScale === "Cr" ? 1e7 : measure.displayScale === "lakh" ? 1e5 : 1;
}

export interface Axis {
  min: number;
  max: number;
  ticks: { value: number; label: string }[];
}

/** An axis from or through zero with about five round steps. */
export function makeAxis(values: number[], measure: ChartMeasure): Axis {
  const factor = factorOf(measure);
  const low = Math.min(0, ...values) / factor;
  const high = Math.max(0, ...values) / factor;
  const rough = (high - low || 1) / 4;
  const power = 10 ** Math.floor(Math.log10(rough));
  let step = [1, 2, 2.5, 5, 10].map((n) => n * power).find((n) => n >= rough) ?? rough;
  if (measure.format === "integer") {
    step = Math.max(1, Math.ceil(step));
  }

  const first = Math.floor(low / step);
  const last = Math.max(first + 1, Math.ceil(high / step));
  const decimals = Math.min(4, Math.max(0, -Math.floor(Math.log10(step) + 1e-9) + (step / power === 2.5 && power <= 1 ? 1 : 0)));
  const ticks = Array.from({ length: last - first + 1 }, (_, i) => (first + i) * step).map((value) => ({
    value: value * factor,
    label: formatNumber(value, decimals) + (measure.format === "percent" ? "%" : ""),
  }));
  return { min: first * step * factor, max: last * step * factor, ticks };
}

/** A value with its unit, for example "₹ 3.72 lakh" or "40 units". */
export function formatValue(value: number | null | undefined, measure: ChartMeasure): string {
  if (value === null || value === undefined) {
    return "-";
  }

  const text = formatCell(value, { ...measure, name: measure.field, type: "decimal", masked: false });
  if (measure.format === "currency_inr") {
    const scale = measure.displayScale === "Cr" || measure.displayScale === "lakh" ? ` ${measure.displayScale}` : "";
    return `${value < 0 ? "-" : ""}₹ ${text.replace("-", "")}${scale}`;
  }

  return measure.format === "percent" || !measure.unit ? text : `${text} ${measure.unit}`;
}

/** Days and months come in ISO form, every other category as it is shown. */
export function categoryLabel(chart: ChartValue, index: number): string {
  const value = chart.x.values[index] ?? "";
  return chart.x.type === "date" ? formatDate(value) : chart.x.type === "month" ? formatMonth(value) : value;
}

export function measureOf(chart: ChartValue, series: ChartSeries): ChartMeasure {
  return chart.y.find((measure) => measure.field === series.yField) ?? chart.y[0]!;
}

export function numbersOf(chart: ChartValue): number[] {
  return chart.series.flatMap((series) => series.data).filter((value): value is number => value !== null);
}

/** The ends of the stacks: values above and below zero are stacked apart from each other. */
export function stackEnds(chart: ChartValue): number[] {
  return chart.x.values.flatMap((_, index) => {
    const values = chart.series.map((series) => series.data[index] ?? 0);
    return [values.filter((v) => v > 0).reduce((a, b) => a + b, 0), values.filter((v) => v < 0).reduce((a, b) => a + b, 0)];
  });
}

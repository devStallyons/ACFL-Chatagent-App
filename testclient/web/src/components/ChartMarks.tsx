import { categoryLabel, formatValue, makeAxis, measureOf, numbersOf, seriesClass, sliceClass, stackEnds } from "../lib/chart";
import type { ChartValue } from "../lib/types";

export interface MarksProps {
  chart: ChartValue;
  width: number;
  /** Index of the category under the pointer or chosen with the arrow keys. */
  active: number | null;
  onActive: (index: number | null) => void;
}

/** Width of a text in the 12px font of the axis, near enough to reserve room for it. */
const textWidth = (text: string) => [...text].length * 6.8;

/** Horizontal bars: names of dealers and models need more room than a column has. */
export function BarMarks({ chart, width, active, onActive }: MarksProps) {
  const stacked = chart.kind === "stackedBar";
  const measure = chart.y[0]!;
  const axis = makeAxis(stacked ? stackEnds(chart) : numbersOf(chart), measure);
  const labels = chart.x.values.map((_, index) => categoryLabel(chart, index));

  // On a phone the name stands above its bars.
  const above = width < 480;
  const left = above ? 4 : Math.min(190, Math.max(...labels.map(textWidth)) + 12);
  const single = chart.series.length === 1;
  const right = single ? Math.max(...chart.series[0]!.data.map((value) => textWidth(formatValue(value, measure)))) + 12 : 16;
  const thickness = stacked || single ? 18 : Math.max(6, 16 - chart.series.length);
  const group = stacked ? thickness : chart.series.length * (thickness + 2) - 2;
  const head = above ? 18 : 0;
  const band = head + group + 12;
  const height = band * labels.length + 26;
  const x = (value: number) => left + ((value - axis.min) / (axis.max - axis.min)) * (width - left - right);

  return (
    <svg width={width} height={height} aria-hidden="true">
      {axis.ticks.map((tick) => (
        <g key={tick.value}>
          <line className={tick.value === 0 ? "axis" : "grid"} x1={x(tick.value)} x2={x(tick.value)} y1={0} y2={height - 22} />
          <text x={x(tick.value)} y={height - 6} textAnchor="middle">
            {tick.label}
          </text>
        </g>
      ))}
      {labels.map((label, index) => {
        const top = index * band + 6 + head;
        let positive = 0;
        let negative = 0;
        return (
          <g
            key={index}
            className={active !== null && active !== index ? "faded" : undefined}
            onPointerEnter={() => onActive(index)}
            onPointerLeave={() => onActive(null)}
          >
            <rect className="hit" x={0} y={index * band} width={width} height={band} />
            <text className="name" x={above ? left + 4 : left - 8} y={above ? top - 5 : top + group / 2 + 4} textAnchor={above ? "start" : "end"}>
              {label}
            </text>
            {chart.series.map((series, seriesIndex) => {
              const value = series.data[index];
              if (value === null || value === undefined || value === 0) {
                return null;
              }

              const from = !stacked ? 0 : value > 0 ? positive : negative;
              if (value > 0) {
                positive = from + value;
              } else {
                negative = from + value;
              }

              const y = top + (stacked ? 0 : seriesIndex * (thickness + 2));
              // The gap of 2 px in the colour of the surface separates the parts of a stack.
              const gap = stacked && from !== 0 ? 2 : 0;
              return (
                <path
                  key={series.key}
                  className={`mark ${seriesClass(chart, seriesIndex)}`}
                  d={barPath(x(from) + (value > 0 ? gap : -gap), x(from + value), y, thickness, stacked ? 0 : 4)}
                />
              );
            })}
            {single && (
              <text className="value" x={Math.max(x(0), x(chart.series[0]!.data[index] ?? 0)) + 6} y={top + group / 2 + 4}>
                {formatValue(chart.series[0]!.data[index], measure)}
              </text>
            )}
          </g>
        );
      })}
    </svg>
  );
}

/** Square at the base line, round at the end of the value. */
function barPath(from: number, to: number, y: number, height: number, round: number): string {
  const size = Math.max(1, Math.abs(to - from));
  const way = to >= from ? 1 : -1;
  const r = Math.min(round, size, height / 2);
  const end = from + way * size;
  return (
    `M${from},${y} H${end - way * r} Q${end},${y} ${end},${y + r} V${y + height - r} ` +
    `Q${end},${y + height} ${end - way * r},${y + height} H${from} Z`
  );
}

export function LineMarks({ chart, width, active, onActive }: MarksProps) {
  const measure = chart.y[0]!;
  const axis = makeAxis(numbersOf(chart), measure);
  const count = chart.x.values.length;
  const left = Math.max(...axis.ticks.map((tick) => textWidth(tick.label))) + 12;
  const [right, top, bottom, height] = [28, 10, 26, 260];
  const x = (index: number) => left + (index / Math.max(1, count - 1)) * (width - left - right);
  const y = (value: number) => top + ((axis.max - value) / (axis.max - axis.min)) * (height - top - bottom);

  // As many days under the axis as fit next to each other.
  const every = Math.max(1, Math.ceil((count * 92) / (width - left - right)));

  return (
    <svg
      width={width}
      height={height}
      aria-hidden="true"
      onPointerMove={(event) => {
        const box = event.currentTarget.getBoundingClientRect();
        const index = Math.round(((event.clientX - box.left - left) / (width - left - right)) * (count - 1));
        onActive(Math.min(count - 1, Math.max(0, index)));
      }}
      onPointerLeave={() => onActive(null)}
    >
      <rect className="hit" x={0} y={0} width={width} height={height} />
      {axis.ticks.map((tick) => (
        <g key={tick.value}>
          <line className={tick.value === 0 ? "axis" : "grid"} x1={left} x2={width - right} y1={y(tick.value)} y2={y(tick.value)} />
          <text x={left - 8} y={y(tick.value) + 4} textAnchor="end">
            {tick.label}
          </text>
        </g>
      ))}
      {chart.x.values.map((value, index) =>
        index % every === 0 ? (
          <text key={value} x={x(index)} y={height - 6} textAnchor={index === 0 ? "start" : "middle"}>
            {categoryLabel(chart, index)}
          </text>
        ) : null,
      )}
      {active !== null && <line className="crosshair" x1={x(active)} x2={x(active)} y1={top} y2={height - bottom} />}
      {chart.series.map((series, seriesIndex) => (
        <g key={series.key} className={seriesClass(chart, seriesIndex)}>
          <path className="line" d={linePath(series.data, x, y)} />
          {series.data.map((value, index) =>
            value !== null && (index === active || isAlone(series.data, index)) ? (
              <circle key={index} className="dot" cx={x(index)} cy={y(value)} r={4} />
            ) : null,
          )}
        </g>
      ))}
    </svg>
  );
}

/** A missing value breaks the line: it must not look like a straight development, and not like 0. */
function linePath(data: (number | null)[], x: (index: number) => number, y: (value: number) => number): string {
  return data.map((value, index) => (value === null ? "" : `${data[index - 1] == null ? "M" : "L"}${x(index)},${y(value)}`)).join(" ");
}

function isAlone(data: (number | null)[], index: number): boolean {
  return data[index - 1] == null && data[index + 1] == null;
}

export function PieMarks({ chart, active, onActive }: MarksProps) {
  const values = chart.series[0]!.data.map((value) => value ?? 0);
  const total = values.reduce((a, b) => a + b, 0);
  const [size, radius] = [220, 104];
  let angle = -Math.PI / 2;

  return (
    <svg width={size} height={size} viewBox={`${-size / 2} ${-size / 2} ${size} ${size}`} aria-hidden="true">
      {values.map((value, index) => {
        const start = angle;
        const share = value / total;
        angle += share * 2 * Math.PI;
        if (value === 0) {
          return null;
        }

        const middle = (start + angle) / 2;
        const events = { onPointerEnter: () => onActive(index), onPointerLeave: () => onActive(null) };
        return (
          <g key={index} className={active !== null && active !== index ? "faded" : undefined} {...events}>
            {share > 0.9999 ? (
              <circle className={`mark slice ${sliceClass(chart, index)}`} r={radius} />
            ) : (
              <path className={`mark slice ${sliceClass(chart, index)}`} d={slicePath(start, angle, radius)} />
            )}
            {share >= 0.07 && (
              <g transform={`translate(${Math.cos(middle) * radius * 0.68},${Math.sin(middle) * radius * 0.68})`}>
                <rect className="share-back" x={-17} y={-10} width={34} height={20} rx={4} />
                <text className="name" textAnchor="middle" y={4}>
                  {Math.round(share * 100)}%
                </text>
              </g>
            )}
          </g>
        );
      })}
    </svg>
  );
}

function slicePath(start: number, end: number, radius: number): string {
  const point = (angle: number) => `${Math.cos(angle) * radius},${Math.sin(angle) * radius}`;
  return `M0,0 L${point(start)} A${radius},${radius} 0 ${end - start > Math.PI ? 1 : 0} 1 ${point(end)} Z`;
}

/** The figures of one category: what a pointer or an arrow key shows. */
export function Readout({ chart, index }: { chart: ChartValue; index: number }) {
  const total = chart.kind === "pie" ? chart.series[0]!.data.reduce<number>((sum, value) => sum + (value ?? 0), 0) : 0;
  return (
    <>
      <strong>{categoryLabel(chart, index)}</strong>
      {chart.series.map((series, seriesIndex) => {
        const value = series.data[index];
        return (
          <span key={series.key} className="readout-row">
            <span className={`swatch ${chart.kind === "pie" ? sliceClass(chart, index) : seriesClass(chart, seriesIndex)}`} aria-hidden="true" />
            <b>{formatValue(value, measureOf(chart, series))}</b>
            {chart.series.length > 1 && <span className="muted">{series.label}</span>}
            {total > 0 && typeof value === "number" && <span className="muted">{Math.round((value / total) * 1000) / 10}%</span>}
          </span>
        );
      })}
    </>
  );
}

import { memo, useEffect, useRef, useState, type KeyboardEvent } from "react";
import { categoryLabel, formatValue, seriesClass, sliceClass } from "../lib/chart";
import type { ChartValue } from "../lib/types";
import { BarMarks, LineMarks, PieMarks, Readout } from "./ChartMarks";

const KINDS = new Set(["bar", "line", "pie", "stackedBar"]);

/**
 * Draws colorfly.chart with plain SVG. The table above has the same figures. For a screen reader the chart is one picture
 * with the text of the agent; the arrow keys go through the categories.
 */
export const ChartView = memo(function ChartView({ value: chart }: { value: ChartValue }) {
  const frame = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(0);
  const [active, setActive] = useState<number | null>(null);

  useEffect(() => {
    const observer = new ResizeObserver(([entry]) => setWidth(Math.floor(entry!.contentRect.width)));
    observer.observe(frame.current!);
    return () => observer.disconnect();
  }, []);

  if (chart.specVersion !== 1 || !KINDS.has(chart.kind)) {
    return <p className="notice">This client cannot draw the chart. {chart.altText}</p>;
  }

  const last = chart.x.values.length - 1;
  function onKeyDown(event: KeyboardEvent) {
    const step = event.key === "ArrowRight" || event.key === "ArrowDown" ? 1 : event.key === "ArrowLeft" || event.key === "ArrowUp" ? -1 : 0;
    if (step !== 0) {
      event.preventDefault();
      setActive((index) => (index === null ? (step > 0 ? 0 : last) : Math.min(last, Math.max(0, index + step))));
    } else if (event.key === "Escape") {
      setActive(null);
    }
  }

  const marks = { chart, width, active, onActive: setActive };
  const isPie = chart.kind === "pie";
  return (
    <figure className="chart">
      <figcaption>{chart.title}</figcaption>
      {!isPie && <p className="chart-axis">{chart.y.map((measure) => measure.label).join(", ")}</p>}
      {!isPie && chart.series.length > 1 && (
        <ul className="legend">
          {chart.series.map((series, index) => (
            <li key={series.key}>
              <span className={`swatch ${seriesClass(chart, index)}`} aria-hidden="true" />
              {series.label}
            </li>
          ))}
        </ul>
      )}
      <div
        ref={frame}
        className={isPie ? "plot pie" : "plot"}
        role="img"
        aria-label={chart.altText}
        tabIndex={0}
        onKeyDown={onKeyDown}
        onBlur={() => setActive(null)}
      >
        {width > 0 && (isPie ? <PieMarks {...marks} /> : chart.kind === "line" ? <LineMarks {...marks} /> : <BarMarks {...marks} />)}
        {isPie && (
          <ul className="legend slices">
            {chart.x.values.map((_, index) => (
              <li key={index}>
                <span className={`swatch ${sliceClass(chart, index)}`} aria-hidden="true" />
                {categoryLabel(chart, index)}
                <b>{formatValue(chart.series[0]!.data[index], chart.y[0]!)}</b>
              </li>
            ))}
          </ul>
        )}
      </div>
      <p className="readout" aria-live="polite">
        {active === null ? (
          <span className="muted">Point at the chart, or use the arrow keys, to see the figures of one entry.</span>
        ) : (
          <Readout chart={chart} index={active} />
        )}
      </p>
    </figure>
  );
});

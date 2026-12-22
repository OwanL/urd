import type { Chart } from "chart.js";
import { useEffect, useId, useMemo, useRef, useState } from "preact/hooks";
import { UsagePointDetails } from "./UsageProviders.tsx";
import type { CumulativeUsagePoint } from "./UsageAggregation.ts";
import { usageProviders } from "./UsageAggregation.ts";
import { formatUsageCost, formatUsageTime, usageColors } from "./UsagePresentation.ts";

type CostPoint = { x: number; y: number | null };

export function UsageHistory({
  history,
  dateLabels = false,
  selected,
  onSelect,
}: {
  history: CumulativeUsagePoint[];
  dateLabels?: boolean;
  selected: number | null;
  onSelect: (index: number | null) => void;
}) {
  const canvas = useRef<HTMLCanvasElement>(null);
  const chart = useRef<Chart<"line", CostPoint[]> | null>(null);
  const latestSelection = useRef(selected);
  latestSelection.current = selected;
  const [unavailable, setUnavailable] = useState(false);
  const detailId = useId();
  const providers = useMemo(() => usageProviders(history.at(-1)?.breakdown ?? []), [history]);
  const colors = useMemo(() => usageColors(providers.map((provider) => provider.key)), [providers]);
  const latest = history.at(-1);
  const point = selected === null ? (history.length === 1 ? latest : undefined) : history[selected];

  useEffect(() => {
    let disposed = false;
    void import("./UsageChart.ts")
      .then(({ Chart }) => {
        if (disposed || !canvas.current || history.length === 0) return;
        const style = getComputedStyle(canvas.current);
        const rows = history.map(
          (sample) =>
            new Map(usageProviders(sample.breakdown).map((provider) => [provider.key, provider])),
        );
        const first = Date.parse(history[0]!.at);
        const last = Date.parse(history.at(-1)!.at);
        const current = new Chart<"line", CostPoint[]>(canvas.current, {
          type: "line",
          data: {
            datasets: providers.map((provider) => ({
              label: provider.label,
              data: history.map((sample, index) => {
                const totals = rows[index]!.get(provider.key)?.totals;
                return {
                  x: Date.parse(sample.at),
                  y:
                    totals &&
                    totals.costUsd === 0 &&
                    totals.requests > 0 &&
                    totals.unknownRequests === totals.requests
                      ? null
                      : (totals?.costUsd ?? 0),
                };
              }),
              borderColor: colors[provider.key],
              backgroundColor: `${colors[provider.key]}55`,
              borderWidth: 1.5,
              fill: "stack",
              pointRadius: history.length === 1 ? 3 : 0,
              pointHoverRadius: 3,
              spanGaps: false,
            })),
          },
          options: {
            responsive: true,
            maintainAspectRatio: false,
            animation: false,
            parsing: false,
            font: { family: style.fontFamily },
            interaction: { mode: "index", axis: "x", intersect: false },
            onHover: (_event, elements) => {
              if (elements[0]) onSelect(elements[0].index);
            },
            onClick: (_event, elements) => {
              if (elements[0]) onSelect(elements[0].index);
            },
            scales: {
              x: {
                type: "linear",
                min: first === last ? first - 30_000 : first,
                max: first === last ? last + 30_000 : last,
                grid: { display: false },
                border: { display: false },
                ticks: {
                  maxTicksLimit: 3,
                  maxRotation: 0,
                  color: style.getPropertyValue("--text-secondary").trim(),
                  font: { size: 10 },
                  callback: (value) =>
                    new Intl.DateTimeFormat(undefined, {
                      ...(dateLabels ? ({ month: "short", day: "numeric" } as const) : {}),
                      hour: "numeric",
                      minute: "2-digit",
                    }).format(new Date(Number(value))),
                },
              },
              y: { display: false, beginAtZero: true, stacked: true },
            },
            plugins: { tooltip: { enabled: false } },
          },
        });
        chart.current = current;
        const selectedIndex = latestSelection.current;
        if (selectedIndex !== null) {
          current.setActiveElements(
            providers.map((_provider, datasetIndex) => ({ datasetIndex, index: selectedIndex })),
          );
          current.update("none");
        }
      })
      .catch(() => {
        if (!disposed) setUnavailable(true);
      });
    return () => {
      disposed = true;
      chart.current?.destroy();
      chart.current = null;
    };
  }, [history, providers, colors, dateLabels, onSelect]);

  useEffect(() => {
    const current = chart.current;
    if (!current) return;
    current.setActiveElements(
      selected === null
        ? []
        : providers.map((_provider, datasetIndex) => ({ datasetIndex, index: selected })),
    );
    current.update("none");
  }, [selected, providers]);

  if (!history.length || !latest) return <p class="usage-muted">No usage yet</p>;
  const selectedPoint = point ?? latest;
  return (
    <div class="usage-history">
      {unavailable ? (
        <p class="usage-muted">Chart unavailable</p>
      ) : (
        <div class="usage-chart">
          <canvas
            ref={canvas}
            role="slider"
            tabIndex={0}
            aria-label="Cumulative cost history"
            aria-valuemin={0}
            aria-valuemax={history.length - 1}
            aria-valuenow={selected ?? history.length - 1}
            aria-valuetext={`${formatUsageTime(selectedPoint.at)}, ${formatUsageCost(selectedPoint.totals)}`}
            aria-describedby={point ? detailId : undefined}
            onFocus={() => onSelect(history.length - 1)}
            onKeyDown={(event) => {
              let index = selected ?? history.length - 1;
              if (event.key === "ArrowLeft" || event.key === "ArrowDown") index--;
              else if (event.key === "ArrowRight" || event.key === "ArrowUp") index++;
              else if (event.key === "Home") index = 0;
              else if (event.key === "End") index = history.length - 1;
              else return;
              event.preventDefault();
              onSelect(Math.max(0, Math.min(history.length - 1, index)));
            }}
          />
        </div>
      )}
      {unavailable && history.length > 1 && (
        <label class="usage-history-select">
          <span>History point</span>
          <input
            type="range"
            min={0}
            max={history.length - 1}
            step={1}
            value={selected ?? history.length - 1}
            aria-valuetext={`${formatUsageTime(selectedPoint.at)}, ${formatUsageCost(selectedPoint.totals)}`}
            aria-describedby={point ? detailId : undefined}
            onInput={(event) => onSelect(Number(event.currentTarget.value))}
          />
        </label>
      )}
      {point && (
        <div id={detailId} class="usage-history-point">
          <UsagePointDetails point={point} colors={colors} />
        </div>
      )}
    </div>
  );
}

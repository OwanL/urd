import type { UsageItem } from "./UsageAggregation.ts";
import { formatUsageCost, usageColors } from "./UsagePresentation.ts";

export function UsageComposition({ items, label }: { items: UsageItem[]; label: string }) {
  const segments = items.filter((item) => item.totals.costUsd > 0);
  const total = segments.reduce((sum, item) => sum + item.totals.costUsd, 0);
  if (total === 0) return <p class="usage-muted">No cost to plot</p>;

  const colors = usageColors(items.map((item) => item.key));
  const costs = items.map((item) => `${item.label} ${formatUsageCost(item.totals)}`).join(", ");
  return (
    <div class="usage-composition" role="img" aria-label={`${label}: ${costs}`}>
      {segments.map(({ key, totals }) => (
        <span
          key={key}
          style={{ width: `${(totals.costUsd / total) * 100}%`, backgroundColor: colors[key] }}
        />
      ))}
    </div>
  );
}

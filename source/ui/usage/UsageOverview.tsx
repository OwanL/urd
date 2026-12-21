import { UsageControl } from "./UsageControl.tsx";

export function UsageOverview({ active, refreshKey }: { active: boolean; refreshKey: number }) {
  return (
    <div class="usage-overview" aria-label="API cost totals">
      <div class="usage-overview-total">
        <span class="usage-overview-label" aria-hidden="true">
          24h API cost
        </span>
        <UsageControl label="24h" range="day" active={active} refreshKey={refreshKey} />
      </div>
      <div class="usage-overview-total">
        <span class="usage-overview-label" aria-hidden="true">
          7d API cost
        </span>
        <UsageControl label="7d" range="sevenDays" active={active} refreshKey={refreshKey} />
      </div>
    </div>
  );
}

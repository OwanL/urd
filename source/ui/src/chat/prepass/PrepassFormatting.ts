import { formatCostUsd } from "../../usage/UsagePresentation.ts";

// Elapsed preparation time ticks from the server's published start until its published finish.
export function formatPrepassElapsed(
  startedAt: string | null | undefined,
  finishedAt: string | null | undefined,
  now: number,
): string | null {
  const start = startedAt ? new Date(startedAt) : null;
  if (!start || Number.isNaN(start.getTime())) return null;
  const finish = finishedAt ? new Date(finishedAt) : null;
  const end = finish && !Number.isNaN(finish.getTime()) ? finish.getTime() : now;
  return formatElapsedMilliseconds(Math.max(0, end - start.getTime()));
}

export function formatElapsedMilliseconds(milliseconds: number): string | null {
  if (!Number.isFinite(milliseconds) || milliseconds < 0) return null;
  const seconds = Math.floor(milliseconds / 1_000);
  if (seconds < 60) return `${(milliseconds / 1_000).toFixed(1)} s`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return `${minutes}m ${seconds % 60}s`;
  return `${Math.floor(minutes / 60)}h ${minutes % 60}m`;
}

export function prepassCostLabel(costUsd: number | null | undefined, finished: boolean): string {
  return finished ? formatCostUsd(costUsd ?? null) : "Cost pending";
}

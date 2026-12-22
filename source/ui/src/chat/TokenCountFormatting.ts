import type { SessionContextUsage } from "../sessions/SessionSnapshot.ts";

export function contextMeter(
  usage: SessionContextUsage | null | undefined,
  capacity: number | null | undefined,
) {
  const source =
    usage?.source === "estimated"
      ? "Estimated"
      : usage?.source === "lastMeasured"
        ? "Last measured"
        : "Measured";
  const value = `${usage?.source === "estimated" ? "~" : ""}${formatTokenCount(usage?.usedTokens)}/${formatTokenCount(capacity)}`;
  const ratio = usage && capacity && capacity > 0 ? usage.usedTokens / capacity : 0;
  const level = ratio >= 0.85 ? "critical" : ratio >= 0.7 ? "warning" : undefined;
  const label = [
    `Context window: ${value}`,
    source !== "Measured" && `${source.toLowerCase()} usage`,
    level,
  ]
    .filter(Boolean)
    .join(", ");
  return { value, source, level, label };
}

export function formatTokenCount(tokens: number | null | undefined): string {
  if (tokens === null || tokens === undefined || !Number.isFinite(tokens) || tokens < 0) return "?";
  if (tokens < 1_000) return String(Math.floor(tokens));
  return `${Number((tokens / 1_000).toFixed(1))}k`;
}

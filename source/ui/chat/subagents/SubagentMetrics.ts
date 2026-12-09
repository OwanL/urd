import type { SubagentCall, SubagentCostAmount } from "../../sessions/SubagentCall.ts";
import type { TranscriptToolFacts } from "../../sessions/transcript/Messages.ts";
import { formatCostUsd } from "../../usage/UsagePresentation.ts";

export function shortSubagentModel(name: string): string {
  return name.replace(/^Claude[ -](?=(?:Opus|Sonnet|Haiku)\b)/i, "");
}

export function subagentCostLabel(amount: SubagentCostAmount): string {
  const value = formatCostUsd(amount.usd);
  return amount.usd !== null && Number.isFinite(amount.usd) && amount.partial ? `~${value}` : value;
}

export function subagentDuration(milliseconds: number): string {
  const seconds = Math.floor(milliseconds / 1_000);
  if (seconds < 60) return `${seconds}s`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return `${minutes}m ${String(seconds % 60).padStart(2, "0")}s`;
  const hours = Math.floor(minutes / 60);
  return `${hours}h ${String(minutes % 60).padStart(2, "0")}m`;
}

export function subagentElapsed(
  child: SubagentCall | null,
  tool: TranscriptToolFacts,
  now: number,
): { text: string; description: string; running: boolean } {
  const started = Date.parse(child?.startedAt ?? "");
  const prior = child?.priorElapsedMilliseconds ?? null;
  const running =
    child?.live === true && Number.isFinite(started) && child.elapsedMilliseconds === null;
  const milliseconds = running
    ? (prior ?? 0) + Math.max(0, now - started)
    : (child?.elapsedMilliseconds ?? (child && !child.live ? prior : null));
  const incomplete = child?.durationIncomplete === true;
  const status = tool.interrupted
    ? "Interrupted"
    : tool.outcome === "failed"
      ? "Failed"
      : tool.outcome === "cancelled"
        ? "Cancelled"
        : running
          ? "Running"
          : "";
  if (milliseconds === null) {
    const description =
      status || (!tool.started && !tool.isClosed ? "Queued" : "Elapsed time unavailable");
    return { text: "—", description, running };
  }

  const duration = subagentDuration(milliseconds);
  const scope = incomplete ? "Elapsed time incomplete" : "Elapsed time";
  return {
    text: incomplete ? `≥${duration}` : duration,
    description: `${status ? `${status} · ` : ""}${scope}: ${duration}`,
    running,
  };
}

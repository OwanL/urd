import { formatElapsedTime } from "./tool-calls/ToolRowPresentation.ts";

export function workDisclosureLabel(workingMs: number | null): string {
  if (workingMs === null || !Number.isFinite(workingMs)) return "Finished work";
  if (workingMs < 1_000) return "Worked for <1s";
  const duration = formatElapsedTime(workingMs) ?? `${Math.floor(workingMs / 1_000)}s`;
  return `Worked for ${duration}`;
}

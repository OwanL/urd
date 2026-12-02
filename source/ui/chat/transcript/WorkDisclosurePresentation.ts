import { formatElapsedTime } from "./tool-calls/ToolRowPresentation.ts";

export function workDisclosureLabel(workingMs: number | null): string {
  if (workingMs === null || !Number.isFinite(workingMs)) return "Finished work";
  const duration = formatElapsedTime(workingMs) ?? `${Math.floor(Math.max(0, workingMs) / 1_000)}s`;
  return `Worked for ${duration}`;
}

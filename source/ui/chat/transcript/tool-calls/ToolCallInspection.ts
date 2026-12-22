import { formatTokenCount } from "../../TokenCountFormatting.ts";
export const inspectionPageLength = 32_768;

export function formatInspectionDuration(milliseconds: number): string | null {
  if (!Number.isFinite(milliseconds) || milliseconds < 0) return null;
  if (milliseconds < 1_000) return `${Math.round(milliseconds)}ms`;
  if (milliseconds < 60_000)
    return `${Number((milliseconds / 1_000).toFixed(milliseconds < 10_000 ? 1 : 0))}s`;
  const seconds = Math.floor(milliseconds / 1_000);
  return `${Math.floor(seconds / 60)}m ${seconds % 60}s`;
}

export function formatInspectionTokens(input: number | null, output: number | null): string | null {
  const parts = [];
  if (input !== null) parts.push(`${formatTokenCount(input)} in`);
  if (output !== null) parts.push(`${formatTokenCount(output)} out`);
  return parts.length ? parts.join(" · ") : null;
}

export function stripSubagentReceipt(output: string, returned: boolean): string {
  if (!returned) return output;
  return output.replace(/^subagent#[1-9]\d* (?:completed|failed|cancelled):\n/u, "");
}

export function inspectionTextPage(
  text: string,
  requestedStart: number,
  length = inspectionPageLength,
) {
  let start = Math.max(0, Math.min(text.length, Math.trunc(requestedStart)));
  if (
    start > 0 &&
    isLowSurrogate(text.charCodeAt(start)) &&
    isHighSurrogate(text.charCodeAt(start - 1))
  )
    start--;
  let end = Math.min(text.length, start + Math.max(1, Math.trunc(length)));
  if (
    end < text.length &&
    isHighSurrogate(text.charCodeAt(end - 1)) &&
    isLowSurrogate(text.charCodeAt(end))
  )
    end--;
  return {
    text: text.slice(start, end),
    start,
    end,
    next: end < text.length ? end : null,
    hasPrevious: start > 0,
  };
}

function isHighSurrogate(code: number): boolean {
  return code >= 0xd800 && code <= 0xdbff;
}

function isLowSurrogate(code: number): boolean {
  return code >= 0xdc00 && code <= 0xdfff;
}

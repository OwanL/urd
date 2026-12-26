// Prefer the exact offset when available. Older returned reports have only a receipt.
export function subagentReportText(
  output: string,
  returned: boolean,
  outputBodyOffset?: number,
): string {
  if (outputBodyOffset !== undefined) return output.slice(outputBodyOffset);
  if (!returned) return output;
  return output.replace(/^subagent#[1-9]\d* (?:completed|failed|cancelled):\n/u, "");
}

export function subagentReportPreview(text: string, limit: number): string {
  const leadingBlankLines = /^(?:[\t ]*\r?\n)+/u.exec(text)?.[0].length ?? 0;
  text = text.slice(leadingBlankLines);
  let end = Math.min(limit, text.length);
  // A short character prefix can still have many lines. Keep the inline report compact.
  let lineEnd = -1;
  for (let line = 0; line < 6; line++) {
    lineEnd = text.indexOf("\n", lineEnd + 1);
    if (lineEnd === -1 || lineEnd >= end) break;
    if (line === 5) end = lineEnd;
  }
  const last = text.charCodeAt(end - 1);
  if (end < text.length && last >= 0xd800 && last <= 0xdbff) end--;
  return text.slice(0, end);
}

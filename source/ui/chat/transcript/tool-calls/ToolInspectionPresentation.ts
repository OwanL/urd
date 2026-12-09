import { formatTokenCount } from "../../TokenCountFormatting.ts";
import type { ToolRowStatus } from "./ToolRowPresentation.ts";

type Row = { key: string; value: string };
type NumberedLine = { number: number; text: string };
type DiffLine = { kind: "context" | "removed" | "added"; text: string };
type Change = { lines: DiffLine[]; omitted: number; added: number | null; removed: number | null };
type Common = {
  status: ToolRowStatus;
  output: string | null;
  outputPlaceholder: string;
  danger: boolean;
};
export type ToolInspectionPresentation = Common &
  (
    | { kind: "generic"; rows: Row[] | null; rawInput: string | null }
    | { kind: "command"; command: string; timeout: number | null; badge: string | null }
    | { kind: "read"; path: string; lines: NumberedLine[]; range: string | null; omitted: number }
    | {
        kind: "write";
        path: string;
        lines: NumberedLine[];
        lineCount: number;
        size: string;
        omitted: number;
      }
    | { kind: "edit"; path: string; changes: Change[] }
    | {
        kind: "web_search";
        query: string;
        results: { title: string; url: string; hostname: string; snippet: string }[];
        omitted: number;
        warning: string | null;
      }
    | { kind: "web_read"; url: string; title: string; finalUrl: string; excerpt: string }
    | { kind: "browser"; action: string; args: Row[] }
    | { kind: "ask_user"; question: string; context: string | null; choices: string[] }
    | {
        kind: "agent";
        heading: string | null;
        tag: string | null;
        prompt: string | null;
      }
  );

// Reject large structured payloads before JSON parsing or quadratic diff work.
const MAX_PARSE = 256_000;
const MAX_EDITS = 100;
const MAX_DRAFT_TITLE_BRIDGE = 50;
const draftTitleBridge = new Map<string, { title: string; detail: string | null }>();

export function rememberDraftTitle(entryId: string, title: string, detail: string | null) {
  if (!title) return;
  draftTitleBridge.delete(entryId);
  draftTitleBridge.set(entryId, { title, detail });
  while (draftTitleBridge.size > MAX_DRAFT_TITLE_BRIDGE)
    draftTitleBridge.delete(draftTitleBridge.keys().next().value!);
}

export function bridgedDraftTitle(entryId: string) {
  return draftTitleBridge.get(entryId);
}

export function clearDraftTitle(entryId: string) {
  draftTitleBridge.delete(entryId);
}
function object(value: unknown): Record<string, unknown> | null {
  return value !== null && typeof value === "object" && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : null;
}
function parse(input: string | null): Record<string, unknown> | null {
  if (input === null || input.length > MAX_PARSE) return null;
  try {
    return object(JSON.parse(input));
  } catch {
    return null;
  }
}
function short(text: string, limit = 160): string {
  return text.length > limit ? `${text.slice(0, limit - 1)}…` : text;
}
function valueText(value: unknown): string {
  if (typeof value === "string") return short(value);
  // Avoid recursive serialization of hostile or exceptionally deep JSON.
  if (Array.isArray(value)) return `[${value.length} items]`;
  if (object(value)) return "{…}";
  return short(String(value));
}
function rows(data: Record<string, unknown>, skip: string[] = []): Row[] {
  return Object.entries(data)
    .filter(([key]) => !skip.includes(key))
    .slice(0, 6)
    .map(([key, value]) => ({ key: short(key), value: valueText(value) }));
}
function positive(value: unknown): number | null {
  return typeof value === "number" && Number.isSafeInteger(value) && value > 0 ? value : null;
}
function textLines(text: string): string[] {
  if (!text) return [];
  const lines = text.replace(/\r\n/g, "\n").split("\n");
  if (lines.at(-1) === "") lines.pop();
  return lines;
}
function numbered(
  text: string,
  start: number,
  cap: number,
): { lines: NumberedLine[]; omitted: number; count: number } {
  const all = textLines(text);
  return {
    lines: all.slice(0, cap).map((line, index) => ({ number: start + index, text: line })),
    omitted: Math.max(0, all.length - cap),
    count: all.length,
  };
}
function diff(oldText: string, newText: string, limit: number): Change {
  const old = textLines(oldText);
  const next = textLines(newText);
  const exact = old.length <= 160 && next.length <= 160 && old.length * next.length <= 20_000;
  if (!exact) {
    // Reserve room for both sides of a large replacement before using the rest of the cap.
    const removedLimit = Math.min(old.length, limit - Math.min(next.length, Math.floor(limit / 2)));
    const lines: DiffLine[] = [
      ...old.slice(0, removedLimit).map((text) => ({ kind: "removed" as const, text })),
      ...next.slice(0, limit - removedLimit).map((text) => ({ kind: "added" as const, text })),
    ];
    return { lines, omitted: old.length + next.length - lines.length, added: null, removed: null };
  }
  const result: DiffLine[] = [];
  let added = 0,
    removed = 0,
    total = 0;
  function push(kind: DiffLine["kind"], text: string) {
    if (result.length < limit) result.push({ kind, text });
    total++;
    if (kind === "added") added++;
    if (kind === "removed") removed++;
  }
  const width = next.length + 1;
  const table = new Uint16Array((old.length + 1) * width);
  for (let i = old.length - 1; i >= 0; i--)
    for (let j = next.length - 1; j >= 0; j--)
      table[i * width + j] =
        old[i] === next[j]
          ? 1 + table[(i + 1) * width + j + 1]!
          : Math.max(table[(i + 1) * width + j]!, table[i * width + j + 1]!);
  let i = 0,
    j = 0;
  while (i < old.length || j < next.length) {
    if (i < old.length && j < next.length && old[i] === next[j]) {
      push("context", old[i]!);
      i++;
      j++;
    } else if (
      i < old.length &&
      (j === next.length || table[(i + 1) * width + j]! >= table[i * width + j + 1]!)
    )
      push("removed", old[i++]!);
    else push("added", next[j++]!);
  }
  return { lines: result, omitted: total - result.length, added, removed };
}
function placeholder(status: ToolRowStatus): string {
  switch (status) {
    case "pending":
    case "running":
      return "Running…";
    case "not-run":
      return "Not run";
    case "cancelled":
      return "Cancelled";
    case "interrupted":
      return "Interrupted";
    default:
      return "No output";
  }
}
export function formatInspectionDuration(ms: number): string | null {
  if (!Number.isFinite(ms) || ms < 0) return null;
  if (ms < 1000) return `${Math.round(ms)}ms`;
  if (ms < 60_000) return `${Number((ms / 1000).toFixed(ms < 10_000 ? 1 : 0))}s`;
  const seconds = Math.floor(ms / 1000);
  return `${Math.floor(seconds / 60)}m ${seconds % 60}s`;
}
export function formatInspectionTokens(input: number | null, output: number | null): string | null {
  const parts = [];
  if (input !== null) parts.push(`${formatTokenCount(input)} in`);
  if (output !== null) parts.push(`${formatTokenCount(output)} out`);
  return parts.length ? parts.join(" · ") : null;
}
export function buildToolInspectionPresentation(
  name: string | null,
  input: string | null,
  output: string | null,
  status: ToolRowStatus,
): ToolInspectionPresentation {
  const data = parse(input);
  const common: Common = {
    status,
    output,
    outputPlaceholder: placeholder(status),
    danger: status === "failed",
  };
  const generic = (): ToolInspectionPresentation => {
    const entries = data ? rows(data) : null;
    return {
      ...common,
      kind: "generic",
      rows: entries && entries.length > 0 ? entries : null,
      rawInput: data ? null : input,
    };
  };
  if (!data || !name) return generic();
  const path =
    typeof data.path === "string"
      ? data.path
      : typeof data.file_path === "string"
        ? data.file_path
        : null;
  if (["bash", "shell"].includes(name) && typeof data.command === "string") {
    let badge: string | null = null;
    if (output !== null && output.length <= MAX_PARSE && status === "failed") {
      const match = output.match(
        /\n\n(Command exited with code -?\d+\.|Command timed out after [^\n]*\.)$/,
      );
      if (match) {
        common.output = output.slice(0, -match[0].length);
        badge = match[1]!;
        common.danger = true;
      }
    }
    return {
      ...common,
      kind: "command",
      command: data.command,
      timeout:
        typeof data.timeout === "number" &&
        Number.isFinite(data.timeout) &&
        data.timeout > 0 &&
        data.timeout !== 120
          ? data.timeout
          : null,
      badge,
    };
  }
  if (["read", "Read", "read_file", "skill"].includes(name) && path !== null) {
    let body = output ?? "",
      range: string | null = null;
    if (body.length > MAX_PARSE || status === "failed") return generic();
    const match = body.match(
      /\n\n\[(?:Showing lines (\d+)-(\d+) of (\d+)[^\]]*|(\d+) more lines[^\]]*)\]$/,
    );
    if (match) body = body.slice(0, -match[0].length);
    const start =
      positive(data.offset) ??
      positive(data.start_line) ??
      (match?.[1] ? positive(Number(match[1])) : null) ??
      1;
    const lines = numbered(body, start, 40);
    if (match) {
      const first = match[1] ? positive(Number(match[1])) : start;
      const last = match[2] ? positive(Number(match[2])) : start + lines.count - 1;
      const total = match[3]
        ? positive(Number(match[3]))
        : last === null
          ? null
          : last + Number(match[4]);
      if (
        first !== null &&
        last !== null &&
        total !== null &&
        Number.isSafeInteger(total) &&
        first <= last &&
        last <= total
      )
        range = `lines ${first}–${last} / ${total}`;
    }
    if (
      !range &&
      lines.count > 0 &&
      (positive(data.limit) !== null ||
        positive(data.end_line) !== null ||
        positive(data.offset) !== null ||
        positive(data.start_line) !== null)
    )
      range = `lines ${start}–${start + lines.count - 1}`;
    return { ...common, kind: "read", path, lines: lines.lines, omitted: lines.omitted, range };
  }
  if (
    ["write", "Write", "write_file"].includes(name) &&
    path !== null &&
    typeof data.content === "string"
  ) {
    const lines = numbered(data.content, 1, 36);
    return {
      ...common,
      kind: "write",
      path,
      lines: lines.lines,
      omitted: lines.omitted,
      lineCount: lines.count,
      size: `${(new TextEncoder().encode(data.content).length / 1024).toFixed(1)} KB`,
    };
  }
  if (["edit", "Edit", "replace"].includes(name) && path !== null) {
    const edits = Array.isArray(data.edits)
      ? data.edits
      : [{ oldText: data.old_string, newText: data.new_string }];
    if (!edits.length || edits.length > MAX_EDITS) return generic();
    const changes: Change[] = [];
    let remaining = 40;
    for (const edit of edits) {
      const item = object(edit);
      if (!item || typeof item.oldText !== "string" || typeof item.newText !== "string")
        return generic();
      const change = diff(item.oldText, item.newText, remaining);
      remaining -= change.lines.length;
      changes.push(change);
    }
    return { ...common, kind: "edit", path, changes };
  }
  if (
    name === "web_search" &&
    typeof data.query === "string" &&
    output &&
    output.length <= MAX_PARSE &&
    status !== "failed"
  ) {
    const normalizedOutput = output.replace(/\r\n/g, "\n");
    const warningMatch = normalizedOutput.match(
      /^You\.com: [^\n]+\nBing: [^\n]+\n(Partial results: one source did not complete\.|No results from the completed source; the other source did not complete\.|Search failed: neither source completed\.|No results\.)$/m,
    );
    const warning = warningMatch?.[1] ?? null;
    const resultOutput = warningMatch
      ? normalizedOutput.replace(warningMatch[0], warningMatch[0].replace(`\n${warning}`, ""))
      : normalizedOutput;
    const matches = [
      ...resultOutput.matchAll(
        /(?:^|\n)(\d+)\. ([^\n]+)\n(https?:\/\/[^\s]+)\nSources: [^\n]+(?:\nPublished: [^\n]+)?(?:\n([^\n]*))?/g,
      ),
    ];
    if (!matches.length && !warning) return generic();
    const results = [];
    for (const match of matches.slice(0, 6)) {
      try {
        results.push({
          title: match[2]!,
          url: match[3]!,
          hostname: new URL(match[3]!).hostname,
          snippet: match[4] ?? "",
        });
      } catch {
        return generic();
      }
    }
    return {
      ...common,
      kind: "web_search",
      query: data.query,
      results,
      warning,
      omitted: Math.max(0, matches.length - 6),
    };
  }
  if (
    name === "web_read" &&
    typeof data.url === "string" &&
    output &&
    output.length <= MAX_PARSE &&
    status !== "failed"
  ) {
    const match = output.match(/^web_read completed: ([^\n]+)(?:\nTitle: ([^\n]+))?\n\n([\s\S]+)$/);
    if (match)
      return {
        ...common,
        kind: "web_read",
        url: data.url,
        finalUrl: match[1]!,
        title: match[2] ?? "",
        excerpt: match[3]!,
      };
  }
  if (name === "browser" && typeof data.action === "string")
    return { ...common, kind: "browser", action: data.action, args: rows(data, ["action"]) };
  if (name === "ask_user" && typeof data.question === "string") {
    const choices = Array.isArray(data.choices)
      ? data.choices
          .filter((choice): choice is string => typeof choice === "string" && choice.length > 0)
          .slice(0, 6)
      : [];
    return {
      ...common,
      kind: "ask_user",
      question: data.question,
      context: typeof data.context === "string" && data.context.trim() ? data.context : null,
      choices,
    };
  }
  if (name === "ask_agent" && typeof data.prompt === "string") {
    return {
      ...common,
      kind: "agent",
      heading: typeof data.recipient === "string" && data.recipient ? `To ${data.recipient}` : null,
      tag: data.wake === false ? "no wake" : null,
      prompt: data.prompt,
    };
  }
  if (name === "answer_agent" && typeof data.answer === "string") {
    return {
      ...common,
      kind: "agent",
      heading: null,
      tag: null,
      prompt: data.answer,
    };
  }
  if (name === "subagent" && typeof data.task === "string") {
    return {
      ...common,
      kind: "agent",
      heading: "Task",
      tag: null,
      prompt: data.task,
    };
  }
  return generic();
}

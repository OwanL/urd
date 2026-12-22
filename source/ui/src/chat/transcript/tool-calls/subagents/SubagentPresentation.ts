import type { TranscriptEntryDescriptor } from "../../../../sessions/transcript/Messages.ts";

export type SubagentRowPresentation =
  | {
      readonly kind: "call";
      readonly hasCompletion: boolean;
    }
  | { readonly kind: "completion"; readonly hasCompletion: true }
  | { readonly kind: "hidden" };

interface RankedDescriptor {
  readonly descriptor: TranscriptEntryDescriptor;
  readonly rank: number;
}

// Evaluate the loaded window, not the mounted/overscan slice, so ordinary scrolling
// doesn't alter pairing or move the report between call and completion rows.
export function subagentPresentation(
  rows: readonly RankedDescriptor[],
): ReadonlyMap<number, SubagentRowPresentation> {
  const calls = new Set<string>();
  const completions = new Set<string>();
  const keys = new Map<number, string>();
  for (const { descriptor, rank } of rows) {
    const { entry, tool } = descriptor;
    if (tool?.name !== "subagent" || (entry.kind !== "tool" && entry.kind !== "toolCompletion"))
      continue;
    const key = JSON.stringify([
      entry.historyRevision,
      entry.executionId,
      tool.requestId,
      tool.callId,
    ]);
    keys.set(rank, key);
    (entry.kind === "tool" ? calls : completions).add(key);
  }

  const result = new Map<number, SubagentRowPresentation>();
  for (const row of rows) {
    const key = keys.get(row.rank);
    if (key === undefined) continue;
    if (row.descriptor.entry.kind === "toolCompletion") {
      result.set(
        row.rank,
        calls.has(key)
          ? { kind: "hidden" }
          : {
              kind: "completion",
              hasCompletion: true,
            },
      );
      continue;
    }
    result.set(row.rank, {
      kind: "call",
      hasCompletion: completions.has(key),
    });
  }
  return result;
}

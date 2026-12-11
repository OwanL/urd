import type { ToolDraft } from "../../sessions/SessionEvents.ts";
import type { TranscriptEntryDescriptor } from "../../sessions/transcript/Messages.ts";

function isPending(draft: ToolDraft, durable: ReadonlySet<string>): boolean {
  return draft.state !== "discarded" && !durable.has(draft.entryId);
}

export function samePendingDrafts(
  before: readonly ToolDraft[],
  after: readonly ToolDraft[],
  rows: readonly { entry: TranscriptEntryDescriptor }[],
): boolean {
  const durable = new Set(rows.map(({ entry }) => entry.entry.entryId));
  const pending = before.filter((draft) => isPending(draft, durable));
  const next = after.filter((draft) => isPending(draft, durable));
  return pending.length === next.length && pending.every((draft, index) => draft === next[index]);
}

export function tailDrafts(
  drafts: readonly ToolDraft[],
  rows: readonly TranscriptEntryDescriptor[],
) {
  const durable = new Set(rows.map(({ entry }) => entry.entryId));
  const requests = new Map<string, ToolDraft[]>();
  for (const draft of drafts) {
    if (!isPending(draft, durable)) continue;
    const key = JSON.stringify([draft.executionId, draft.requestId]);
    const request = requests.get(key) ?? [];
    request.push(draft);
    requests.set(key, request);
  }
  const last = rows.at(-1);
  let continuesFrom: string | undefined;
  const pending = [...requests.values()].flatMap((request, group) => {
    request.sort((a, b) => a.order - b.order);
    const first = request[0]!;
    // Only adjacent calls in the same execution and request share the live rail.
    const continues =
      group === 0 &&
      last?.entry.kind === "tool" &&
      last.entry.executionId === first.executionId &&
      last.tool?.requestId === first.requestId;
    if (continues) continuesFrom = last.entry.entryId;
    return request.map((draft, index) => ({
      draft,
      batchedWithPrevious: index > 0 || continues,
      batchedWithNext: index < request.length - 1,
      subagentHeading:
        draft.name !== "subagent" ||
        (index === 0 && continues && last.tool?.name === "subagent") ||
        request[index - 1]?.name === "subagent"
          ? null
          : request[index + 1]?.name === "subagent"
            ? "Subagents"
            : "Subagent",
    }));
  });
  return { pending, continuesFrom };
}

export type PendingToolDraft = ReturnType<typeof tailDrafts>["pending"][number];

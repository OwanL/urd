import type { ToolDraft } from "../../sessions/SessionEvents.ts";

export function tailDrafts(drafts: readonly ToolDraft[], durable: ReadonlySet<string>) {
  const requests = new Map<string, ToolDraft[]>();
  for (const draft of drafts) {
    if (draft.state === "discarded" || durable.has(draft.entryId)) continue;
    const key = JSON.stringify([draft.executionId, draft.requestId]);
    const request = requests.get(key) ?? [];
    request.push(draft);
    requests.set(key, request);
  }
  return [...requests.values()].flatMap((request) => {
    request.sort((a, b) => a.order - b.order);
    return request.map((draft, index) => ({
      draft,
      batchedWithPrevious: index > 0,
      batchedWithNext: index < request.length - 1,
      subagentHeading:
        draft.name !== "subagent" || request[index - 1]?.name === "subagent"
          ? null
          : request[index + 1]?.name === "subagent"
            ? "Subagents"
            : "Subagent",
    }));
  });
}

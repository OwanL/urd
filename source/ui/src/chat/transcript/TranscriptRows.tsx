import { memo } from "preact/compat";
import { useMemo, useRef } from "preact/hooks";
import type { ToolDraft } from "../../sessions/SessionEvents.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";
import type { TranscriptWindow } from "../../sessions/transcript/TranscriptProtocol.ts";
import type { ResponseStatusContext } from "../prepass/PrepassRows.tsx";
import { subagentPresentation } from "./tool-calls/subagents/SubagentPresentation.ts";
import { presentToolDraft } from "./tool-calls/ToolDraftPresentation.ts";
import { followsTable } from "./markdown/StreamingMarkdown.ts";
import { BlockContent } from "./BlockContent.tsx";
import {
  mountedEditorOrder,
  type BlockRange,
  type TranscriptItem,
} from "./viewport/TranscriptLayout.ts";
import type { ViewportActivity } from "./viewport/ViewportActivity.ts";

// Only bridge a subagent card (or its empty paired result) between ordinary
// tool icons. At a clipped window edge, trust the server's adjacency flag.
function railNeighbor(items: readonly TranscriptItem[], index: number, direction: -1 | 1) {
  const flag = direction === -1 ? "batchedWithPrevious" : "batchedWithNext";
  while (items[index]?.row.entry.tool?.[flag]) {
    index += direction;
    if (items[index]?.row.entry.tool?.name !== "subagent") return true;
  }
  return false;
}

export const TranscriptRows = memo(function TranscriptRows({
  window,
  drafts,
  items,
  range,
  editTarget,
  client,
  sessionId,
  viewport,
  requestedWork,
  onToggleFold,
  batchContinuesFrom,
  responseStatusContext,
}: {
  window: TranscriptWindow;
  drafts?: readonly ToolDraft[] | undefined;
  items: readonly TranscriptItem[];
  range: BlockRange;
  editTarget: TranscriptEntryRef | undefined;
  client: SessionClient;
  sessionId: string;
  viewport: ViewportActivity;
  requestedWork?: ReadonlySet<string> | undefined;
  onToggleFold: ((entry: TranscriptEntryRef, viewportOffset: number) => void) | undefined;
  batchContinuesFrom?: string | undefined;
  responseStatusContext: ResponseStatusContext | undefined;
}) {
  const subagents = useMemo(
    () =>
      subagentPresentation(
        window.rows.map((row) => ({ descriptor: row.entry, rank: row.entryOrder })),
      ),
    [window.rows],
  );
  const mounted = items.slice(range.start, range.end);
  const editorOrder = mountedEditorOrder(mounted, editTarget);
  const previousEditors = useRef<Map<number, string> | null>(null);
  const editors = new Map<number, string>();
  for (const { block, row } of mounted) {
    if (block.kind === "workedFor" || row.entry.entry.kind !== "user" || row.entry.agentQuestion)
      continue;
    // Prepending overscan must not move an existing action to another fragment.
    if (!editors.has(row.entryOrder) || previousEditors.current?.get(row.entryOrder) === block.id)
      editors.set(row.entryOrder, block.id);
  }
  previousEditors.current = editors;
  return mounted.map((item, relative) => {
    const { block, row } = item;
    const editable = editors.get(row.entryOrder) === block.id;
    if (!editable && block.kind !== "workedFor" && row.entryOrder === editorOrder) return null;
    const { entry, tool } = row.entry;
    const index = range.start + relative;
    const joinsPrevious = railNeighbor(items, index, -1);
    const batchContinues = entry.entryId === batchContinuesFrom || railNeighbor(items, index, 1);
    // A call can be projected before its final label. Use the matching draft from
    // this frame, never a label cached from a different request or viewport.
    const draft =
      block.kind === "tool" && tool && !tool.isClosed && !row.toolLabel?.title
        ? drafts?.find(
            (draft) =>
              draft.state !== "discarded" &&
              draft.entryId === entry.entryId &&
              draft.executionId === entry.executionId &&
              draft.requestId === tool.requestId &&
              draft.callId === tool.callId &&
              draft.name === tool.name,
          )
        : undefined;
    return (
      <div
        class="transcript-block"
        key={block.id}
        data-transcript-block={block.id}
        data-transcript-index={index}
        data-transcript-row={row.entry.entry.entryId}
        data-transcript-kind={block.kind}
        data-rail-bridge={
          (tool?.name === "subagent" && joinsPrevious && batchContinues) || undefined
        }
      >
        <BlockContent
          {...item}
          followsTable={item.last && followsTable(items[index - 1]?.block, block)}
          draftLabel={draft ? presentToolDraft(draft) : undefined}
          editable={editable}
          subagent={subagents.get(row.entryOrder)}
          joinsPrevious={joinsPrevious}
          batchContinues={batchContinues}
          client={client}
          sessionId={sessionId}
          viewport={viewport}
          openWork={block.kind === "workedFor" ? window.openWork : undefined}
          requestedOpen={
            block.kind === "workedFor" ? requestedWork?.has(entry.executionId) : undefined
          }
          onToggleFold={block.kind === "workedFor" ? onToggleFold : undefined}
          responseStatusContext={
            row.entry.response ||
            row.entry.preparation?.length ||
            row.fold?.preparation?.length ||
            row.child
              ? responseStatusContext
              : undefined
          }
        />
      </div>
    );
  });
});

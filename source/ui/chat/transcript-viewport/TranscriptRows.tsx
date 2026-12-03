import { memo } from "preact/compat";
import { useMemo } from "preact/hooks";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";
import type { TranscriptWindow } from "../../sessions/transcript/TranscriptProtocol.ts";
import type { ResponseStatusContext } from "../prepass/PrepassRows.tsx";
import { subagentPresentation } from "../transcript/tool-calls/SubagentPresentation.ts";
import { BlockContent } from "./BlockContent.tsx";
import { mountedEditorOrder, type BlockRange, type TranscriptItem } from "./TranscriptLayout.ts";
import type { ViewportActivity } from "./ViewportActivity.ts";

export const TranscriptRows = memo(function TranscriptRows({
  window,
  items,
  range,
  editTarget,
  client,
  sessionId,
  viewport,
  onToggleFold,
  pinnedWork,
  responseStatusContext,
}: {
  window: TranscriptWindow;
  items: readonly TranscriptItem[];
  range: BlockRange;
  editTarget: TranscriptEntryRef | undefined;
  client: SessionClient;
  sessionId: string;
  viewport: ViewportActivity;
  onToggleFold: ((entry: TranscriptEntryRef, viewportOffset: number) => void) | undefined;
  pinnedWork: string | undefined;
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
  const editableRows = new Set<number>();
  return mounted.map((item, relative) => {
    const { block, row } = item;
    const editable =
      block.kind !== "workedFor" &&
      row.entry.entry.kind === "user" &&
      !row.entry.agentQuestion &&
      !editableRows.has(row.entryOrder);
    if (editable) editableRows.add(row.entryOrder);
    if (!editable && block.kind !== "workedFor" && row.entryOrder === editorOrder) return null;
    return (
      <div
        class="projected-block"
        key={block.id}
        data-projected-block={block.id}
        data-projected-index={range.start + relative}
        data-projected-row={row.entry.entry.entryId}
        data-projected-kind={block.kind}
      >
        <BlockContent
          {...item}
          editable={editable}
          subagent={subagents.get(row.entryOrder)}
          client={client}
          sessionId={sessionId}
          viewport={viewport}
          openWork={block.kind === "workedFor" ? window.openWork : undefined}
          workPinned={block.kind === "workedFor" && row.entry.entry.executionId === pinnedWork}
          onToggleFold={block.kind === "workedFor" ? onToggleFold : undefined}
          responseStatusContext={
            row.entry.response || row.entry.preparation?.length || row.child
              ? responseStatusContext
              : undefined
          }
        />
      </div>
    );
  });
});

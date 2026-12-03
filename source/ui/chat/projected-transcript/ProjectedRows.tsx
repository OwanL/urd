import { memo } from "preact/compat";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";
import type { ProjectedTranscriptWindow } from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";
import type { ResponseStatusContext } from "../prepass/PrepassRows.tsx";
import { ProjectedBlockContent } from "./ProjectedBlockContent.tsx";
import { mountedEditorOrder, type BlockRange, type ProjectedItem } from "./ProjectedLayout.ts";
import type { ProjectedViewportActivity } from "./ProjectedViewportActivity.ts";

export const ProjectedRows = memo(function ProjectedRows({
  window,
  items,
  range,
  editTarget,
  client,
  sessionId,
  viewport,
  onToggleFold,
  responseStatusContext,
}: {
  window: ProjectedTranscriptWindow;
  items: readonly ProjectedItem[];
  range: BlockRange;
  editTarget: TranscriptEntryRef | undefined;
  client: SessionClient;
  sessionId: string;
  viewport: ProjectedViewportActivity;
  onToggleFold: ((entry: TranscriptEntryRef, viewportOffset: number) => void) | undefined;
  responseStatusContext: ResponseStatusContext | undefined;
}) {
  const mounted = items.slice(range.start, range.end);
  const editorOrder = mountedEditorOrder(mounted, editTarget);
  return mounted.map((item, relative) => {
    const { block, row, first } = item;
    if (!first && block.kind !== "workedFor" && row.entryOrder === editorOrder) return null;
    return (
      <div
        class="projected-block"
        key={block.id}
        data-projected-block={block.id}
        data-projected-index={range.start + relative}
        data-projected-row={row.entry.entry.entryId}
        data-projected-kind={block.kind}
      >
        <ProjectedBlockContent
          {...item}
          values={window.supportValues}
          client={client}
          sessionId={sessionId}
          viewport={viewport}
          openWork={block.kind === "workedFor" ? window.openWork : undefined}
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

import { memo } from "preact/compat";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";
import type { TranscriptWindow } from "../../sessions/transcript/TranscriptProtocol.ts";
import type { ResponseStatusContext } from "../prepass/PrepassRows.tsx";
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
        <BlockContent
          {...item}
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

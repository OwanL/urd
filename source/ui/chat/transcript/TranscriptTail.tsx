import type { ComponentChildren } from "preact";
import { memo } from "preact/compat";
import type { TranscriptWindow } from "../../sessions/transcript/TranscriptProtocol.ts";
import { Icon } from "../../controls/Icon.tsx";
import { toolCallIcons } from "../ToolCallIcons.ts";
import type { RenderPrepass } from "./RenderPrepass.ts";
import { presentToolDraft } from "./tool-calls/ToolDraftPresentation.ts";
import { ToolRow } from "./tool-calls/ToolRow.tsx";
import { ToolDraftRow } from "./tool-calls/ToolDraftRow.tsx";
import type { PendingToolDraft } from "./TranscriptTailDrafts.ts";
import type { ViewportActivity } from "./ViewportActivity.ts";

export const TranscriptTail = memo(function TranscriptTail({
  window,
  pendingDrafts,
  renderPrepass,
  emptyState,
  viewport,
  children,
}: {
  window: TranscriptWindow;
  pendingDrafts?: readonly PendingToolDraft[] | undefined;
  renderPrepass?: RenderPrepass | undefined;
  emptyState?: ComponentChildren;
  viewport: ViewportActivity;
  children?: ComponentChildren;
}) {
  const rows = window.rows.map(({ entry }) => entry);
  const tail = (
    <>
      {pendingDrafts?.map(({ draft, batchedWithPrevious, batchedWithNext, subagentHeading }) => {
        const presentation = presentToolDraft(draft);
        return (
          <ToolDraftRow
            key={draft.entryId}
            draftEntryId={draft.entryId}
            preview={draft.state === "drafting" ? presentation.preview : null}
            continueBatch={batchedWithNext}
            immediateHeader={draft.name !== "subagent"}
          >
            {draft.name === "subagent" ? (
              <div class="subagent-row">
                {subagentHeading && <h3 class="subagent-heading">{subagentHeading}</h3>}
                <div class="subagent-title">
                  <span class="subagent-call-icon" data-tool-icon={toolCallIcons.subagent.name}>
                    <Icon name={toolCallIcons.subagent.name} />
                  </span>
                  <span data-streaming-field="title">Subagent call</span>
                  {draft.state === "drafting" ? " · Drafting" : " · Drafted"}
                </div>
              </div>
            ) : (
              <ToolRow
                draftRow={{ draft, presentation, batchedWithPrevious, batchedWithNext }}
                root={null}
                paused
              />
            )}
          </ToolDraftRow>
        );
      })}
      <div data-live-height-tail style={{ display: "flow-root" }}>
        <div data-live-height-content style={{ display: "flow-root" }}>
          {renderPrepass?.(rows, viewport)}
          {children}
        </div>
      </div>
    </>
  );
  return window.state.entryCount === 0 && !window.hasBefore && !window.hasAfter && emptyState ? (
    <div class="empty-transcript">
      {emptyState}
      {tail}
    </div>
  ) : (
    <div class="transcript-tail">{tail}</div>
  );
});

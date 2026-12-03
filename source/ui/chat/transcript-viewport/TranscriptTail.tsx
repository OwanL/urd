import type { ComponentChildren } from "preact";
import { memo } from "preact/compat";
import type { ToolDraft } from "../../sessions/SessionEvents.ts";
import type { TranscriptWindow } from "../../sessions/transcript/TranscriptProtocol.ts";
import type { RenderPrepass } from "../transcript/Transcript.tsx";
import { presentToolDraft } from "../transcript/tool-calls/ToolDraftPresentation.ts";
import { ToolRow } from "../transcript/tool-calls/ToolRow.tsx";
import { ToolCallMotion } from "../transcript/tool-calls/ToolCallMotion.tsx";
import { tailDrafts } from "./TranscriptTailDrafts.ts";

export const TranscriptTail = memo(function TranscriptTail({
  window,
  drafts,
  renderPrepass,
  emptyState,
  children,
}: {
  window: TranscriptWindow;
  drafts?: readonly ToolDraft[] | undefined;
  renderPrepass?: RenderPrepass | undefined;
  emptyState?: ComponentChildren;
  children?: ComponentChildren;
}) {
  const rows = window.rows.map(({ entry }) => entry);
  const durable = new Set(rows.map(({ entry }) => entry.entryId));
  const pending = tailDrafts(drafts ?? [], durable);
  const tail = (
    <>
      {pending.map(({ draft, batchedWithPrevious, batchedWithNext, subagentHeading }, index) => {
        const presentation = presentToolDraft(draft);
        const last = rows.at(-1);
        const continuesSubagents =
          index === 0 &&
          last?.entry.kind === "tool" &&
          last.entry.executionId === draft.executionId &&
          last.tool?.requestId === draft.requestId &&
          last.tool.name === "subagent";
        return (
          <ToolCallMotion
            key={draft.entryId}
            motion={false}
            enter={false}
            preview={draft.state === "drafting" ? presentation.preview : null}
            continueBatch={batchedWithNext}
          >
            {draft.name === "subagent" ? (
              <div class="subagent-row">
                {subagentHeading && !continuesSubagents && (
                  <h3 class="subagent-heading">{subagentHeading}</h3>
                )}
                <div class="subagent-title">
                  <span>Subagent call · {draft.state === "drafting" ? "Drafting" : "Drafted"}</span>
                </div>
              </div>
            ) : (
              <ToolRow
                draftRow={{ draft, presentation, batchedWithPrevious, batchedWithNext }}
                root={null}
                paused
              />
            )}
          </ToolCallMotion>
        );
      })}
      {renderPrepass?.(rows)}
      {children}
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

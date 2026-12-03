import type { ComponentChildren } from "preact";
import { memo } from "preact/compat";
import type { ToolDraft } from "../../sessions/SessionEvents.ts";
import type { ProjectedTranscriptWindow } from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";
import type { RenderPrepass } from "../transcript/Transcript.tsx";
import { presentToolDraft } from "../transcript/tool-calls/ToolDraftPresentation.ts";
import { ToolRow } from "../transcript/tool-calls/ToolRow.tsx";

export const ProjectedTail = memo(function ProjectedTail({
  window,
  drafts,
  renderPrepass,
  emptyState,
  children,
}: {
  window: ProjectedTranscriptWindow;
  drafts?: readonly ToolDraft[] | undefined;
  renderPrepass?: RenderPrepass | undefined;
  emptyState?: ComponentChildren;
  children?: ComponentChildren;
}) {
  const rows = window.rows.map(({ entry }) => entry);
  const durable = new Set(rows.map(({ entry }) => entry.entryId));
  const pending = drafts?.filter(
    (draft) =>
      (draft.state === "drafting" || draft.state === "drafted") && !durable.has(draft.entryId),
  );
  const tail = (
    <>
      {pending?.map((draft, index) => {
        const presentation = presentToolDraft(draft);
        return (
          <ToolRow
            key={draft.entryId}
            draftRow={{
              draft,
              presentation:
                draft.name === "subagent"
                  ? { ...presentation, title: "Subagent call" }
                  : presentation,
              batchedWithPrevious: pending[index - 1]?.requestId === draft.requestId,
              batchedWithNext: pending[index + 1]?.requestId === draft.requestId,
            }}
            root={null}
            paused
          />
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

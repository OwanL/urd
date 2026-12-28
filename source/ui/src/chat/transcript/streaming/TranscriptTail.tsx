import type { ComponentChildren } from "preact";
import { memo } from "preact/compat";
import type { TranscriptWindow } from "../../../sessions/transcript/TranscriptProtocol.ts";
import { Icon } from "../../../controls/Icon.tsx";
import { toolCallIcons } from "../../ToolCallIcons.ts";
import type { RenderPrepass } from "../viewport/RenderPrepass.ts";
import { presentToolDraft } from "../tool-calls/ToolDraftPresentation.ts";
import { ToolRow } from "../tool-calls/ToolRow.tsx";
import { ToolDraftRow } from "../tool-calls/ToolDraftRow.tsx";
import type { PendingToolDraft } from "./TranscriptTailDrafts.ts";
import type { ViewportActivity } from "../viewport/ViewportActivity.ts";

// Keep the activity line's own height animation out of the measured tail sections.
export function TailSection({
  name,
  children,
}: {
  name: "prepass" | "status" | `user/${string}`;
  children?: ComponentChildren;
}) {
  return (
    <div data-live-height-tail={name} style={{ display: "flow-root" }}>
      <div data-live-height-content style={{ display: "flow-root" }}>
        {children}
      </div>
    </div>
  );
}

export const TranscriptTail = memo(function TranscriptTail({
  window,
  pendingDrafts,
  renderPrepass,
  emptyState,
  viewport,
}: {
  window: TranscriptWindow;
  pendingDrafts?: readonly PendingToolDraft[] | undefined;
  renderPrepass?: RenderPrepass | undefined;
  emptyState?: ComponentChildren;
  viewport: ViewportActivity;
}) {
  const rows = window.rows.map(({ entry }) => entry);
  const tail = (
    <>
      {pendingDrafts?.map(({ draft, batchedWithPrevious, batchedWithNext }) => {
        const presentation = presentToolDraft(draft);
        // A promoted question can precede its transcript row. Keep the preview
        // until that row can hand its height to the incoming answer tray.
        const preview =
          draft.state === "drafting" || draft.state === "drafted" || draft.name === "ask_user"
            ? presentation.preview
            : null;
        return (
          <ToolDraftRow
            key={draft.entryId}
            draftEntryId={draft.entryId}
            preview={draft.name !== "subagent" ? preview : null}
            continueBatch={batchedWithNext}
            immediateHeader={draft.name !== "subagent"}
          >
            {draft.name === "subagent" ? (
              <div class="subagent-row">
                <div
                  class="subagent-surface"
                  data-subagent-state={draft.state === "drafting" ? "drafting" : "drafted"}
                >
                  <div class="subagent-line">
                    <span class="subagent-call-icon" data-tool-icon={toolCallIcons.subagent.name}>
                      <Icon name={toolCallIcons.subagent.name} />
                    </span>
                    <span class="subagent-title">
                      <span class="subagent-title-text">Subagent</span>
                    </span>
                    <span class="subagent-elapsed">
                      {draft.state === "drafting" ? "Drafting" : "Drafted"} ·{" "}
                      {draft.argumentBytes.toLocaleString()} B
                    </span>
                  </div>
                  <div class="subagent-preview" data-streaming-field="preview">
                    {preview?.style === "prose" ? preview.text.replace(/\s+/g, " ").trim() : ""}
                  </div>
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
      {renderPrepass?.(rows, viewport) ?? <TailSection name="prepass" />}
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

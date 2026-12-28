import { submissionPreview } from "../../sessions/inputs/UserMessageSubmission.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { PendingInputPreview, SessionSnapshot } from "../../sessions/SessionSnapshot.ts";
import type { ChatCommands, PendingInputRemovalState } from "../ChatCommands.ts";
import { PendingInputBubble } from "./PendingInputBubble.tsx";
import type { usePromptQueue } from "./usePromptQueue.ts";

export function PendingInputQueue({
  client,
  sessionId,
  snapshot,
  commands,
  removals,
  queue,
  ready,
  focusComposer,
}: {
  client: SessionClient;
  sessionId: string;
  snapshot: SessionSnapshot | null;
  commands: ChatCommands;
  removals: readonly PendingInputRemovalState[];
  queue: ReturnType<typeof usePromptQueue>;
  ready: boolean;
  focusComposer(): void;
}) {
  const pendingInputs = snapshot?.pendingInputs ?? [];
  const pendingExecutionId =
    snapshot?.queuedInputExecutionId ?? snapshot?.unsettledExecutionId ?? null;
  const claimed = new Set(
    pendingInputs.filter((input) => input.isClaimed).map((input) => input.submissionId),
  );
  const durableInputs = (queue.list?.entries ?? [])
    .map(({ submission }) => submission)
    .filter(({ submissionId }) => !claimed.has(submissionId));
  const durableIds = new Set(durableInputs.map(({ submissionId }) => submissionId));
  const inputs = pendingInputs.filter(
    (input) => !input.isClaimed && !input.isDurable && !durableIds.has(input.submissionId),
  );
  const unlistedRemovals = removals.filter(
    (removal) =>
      pendingExecutionId !== removal.executionId ||
      !pendingInputs.some((input) => input.submissionId === removal.submissionId),
  );

  // Removal immediately hides or disables the button. Move keyboard focus now,
  // not when a late response could interrupt the user's next action.
  function restoreKeyboardFocus() {
    if (document.activeElement?.matches(":focus-visible")) focusComposer();
  }

  function removeQueued(id: string | null) {
    restoreKeyboardFocus();
    void queue.remove(id);
  }

  function renderPendingInput(input: PendingInputPreview) {
    const executionId = pendingExecutionId;
    const removal = executionId
      ? commands.pendingInputRemoval(sessionId, executionId, input.submissionId)
      : undefined;
    const onRemove =
      executionId && input.canRemove
        ? () => {
            restoreKeyboardFocus();
            void commands.removePendingInput(sessionId, executionId, input.submissionId);
          }
        : undefined;
    const onCheck =
      executionId && removal?.status === "uncertain"
        ? () => {
            void commands.checkPendingInputRemoval(sessionId, executionId, input.submissionId);
          }
        : undefined;
    return (
      <PendingInputBubble
        key={input.submissionId}
        client={client}
        sessionId={sessionId}
        submissionId={input.submissionId}
        preview={input.preview}
        removalStatus={removal?.status}
        removeLabel={onRemove ? `Remove queued input: ${input.preview}` : undefined}
        checkLabel={`Check removal status for pending input: ${input.preview}`}
        disabled={!ready}
        onRemove={onRemove}
        onCheck={onCheck}
      />
    );
  }

  const count = inputs.length + durableInputs.length;
  const held = queue.list?.held === true;
  if (!count && !unlistedRemovals.length && !queue.change && !queue.loadError && !held) return null;
  return (
    <section class="chat-pending-inputs" aria-label="Queued inputs">
      <div class="chat-pending-inputs-label">
        {held && <span>Queue held</span>}
        {!held && !durableInputs.length && <span>{count ? "Queued" : "Queue update"}</span>}
        {durableInputs.length > 0 && (
          <button
            type="button"
            class="chat-pending-input-check"
            aria-label={inputs.length ? "Clear durable queue" : "Clear queue"}
            disabled={!ready || queue.change?.failed === false}
            onClick={() => removeQueued(null)}
          >
            Clear queue
          </button>
        )}
      </div>
      {inputs.map(renderPendingInput)}
      {durableInputs.map((submission) => {
        const { submissionId } = submission;
        const preview = submissionPreview(submission);
        return (
          <PendingInputBubble
            key={submissionId}
            preview={preview}
            completePreview
            removalStatus={
              queue.change?.failed === false &&
              (queue.change.id === null || queue.change.id === submissionId)
                ? "removing"
                : undefined
            }
            removeLabel={`Remove queued input: ${preview.slice(0, 80)}`}
            disabled={!ready || queue.change?.failed === false}
            onRemove={() => removeQueued(submissionId)}
          />
        );
      })}
      {(queue.change?.failed || queue.loadError) && (
        <div class="chat-status" role="status">
          {queue.change?.failed ? "Queue change not confirmed." : "Could not read queue."}{" "}
          <button type="button" disabled={!ready} onClick={queue.checkChange}>
            Check queue
          </button>
        </div>
      )}
      {unlistedRemovals.map((removal) => (
        <PendingInputBubble
          key={removal.submissionId}
          preview={null}
          removalStatus={removal.status}
          checkLabel={`Check removal status for input ${removal.submissionId}`}
          onCheck={
            removal.status === "uncertain"
              ? () => {
                  void commands.checkPendingInputRemoval(
                    sessionId,
                    removal.executionId,
                    removal.submissionId,
                  );
                }
              : undefined
          }
        />
      ))}
    </section>
  );
}

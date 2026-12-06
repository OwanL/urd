import type { SessionClient } from "../sessions/SessionClient.ts";
import type { PendingInputPreview, SessionSnapshot } from "../sessions/SessionSnapshot.ts";
import type { ChatCommands } from "./ChatCommands.ts";
import { PendingInputBubble } from "./PendingInputBubble.tsx";
import type { usePromptQueue } from "./usePromptQueue.ts";

export function PendingInputQueue({
  client,
  sessionId,
  snapshot,
  commands,
  queue,
  ready,
}: {
  client: SessionClient;
  sessionId: string;
  snapshot: SessionSnapshot | null;
  commands: ChatCommands;
  queue: ReturnType<typeof usePromptQueue>;
  ready: boolean;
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
  const unlistedRemovals = Object.values(commands.status.pendingInputRemovals).filter(
    (removal) =>
      removal.sessionId === sessionId &&
      (pendingExecutionId !== removal.executionId ||
        !pendingInputs.some((input) => input.submissionId === removal.submissionId)),
  );

  function renderPendingInput(input: PendingInputPreview) {
    const executionId = pendingExecutionId;
    const removal = executionId
      ? commands.pendingInputRemoval(sessionId, executionId, input.submissionId)
      : undefined;
    const onRemove =
      executionId && input.canRemove
        ? () => {
            void commands.removePendingInput(sessionId, executionId, input.submissionId, true);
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
        <span>
          {held
            ? `Queue held${count ? ` · ${count}` : ""}`
            : count
              ? `Queued · ${count}`
              : "Queue update"}
        </span>
        {durableInputs.length > 0 && (
          <button
            type="button"
            class="chat-pending-input-check"
            aria-label={inputs.length ? "Clear durable queue" : "Clear queue"}
            disabled={!ready || queue.change?.failed === false}
            onClick={() => void queue.remove(null)}
          >
            Clear queue
          </button>
        )}
      </div>
      {inputs.map(renderPendingInput)}
      {durableInputs.map(({ submissionId, text, imageIds }) => {
        const images = imageIds?.length ?? 0;
        const imageLabel = images ? `${images} ${images === 1 ? "image" : "images"}` : "";
        const preview = text.trim() ? `${text}${imageLabel ? `\n${imageLabel}` : ""}` : imageLabel;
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
            onRemove={() => void queue.remove(submissionId)}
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

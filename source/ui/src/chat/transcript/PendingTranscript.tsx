import type { SessionSnapshot } from "../../sessions/SessionSnapshot.ts";
import type { TranscriptEntryDescriptor } from "../../sessions/transcript/Messages.ts";
import { PendingResponseStatus, type ResponseStatusContext } from "../prepass/PrepassRows.tsx";
import { unanchoredPrepass } from "../prepass/PrepassPresentation.ts";
import { TailSection } from "./streaming/TranscriptTail.tsx";
import { ClaimedUserMessage } from "./ClaimedUserMessage.tsx";
import type { ViewportActivity } from "./viewport/ViewportActivity.ts";

export function PendingTranscript({
  snapshot,
  entries,
  context,
  viewport,
}: {
  snapshot: SessionSnapshot;
  entries: readonly TranscriptEntryDescriptor[];
  context: ResponseStatusContext;
  viewport: ViewportActivity;
}) {
  const { sessionId, historyRevision, unsettledExecutionId, pendingResponse, pendingInputs } =
    snapshot;
  // A staged window can already contain the posted input while the visible window
  // still uses the earlier snapshot. Match on the input's durable entry ID, not text.
  const placed = new Set(
    entries
      .filter(({ entry }) => entry.kind === "user" && entry.historyRevision === historyRevision)
      .map(({ entry }) => entry.entryId),
  );
  const anchoredResponse = entries.some(
    ({ entry, response }) =>
      response &&
      entry.kind !== "compaction" &&
      entry.historyRevision === historyRevision &&
      entry.executionId === unsettledExecutionId,
  );
  return (
    <>
      {pendingInputs.map((input) =>
        input.isClaimed && !placed.has(input.submissionId) ? (
          <TailSection key={input.submissionId} name={`user/${input.submissionId}`}>
            <ClaimedUserMessage
              client={context.client}
              sessionId={sessionId}
              input={input}
              viewport={viewport}
            />
          </TailSection>
        ) : null,
      )}
      <TailSection name="prepass">
        {pendingResponse && unsettledExecutionId && !anchoredResponse && (
          <PendingResponseStatus
            header={pendingResponse.header}
            preparation={unanchoredPrepass(pendingResponse.preparation, entries, historyRevision)}
            context={context}
            historyRevision={historyRevision}
            executionId={unsettledExecutionId}
          />
        )}
      </TailSection>
    </>
  );
}

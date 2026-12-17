import { useCallback, useState } from "preact/hooks";
import type {
  TranscriptCompactionFacts,
  TranscriptEntryRef,
} from "../../sessions/transcript/Messages.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import { useLatestRead } from "../useLatestRead.ts";

export interface CompactionMarkerProps {
  client: SessionClient;
  sessionId: string;
  entry: TranscriptEntryRef;
  compaction: TranscriptCompactionFacts;
}

export function CompactionMarker({ client, sessionId, entry, compaction }: CompactionMarkerProps) {
  const [expanded, setExpanded] = useState(false);
  const { entryId, historyRevision } = entry;
  const summaryId = `compaction-summary-${entry.executionId}-${entryId}`;
  const read = useCallback(
    async (signal: AbortSignal) => {
      const result = await client.getCompactionSummary(sessionId, entryId, historyRevision, signal);
      if (result.id !== entryId)
        throw new Error("Compaction summary did not match this history entry.");
      return result;
    },
    [client, sessionId, entryId, historyRevision],
  );
  const { value, failed, error, retry } = useLatestRead(read, expanded);

  return (
    <div class="message message-assistant">
      <button
        type="button"
        class="quiet-action"
        aria-expanded={expanded}
        aria-controls={expanded ? summaryId : undefined}
        onClick={() => setExpanded(!expanded)}
      >
        History compacted
      </button>
      {expanded && (
        <div id={summaryId} class="message-text">
          <p>
            {compaction.estimatedContextTokensBefore.toLocaleString()} →{" "}
            {compaction.estimatedContextTokensAfter.toLocaleString()} tokens · {compaction.reason}
          </p>
          {!value && !failed && <p>Loading summary…</p>}
          {failed && (
            <p class="inline-error">
              {error instanceof Error ? error.message : "Compaction summary could not be loaded."}{" "}
              <button type="button" onClick={retry}>
                Retry read
              </button>
            </p>
          )}
          {value && (
            <>
              <p>{value.summary}</p>
              {value.createdAt && <small>{value.createdAt}</small>}
            </>
          )}
        </div>
      )}
    </div>
  );
}

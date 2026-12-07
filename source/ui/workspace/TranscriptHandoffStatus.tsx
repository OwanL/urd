import { ErrorRow } from "../controls/ErrorRow.tsx";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";
import { useTranscript } from "../sessions/transcript/useTranscript.ts";

// Observe the pending destination without rerendering the workspace on every projection update.
export function TranscriptHandoffStatus({
  sync,
  staging,
  visible,
}: {
  sync: TranscriptSync;
  staging: string | null;
  visible: string | null;
}) {
  const destination = useTranscript(sync, staging);
  const error = destination?.error ?? null;
  const retryable = !destination?.projection || destination.projection.retryable;
  const lastKnown = Boolean(visible && destination?.projection);
  return (
    <>
      {error && staging && (
        <ErrorRow class="workspace-error">
          {error}{" "}
          {retryable && (
            <button type="button" onClick={() => sync.retry(staging)}>
              Retry
            </button>
          )}
        </ErrorRow>
      )}
      {lastKnown && (
        <div class="connection-feedback" role="status">
          Showing the previous chat.
        </div>
      )}
    </>
  );
}

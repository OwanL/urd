import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";
import { useTranscript } from "../sessions/transcript/useTranscript.ts";

// Observe the pending destination without rerendering the workspace on every projection update.
export function TranscriptHandoffStatus({
  sync,
  staging,
  visible,
}: {
  sync: TranscriptSync | undefined;
  staging: string | null;
  visible: string | null;
}) {
  const destination = useTranscript(staging ? sync : undefined, staging ?? "");
  const error = destination?.error ?? null;
  const retryable = !destination?.projection || destination.projection.retryable;
  const lastKnown = Boolean(visible && destination?.projection);
  return (
    <>
      {error && staging && (
        <div class="workspace-error" role="alert">
          {error}{" "}
          {retryable && (
            <button type="button" onClick={() => sync?.retry(staging)}>
              Retry
            </button>
          )}
        </div>
      )}
      {lastKnown && (
        <div class="connection-feedback" role="status">
          Showing the previous chat.
        </div>
      )}
    </>
  );
}

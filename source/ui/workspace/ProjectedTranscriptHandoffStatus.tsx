import type { ProjectedTranscriptSync } from "../sessions/transcript/ProjectedTranscriptSync.ts";
import { useProjectedTranscript } from "../sessions/transcript/useProjectedTranscript.ts";

// Observe the pending destination without rerendering the workspace on every projection update.
export function ProjectedTranscriptHandoffStatus({
  sync,
  staging,
  visible,
}: {
  sync: ProjectedTranscriptSync | undefined;
  staging: string | null;
  visible: string | null;
}) {
  const destination = useProjectedTranscript(staging ? sync : undefined, staging ?? "");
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

import { TranscriptNotice } from "../sessions/transcript/TranscriptNotice.tsx";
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
  if (!staging || !destination) return null;
  return (
    <TranscriptNotice
      error={destination.error}
      status={visible && destination.projection ? "Showing the previous chat." : null}
      onRetry={destination.projection?.retryable !== false ? () => sync.retry(staging) : undefined}
    />
  );
}

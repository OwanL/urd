import { ErrorRow } from "../../controls/ErrorRow.tsx";
import "./transcript-notice.css";

export function TranscriptNotice({
  error,
  status,
  onRetry,
}: {
  error: string | null;
  status?: string | null;
  onRetry?: (() => void) | undefined;
}) {
  if (error)
    return (
      <ErrorRow class="transcript-notice">
        {error} {status && `${status} `}
        {onRetry && (
          <button type="button" onClick={onRetry}>
            Retry
          </button>
        )}
      </ErrorRow>
    );
  if (!status) return null;
  return (
    <div class="transcript-notice" role="status">
      {status}
    </div>
  );
}

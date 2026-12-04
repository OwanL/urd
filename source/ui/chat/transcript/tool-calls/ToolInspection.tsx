import { useEffect, useState } from "preact/hooks";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { ToolCallTranscript } from "../../../sessions/transcript/Messages.ts";
import { formatTokenCount } from "../../TokenCountFormatting.ts";
import { formatToolInput } from "./ToolCallInspection.ts";
import type { CopyState, InspectionTarget, Preview } from "./ToolRowInteractionTypes.ts";

interface FullInspection {
  source: ToolCallTranscript;
  transcript: ToolCallTranscript | null;
}

export function ToolInspection({
  client,
  sessionId,
  active,
  shownPreview,
  copyState,
  onPointerEnter,
  onPointerLeave,
  onCopy,
}: {
  client: Pick<SessionClient, "readToolCallTranscript">;
  sessionId: string;
  active: InspectionTarget;
  shownPreview: Preview | null;
  copyState: CopyState;
  onPointerEnter: () => void;
  onPointerLeave: () => void;
  onCopy: () => void;
}) {
  const preview = shownPreview?.state === "ready" ? shownPreview.transcript : null;
  const [readAttempt, setReadAttempt] = useState<number | null>(null);
  const [detail, setDetail] = useState<FullInspection | null>(null);
  const { requestId, callId, historyRevision, returned } = active;
  const expanded = preview?.truncated === true && readAttempt !== null;
  const loaded = expanded && detail?.source === preview ? detail : null;
  const failed = loaded?.transcript === null;
  const transcript = loaded?.transcript ?? preview;

  useEffect(() => {
    setDetail(null);
    if (readAttempt === null || !preview?.truncated) return;
    const controller = new AbortController();
    const complete = (transcript: ToolCallTranscript | null) => {
      if (!controller.signal.aborted) setDetail({ source: preview, transcript });
    };
    void client
      .readToolCallTranscript(
        sessionId,
        requestId,
        callId,
        { expectedHistoryRevision: historyRevision, returned, full: true },
        controller.signal,
      )
      .then(complete, () => complete(null));
    return () => controller.abort();
  }, [client, sessionId, requestId, callId, historyRevision, returned, preview, readAttempt]);

  function toggleDetail() {
    setDetail(null);
    setReadAttempt(expanded && !failed ? null : (readAttempt ?? 0) + 1);
  }

  return (
    <div class="tool-inspection" onPointerEnter={onPointerEnter} onPointerLeave={onPointerLeave}>
      <header class="detail-card-heading tool-inspection-header">
        <h2 class="detail-card-title">{active.label}</h2>
        <button
          type="button"
          class="tool-overlay-action"
          aria-label="Copy full tool input and output"
          aria-disabled={copyState === "copying"}
          onClick={onCopy}
        >
          {copyState === "copying"
            ? "Copying…"
            : copyState === "copied"
              ? "Copied"
              : copyState === "error"
                ? "Copy failed"
                : "Copy"}
        </button>
      </header>
      {shownPreview?.state === "missing" && (
        <p class="tool-inspection-message">Tool call is no longer available.</p>
      )}
      {shownPreview?.state === "error" && (
        <p class="tool-inspection-message" role="status">
          Could not load tool call.
        </p>
      )}
      <div class="tool-inspection-section">
        <h3>
          {active.returned ? "Original call input" : "Input"}
          <TokenCount tokens={transcript?.inputTokens ?? null} />
        </h3>
        <pre>{transcript ? formatToolInput(transcript.input) : previewStatus(shownPreview)}</pre>
        {active.returned && (
          <p class="tool-inspection-note">Shown for reference; not resent to the model.</p>
        )}
      </div>
      <div class="tool-inspection-section">
        <h3>
          Output
          <TokenCount tokens={transcript?.outputTokens ?? null} />
        </h3>
        <pre>{transcript ? (transcript.output ?? "Running…") : previewStatus(shownPreview)}</pre>
      </div>
      {preview?.truncated && (
        <div class="tool-inspection-note">
          <button
            type="button"
            class="tool-overlay-action"
            aria-expanded={expanded && !failed}
            onClick={toggleDetail}
          >
            {failed ? "Retry" : expanded ? "Show less" : "Show more"}
          </button>
          {expanded && !loaded?.transcript && (
            <span role="status">
              {failed ? " Could not load full tool call." : " Loading full tool call…"}
            </span>
          )}
        </div>
      )}
      <span class="tool-inspection-feedback" aria-live="polite">
        {copyState === "error" ? "Could not copy tool call." : ""}
      </span>
    </div>
  );
}

function previewStatus(preview: Preview | null): string {
  return !preview || preview.state === "loading" ? "Loading…" : "—";
}

function TokenCount({ tokens }: { tokens: number | null }) {
  if (tokens === null) return null;
  return <span class="tool-inspection-tokens">~{formatTokenCount(tokens)} tokens</span>;
}

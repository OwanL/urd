import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { ToolCallTranscript } from "../../../sessions/transcript/Messages.ts";
import { Icon } from "../../../controls/Icon.tsx";
import { LiveTranscriptHeight } from "../LiveTranscriptHeight.ts";
import { StreamingTextReveal, supportsStreamingReveal } from "../StreamingTextReveal.ts";
import { formatToolInput } from "./ToolCallInspection.ts";
import { ToolInspectionArtifacts } from "./ToolInspectionArtifacts.tsx";
import {
  buildToolInspectionPresentation,
  formatInspectionDuration,
  formatInspectionTokens,
} from "./ToolInspectionPresentation.ts";
import type { InspectionTarget, Preview } from "./ToolRowInteractionTypes.ts";

const statusLabels: Partial<Record<InspectionTarget["status"], string>> = {
  failed: "Failed",
  cancelled: "Cancelled",
  interrupted: "Interrupted",
  "not-run": "Not run",
  running: "Running",
  pending: "Pending",
};

interface FullInspection {
  source: ToolCallTranscript;
  transcript: ToolCallTranscript | null;
}

export function ToolInspection({
  client,
  sessionId,
  active,
  shownPreview,
  onPointerEnter,
  onPointerLeave,
  onFocusIn,
  onFocusOut,
}: {
  client: Pick<SessionClient, "readToolCallTranscript">;
  sessionId: string;
  active: InspectionTarget;
  shownPreview: Preview | null;
  onPointerEnter: () => void;
  onPointerLeave: () => void;
  onFocusIn: (event: FocusEvent) => void;
  onFocusOut: (event: FocusEvent) => void;
}) {
  const preview = shownPreview?.state === "ready" ? shownPreview.transcript : null;
  const [raw, setRaw] = useState(false);
  const [readAttempt, setReadAttempt] = useState<number | null>(null);
  const [detail, setDetail] = useState<FullInspection | null>(null);
  const { requestId, callId, historyRevision, returned } = active;
  const expanded = preview?.truncated === true && readAttempt !== null;
  const loaded = expanded && detail?.source === preview ? detail : null;
  const failed = loaded?.transcript === null;
  const transcript = loaded?.transcript ?? preview;
  const outputRow = useRef<HTMLDivElement>(null);
  const outputRoot = useRef<HTMLPreElement>(null);
  const height = useRef<LiveTranscriptHeight | null>(null);
  const reveal = useRef<StreamingTextReveal | null>(null);
  const sawRunning = useRef(false);
  const usedDetail = useRef(false);

  useLayoutEffect(() => {
    const row = outputRow.current;
    const root = outputRoot.current;
    if (readAttempt !== null) usedDetail.current = true;
    // Only a running preview observed in this open, non-history card can make its
    // subsequent final preview eligible. Detail reads and historical opens are baselines.
    if (
      !active.returned &&
      !active.payloadFinished &&
      shownPreview?.state === "ready" &&
      !shownPreview.payloadFinished &&
      shownPreview.transcript.output === null
    )
      sawRunning.current = true;
    if (!row || !root) return;
    const final =
      !usedDetail.current &&
      sawRunning.current &&
      active.payloadFinished &&
      shownPreview?.state === "ready" &&
      shownPreview.payloadFinished &&
      shownPreview.transcript.projectionFinal &&
      shownPreview.transcript.output !== null &&
      transcript === shownPreview.transcript;
    // Inspectors only animate observed live output; manual reads update immediately.
    (height.current ??= new LiveTranscriptHeight()).update(
      row,
      [{ key: "output", row, content: root, enter: false }],
      final,
      false,
    );
    if (!supportsStreamingReveal()) return;
    reveal.current ??= new StreamingTextReveal();
    const hasOutput = transcript?.output != null;
    reveal.current.update(
      root,
      hasOutput ? [{ key: "output", element: root, kind: "plain", animateNew: final }] : [],
      final,
    );
  }, [active.payloadFinished, active.returned, readAttempt, shownPreview, transcript]);

  useLayoutEffect(
    () => () => {
      height.current?.reset();
      reveal.current?.reset();
    },
    [],
  );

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

  const presentation = useMemo(
    () =>
      buildToolInspectionPresentation(
        active.toolName,
        transcript?.input ?? null,
        transcript?.output ?? null,
        active.status,
      ),
    [active.toolName, active.status, transcript?.input, transcript?.output],
  );
  const status = statusLabels[active.status];
  const duration = active.elapsedMs === null ? null : formatInspectionDuration(active.elapsedMs);
  const tokens = formatInspectionTokens(
    transcript?.inputTokens ?? null,
    transcript?.outputTokens ?? null,
  );
  return (
    <div
      class="tool-inspection"
      onPointerEnter={onPointerEnter}
      onPointerLeave={onPointerLeave}
      onFocusIn={onFocusIn}
      onFocusOut={onFocusOut}
    >
      <header class="tool-inspection-header">
        <div class="tool-inspection-heading">
          <span
            class={
              active.status === "failed" ? "tool-inspection-icon is-danger" : "tool-inspection-icon"
            }
          >
            <Icon name={active.iconName} />
          </span>
          <strong>{active.toolName ?? active.label}</strong>
          {active.returned && <span class="tool-inspection-returned">Returned</span>}
          {active.target && active.target !== (active.toolName ?? active.label) && (
            <span class="tool-inspection-target">{active.target}</span>
          )}
        </div>
        <div class="tool-inspection-meta">
          {status && <span class={active.status === "failed" ? "is-danger" : ""}>{status}</span>}
          {status && duration && <span> · </span>}
          {duration && <span>{duration}</span>}
          {(status || duration) && tokens && <span> · </span>}
          {tokens && <span class="tool-inspection-tokens">{tokens}</span>}
        </div>
      </header>
      {shownPreview?.state === "missing" && (
        <p class="tool-inspection-message">Tool call is no longer available.</p>
      )}
      {shownPreview?.state === "error" && (
        <p class="tool-inspection-message" role="status">
          Could not load tool call.
        </p>
      )}
      {transcript ? (
        <ToolInspectionArtifacts
          presentation={presentation}
          outputRow={outputRow}
          outputRoot={outputRoot}
        />
      ) : (
        (!shownPreview || shownPreview.state === "loading") && (
          <div class="tool-inspection-artifact">Loading…</div>
        )
      )}
      <footer class="tool-inspection-footer">
        <button
          type="button"
          class="tool-inspection-raw-toggle"
          aria-expanded={raw}
          onClick={() => setRaw(!raw)}
        >
          <span
            aria-hidden="true"
            class={raw ? "tool-inspection-chevron is-open" : "tool-inspection-chevron"}
          >
            ▸
          </span>{" "}
          Raw
        </button>
        {preview?.truncated && (
          <div class="tool-inspection-detail">
            <button
              type="button"
              class="tool-inspection-more"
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
      </footer>
      {raw && (
        <div class="tool-inspection-raw">
          <section class="tool-inspection-section">
            <h3>{active.returned ? "Original call input" : "Input"}</h3>
            <pre>
              {transcript ? formatToolInput(transcript.input) : previewStatus(shownPreview)}
            </pre>
            {active.returned && (
              <p class="tool-inspection-note">Shown for reference; not resent to the model.</p>
            )}
          </section>
          <section class="tool-inspection-section">
            <h3>Output</h3>
            <pre>
              {transcript
                ? (transcript.output ?? presentation.outputPlaceholder)
                : previewStatus(shownPreview)}
            </pre>
          </section>
        </div>
      )}
    </div>
  );
}

function previewStatus(preview: Preview | null): string {
  return !preview || preview.state === "loading" ? "Loading…" : "—";
}

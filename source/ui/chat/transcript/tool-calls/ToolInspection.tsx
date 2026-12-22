import { useMemo, useState } from "preact/hooks";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import { useLatestRead } from "../../useLatestRead.ts";
import { Icon } from "../../../controls/Icon.tsx";
import { InlineMarkdownPreview } from "./InlineMarkdownPreview.tsx";
import { ToolInspectionArtifacts } from "./ToolInspectionArtifacts.tsx";
import { buildToolInspectionPresentation } from "./ToolInspectionPresentation.ts";
import {
  formatInspectionDuration,
  formatInspectionTokens,
  inspectionTextPage,
  stripSubagentReceipt,
} from "./ToolCallInspection.ts";
import type { InspectionTarget } from "./ToolRowInteractionTypes.ts";
import { toolStatusLabels } from "./ToolRowPresentation.ts";
import "./tool-row-interactions.css";

export function ToolInspection({
  client,
  sessionId,
  active,
  onFocusIn,
  onFocusOut,
}: {
  client: Pick<SessionClient, "readToolCallTranscript">;
  sessionId: string;
  active: InspectionTarget;
  onFocusIn: (event: FocusEvent) => void;
  onFocusOut: (event: FocusEvent) => void;
}) {
  const [raw, setRaw] = useState(false);
  const [showDetail, setShowDetail] = useState(false);
  const { requestId, callId, historyRevision, returned, resultStamp } = active;
  const reads = useMemo(() => {
    const read = (full: boolean) => (signal: AbortSignal) =>
      client.readToolCallTranscript(
        sessionId,
        requestId,
        callId,
        { expectedHistoryRevision: historyRevision, returned, full },
        signal,
      );
    return { preview: read(false), full: read(true) };
    // A newly recorded result invalidates both reads even when its URL hasn't changed.
    // oxlint-disable-next-line react-hooks/exhaustive-deps
  }, [client, sessionId, requestId, callId, historyRevision, returned, resultStamp]);
  const initial = useLatestRead(reads.preview);
  const preview = initial.value;
  const loading = !initial.failed && preview === undefined;
  const detail = useLatestRead(showDetail && preview?.truncated ? reads.full : null);
  const failed = detail.failed || detail.value === null;
  const transcript = detail.value ?? preview ?? null;
  const full = detail.value !== undefined && detail.value !== null;
  const canUseFallback =
    active.status === "completed" || active.status === "unknown" || active.status === "interrupted";
  const outputMissing =
    transcript === null || (transcript.output === null && !transcript.outputMarkdown?.length);
  const hasFallback =
    canUseFallback && outputMissing && Boolean(active.fallbackText || active.fallbackMarkdown);
  const output =
    transcript?.output == null
      ? null
      : active.toolName === "subagent"
        ? stripSubagentReceipt(transcript.output, active.returned)
        : transcript.output;
  const outputMarkdown = transcript?.outputMarkdown ?? null;
  const hasContent = Boolean(transcript || hasFallback);
  const presentation = useMemo(
    () =>
      buildToolInspectionPresentation(
        active.toolName,
        transcript?.input ?? null,
        output,
        active.status,
      ),
    [active.toolName, active.status, transcript?.input, output],
  );
  const status = toolStatusLabels[active.status];
  const duration = active.elapsedMs === null ? null : formatInspectionDuration(active.elapsedMs);
  const tokens = formatInspectionTokens(
    transcript?.inputTokens ?? null,
    transcript?.outputTokens ?? null,
  );
  return (
    <div class="tool-inspection" onFocusIn={onFocusIn} onFocusOut={onFocusOut}>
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
          <span class={active.status === "failed" ? "is-danger" : ""}>{status}</span>
          {duration && <span> · {duration}</span>}
          {tokens && <span class="tool-inspection-tokens"> · {tokens}</span>}
        </div>
      </header>
      {preview === null && <p class="tool-inspection-message">Tool call is no longer available.</p>}
      {initial.failed && (
        <div class="tool-inspection-message tool-inspection-error">
          <span role="status">Could not load tool call.</span>
          <button type="button" class="tool-inspection-more" onClick={initial.retry}>
            Retry
          </button>
        </div>
      )}
      {hasContent && (
        <>
          {transcript?.truncated && !full && (
            <p class="tool-inspection-note">Some call data is truncated.</p>
          )}
          {active.returned && (
            <p class="tool-inspection-note">Shown for reference; not resent to the model.</p>
          )}
          {transcript && (
            <ToolInspectionArtifacts
              presentation={presentation}
              outputMarkdown={outputMarkdown}
              askUserMarkdown={transcript.askUserMarkdown ?? null}
              raw={raw}
            />
          )}
          {hasFallback && (
            <LastKnownActivity text={active.fallbackText} markdown={active.fallbackMarkdown} />
          )}
        </>
      )}
      {!hasContent && loading && (
        <div class="tool-inspection-message" role="status">
          Loading…
        </div>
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
              aria-expanded={full}
              onClick={failed ? detail.retry : () => setShowDetail(!showDetail)}
            >
              {failed ? "Retry" : full ? "Show less" : "Show more"}
            </button>
            {showDetail && !full && (
              <span role="status">
                {failed ? " Could not load full tool call." : " Loading full tool call…"}
              </span>
            )}
          </div>
        )}
      </footer>
      {raw && (
        <div class="tool-inspection-raw">
          {transcript && (
            <InspectionSection
              key={`input:${full ? "full" : "preview"}`}
              title={active.returned ? "Original call input" : "Input"}
              text={transcript.input}
            />
          )}
          <InspectionSection
            key={`output:${full ? "full" : "preview"}`}
            title="Output"
            text={
              transcript
                ? (transcript.output ?? presentation.outputPlaceholder)
                : loading
                  ? "Loading…"
                  : "—"
            }
          />
        </div>
      )}
    </div>
  );
}

function LastKnownActivity({
  text,
  markdown,
}: {
  text: string | undefined;
  markdown: InspectionTarget["fallbackMarkdown"];
}) {
  const excerpt = inspectionTextPage(text ?? "", 0, 240);
  return (
    <section class="tool-inspection-fallback">
      <h3>Last known activity</h3>
      {markdown ? (
        <div class="tool-inspection-fallback-markdown">
          <InlineMarkdownPreview markdown={markdown} limit={240} />
        </div>
      ) : (
        <p>
          {excerpt.text}
          {excerpt.next !== null && "…"}
        </p>
      )}
    </section>
  );
}

function InspectionSection({ title, text }: { title: string; text: string }) {
  const [starts, setStarts] = useState([0]);
  const start = starts.at(-1) ?? 0;
  const page = inspectionTextPage(text, start);
  const previous = starts.length > 1 ? starts[starts.length - 2]! : null;

  return (
    <section class="tool-inspection-section">
      <h3>{title}</h3>
      <pre>{page.text}</pre>
      {(page.hasPrevious || page.next !== null) && (
        <nav class="tool-inspection-pages" aria-label={`${title} pages`}>
          <span>
            {page.start + 1}–{page.end} of {text.length} characters
          </span>
          <button
            type="button"
            class="tool-inspection-page-control"
            disabled={previous === null}
            onClick={() => previous !== null && setStarts(starts.slice(0, -1))}
          >
            Previous
          </button>
          <button
            type="button"
            class="tool-inspection-page-control"
            disabled={page.next === null}
            onClick={() => page.next !== null && setStarts([...starts, page.next])}
          >
            Next
          </button>
        </nav>
      )}
    </section>
  );
}

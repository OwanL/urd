import { useEffect, useRef, useState } from "preact/hooks";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { TranscriptToolFacts } from "../../../sessions/transcript/Messages.ts";
import { SubagentReportRequests } from "./SubagentReportRequests.ts";
import { subagentReportPreview, subagentReportText } from "./SubagentReportText.ts";

const previewLimit = 240;
const completionRetryDelays = [250, 750, 1_500, 3_000];
const previewRequests = new SubagentReportRequests(3);

interface ReportProps {
  client: SessionClient;
  sessionId: string;
  historyRevision: number;
  tool: TranscriptToolFacts;
  returned: boolean;
  visible: boolean;
  hasCompletion: boolean;
}

interface ReportText {
  text: string;
  truncated: boolean;
}

export function SubagentReport(props: ReportProps) {
  const { sessionId, historyRevision, tool, returned } = props;
  const key = JSON.stringify([sessionId, historyRevision, tool.requestId, tool.callId, returned]);
  return <Report key={key} {...props} />;
}

function Report({
  client,
  sessionId,
  historyRevision,
  tool,
  returned,
  visible,
  hasCompletion,
}: ReportProps) {
  const toggle = useRef<HTMLButtonElement>(null);
  const [preview, setPreview] = useState<ReportText | null>(null);
  const [detail, setDetail] = useState<ReportText | null>(null);
  const [expanded, setExpanded] = useState(false);
  const [error, setError] = useState(false);
  const [retry, setRetry] = useState(0);
  const ready = tool.isClosed || hasCompletion;
  const outcome = tool.outcome;
  const { requestId, callId } = tool;
  const full = expanded && preview?.truncated === true;
  const needsRead = full ? detail === null : preview === null;

  useEffect(() => {
    if (!visible || !ready || !needsRead) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    let attempts = 0;
    setError(false);

    function read() {
      const request = () =>
        client.readToolCallTranscript(
          sessionId,
          requestId,
          callId,
          { expectedHistoryRevision: historyRevision, returned, full },
          controller.signal,
        );
      void (full ? request() : previewRequests.run(controller.signal, request))
        .then((result) => {
          if (controller.signal.aborted) return;
          if (result?.output != null) {
            const report = {
              text: subagentReportText(result.output, returned, callId),
              truncated: result.truncated,
            };
            if (full) setDetail(report);
            else setPreview(report);
            return;
          }
          // The originating call can settle just before its background return is published.
          const delay = completionRetryDelays[attempts++];
          if (returned && outcome !== null && delay !== undefined) timer = setTimeout(read, delay);
          else setError(true);
        })
        .catch(() => {
          if (!controller.signal.aborted) setError(true);
        });
    }
    read();
    return () => {
      controller.abort();
      clearTimeout(timer);
    };
  }, [
    client,
    sessionId,
    historyRevision,
    requestId,
    callId,
    returned,
    visible,
    ready,
    outcome,
    hasCompletion,
    full,
    needsRead,
    retry,
  ]);

  const excerpt = preview === null ? null : subagentReportPreview(preview.text, previewLimit);
  const outcomeText = tool.interrupted
    ? "Interrupted"
    : outcome === "failed"
      ? "Failed"
      : outcome === "cancelled"
        ? "Cancelled"
        : null;
  const hasText = Boolean(preview?.text.trim());
  const canExpand = preview !== null && hasText;
  const previewText = excerpt?.replace(/\s+/gu, " ").trim() ?? "";
  const truncated = preview !== null && (preview.truncated || excerpt !== preview.text);
  const summary =
    preview === null
      ? error
        ? "Could not load report. Retry"
        : "Loading report…"
      : previewText
        ? `${previewText}${truncated ? "…" : ""}`
        : "No report";
  const label = outcomeText ? `${outcomeText}: ${summary}` : summary;
  const shownDetail = detail ?? (preview?.truncated === false ? preview : null);

  return (
    <>
      <button
        ref={toggle}
        type="button"
        class="subagent-preview subagent-preview-toggle"
        aria-expanded={canExpand ? expanded : undefined}
        aria-disabled={!canExpand && !(preview === null && error) ? "true" : undefined}
        tabIndex={!canExpand && !(preview === null && error) ? -1 : undefined}
        onClick={() => {
          if (preview === null && error) {
            setError(false);
            setRetry((value) => value + 1);
          } else if (canExpand) {
            setError(false);
            if (expanded) setDetail(null);
            setExpanded((value) => !value);
          }
        }}
      >
        {label}
      </button>
      {expanded && (
        <div class="subagent-report">
          {shownDetail !== null ? (
            <pre class="subagent-report-text" data-subagent-full="" tabIndex={0}>
              {outcomeText !== null && `${outcomeText}: `}
              {shownDetail.text}
            </pre>
          ) : error ? (
            <span class="subagent-report-status" role="status">
              Could not load full report.{" "}
              <button
                type="button"
                class="subagent-report-action"
                onClick={() => {
                  toggle.current?.focus();
                  setRetry((value) => value + 1);
                }}
              >
                Retry
              </button>
            </span>
          ) : (
            <span class="subagent-report-status" role="status">
              Loading full report…
            </span>
          )}
        </div>
      )}
    </>
  );
}

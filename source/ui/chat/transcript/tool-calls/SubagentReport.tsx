import { useEffect, useState } from "preact/hooks";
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
  const [preview, setPreview] = useState<ReportText | null>(null);
  const [error, setError] = useState(false);
  const [retry, setRetry] = useState(0);
  const ready = tool.isClosed || hasCompletion;
  const outcome = tool.outcome;
  const { requestId, callId } = tool;
  const needsRead = preview === null;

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
          { expectedHistoryRevision: historyRevision, returned, full: false },
          controller.signal,
        );
      void previewRequests
        .run(controller.signal, request)
        .then((result) => {
          if (controller.signal.aborted) return;
          if (result?.output != null) {
            const report = {
              text: subagentReportText(result.output, returned, callId),
              truncated: result.truncated,
            };
            setPreview(report);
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
  if (preview === null && error) {
    return (
      <button
        type="button"
        class="subagent-preview subagent-preview-toggle"
        onClick={() => {
          setError(false);
          setRetry((value) => value + 1);
        }}
      >
        {label}
      </button>
    );
  }
  return <div class="subagent-preview">{label}</div>;
}

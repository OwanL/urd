import { useEffect, useRef, useState } from "preact/hooks";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { TranscriptToolFacts } from "../../../sessions/transcript/Messages.ts";
import type { TranscriptMarkdown } from "../../../sessions/transcript/TranscriptProtocol.ts";
import { SubagentReportRequests } from "./SubagentReportRequests.ts";
import { InlineMarkdownPreview } from "./InlineMarkdownPreview.tsx";
import { subagentReportPreview, subagentReportText } from "./SubagentReportText.ts";

const previewLimit = 240;
const completionRetryDelays = [250, 750, 1_500, 3_000];
const previewRequests = new SubagentReportRequests(3);
const maxCachedPreviews = 200;
const previewCache = new WeakMap<SessionClient, Map<string, ReportText>>();

interface ReportProps {
  client: SessionClient;
  sessionId: string;
  historyRevision: number;
  tool: TranscriptToolFacts;
  returned: boolean;
  visible: boolean;
  hasCompletion: boolean;
  fallbackText?: string | undefined;
  fallbackMarkdown?: TranscriptMarkdown | null | undefined;
}

interface ReportText {
  text: string;
  truncated: boolean;
  markdown?: readonly TranscriptMarkdown[] | null | undefined;
}

function cacheFor(client: SessionClient) {
  let cache = previewCache.get(client);
  if (!cache) {
    cache = new Map();
    previewCache.set(client, cache);
  }
  return cache;
}

export function SubagentReport(props: ReportProps) {
  return <Report {...props} />;
}

function Report({
  client,
  sessionId,
  historyRevision,
  tool,
  returned,
  visible,
  hasCompletion,
  fallbackText,
  fallbackMarkdown,
}: ReportProps) {
  const { requestId, callId } = tool;
  const key = JSON.stringify([sessionId, historyRevision, requestId, callId, returned]);
  const cache = cacheFor(client);
  const [resolvedPreview, setResolvedPreview] = useState<{
    key: string;
    report: ReportText;
  } | null>(() => {
    const report = cache.get(key);
    return report ? { key, report } : null;
  });
  const preview = resolvedPreview?.key === key ? resolvedPreview.report : (cache.get(key) ?? null);
  const [error, setError] = useState(false);
  const [retry, setRetry] = useState(0);
  const [loaded, setLoaded] = useState(false);
  const [retrying, setRetrying] = useState(false);
  const retryButton = useRef<HTMLButtonElement>(null);
  const restoreFocus = useRef(false);
  const previewTarget = useRef<HTMLDivElement>(null);
  const ready = tool.isClosed || hasCompletion;
  const outcome = tool.outcome;

  useEffect(() => {
    if (!visible || !ready || loaded) return;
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
          if (result && (result.output != null || result.outputMarkdown?.length)) {
            const report = {
              text: subagentReportText(result.output ?? "", returned, callId),
              truncated: result.outputTruncated ?? result.truncated,
              markdown: result.outputMarkdown,
            };
            const cache = cacheFor(client);
            cache.delete(key);
            cache.set(key, report);
            if (cache.size > maxCachedPreviews) cache.delete(cache.keys().next().value!);
            const hadFocus = restoreFocus.current || document.activeElement === retryButton.current;
            restoreFocus.current = false;
            setResolvedPreview({ key, report });
            setError(false);
            setRetrying(false);
            setLoaded(true);
            if (hadFocus) requestAnimationFrame(() => previewTarget.current?.focus());
            return;
          }
          const delay = completionRetryDelays[attempts++];
          if (returned && outcome !== null && delay !== undefined) timer = setTimeout(read, delay);
          else {
            if (preview === null) setError(true);
            setRetrying(false);
            setLoaded(true);
          }
        })
        .catch(() => {
          if (!controller.signal.aborted) {
            if (preview === null) setError(true);
            setRetrying(false);
            setLoaded(true);
          }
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
    key,
    returned,
    visible,
    ready,
    outcome,
    hasCompletion,
    loaded,
    preview,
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
  const fallback = fallbackMarkdown ? (
    <InlineMarkdownPreview markdown={fallbackMarkdown} limit={previewLimit} />
  ) : (
    (fallbackText ?? "").replace(/\s+/gu, " ").trim()
  );
  const body =
    preview === null ? (
      fallback || (error ? "Could not load report." : "Loading report…")
    ) : preview.markdown?.length ? (
      <InlineMarkdownPreview
        blocks={preview.markdown}
        limit={previewLimit}
        truncated={preview.truncated}
      />
    ) : previewText ? (
      `${previewText}${truncated ? "…" : ""}`
    ) : (
      "No report"
    );
  return (
    <div class="subagent-preview" ref={previewTarget} tabIndex={-1}>
      {outcomeText ? `${outcomeText}: ` : ""}
      {body}
      {(error || retrying) && preview === null && (
        <button
          type="button"
          ref={retryButton}
          class="subagent-report-action"
          disabled={retrying}
          aria-busy={retrying || undefined}
          onClick={() => {
            restoreFocus.current = document.activeElement === retryButton.current;
            setError(false);
            setRetrying(true);
            setLoaded(false);
            setRetry((value) => value + 1);
          }}
        >
          Retry
        </button>
      )}
    </div>
  );
}

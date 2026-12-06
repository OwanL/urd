import { useEffect, useState } from "preact/hooks";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { PendingInputPreview } from "../../sessions/SessionSnapshot.ts";
import type { PendingUserMessagePresentation } from "../../sessions/transcript/TranscriptProtocol.ts";
import { MarkdownContent } from "./TranscriptMarkdown.tsx";
import { TranscriptUserImages } from "./TranscriptUserImages.tsx";
import type { ViewportActivity } from "./ViewportActivity.ts";
import "./content.css";

// A claimed input occupies its transcript position while the request is prepared.
// It is not yet part of history and does not have transcript actions or source anchors.
export function ClaimedUserMessage({
  client,
  sessionId,
  input,
  viewport,
}: {
  client: SessionClient;
  sessionId: string;
  input: PendingInputPreview;
  viewport: ViewportActivity;
}) {
  const { submissionId, preview } = input;
  const [presentation, setPresentation] = useState<PendingUserMessagePresentation | null>(null);
  const [unavailable, setUnavailable] = useState(false);
  useEffect(() => {
    const controller = new AbortController();
    void client.getPendingUserMessagePresentation(sessionId, submissionId, controller.signal).then(
      (value) => {
        if (!controller.signal.aborted) setPresentation(value);
      },
      () => {
        if (!controller.signal.aborted) setUnavailable(true);
      },
    );
    return () => controller.abort();
  }, [client, sessionId, submissionId]);

  const blocks = presentation?.markdown ?? [];
  const images = presentation?.images ?? [];
  const showPreview = !blocks.length && (!presentation || presentation.truncated);
  // A supplementary scalar can leave a truncated 256-unit preview at 255 units.
  const previewTruncated = presentation?.truncated || preview.length >= 255;
  return (
    <div class="transcript-block-content">
      <TranscriptUserImages images={images} sessionId={sessionId} viewport={viewport} />
      {blocks.map((markdown) => (
        <div class="message message-user" key={markdown.id}>
          <div class="markdown-renderer">
            <MarkdownContent markdown={markdown} renderImage={unavailableInlineImage} />
          </div>
        </div>
      ))}
      {showPreview && (preview || !images.length) && (
        <div class="message message-user">
          <div class="markdown-renderer">
            {preview ? (
              <span data-text-kind="literal">
                {preview}
                {previewTruncated && <span aria-label="Message preview truncated">…</span>}
              </span>
            ) : (
              <span role="status">
                {unavailable || presentation?.truncated
                  ? "Message preview unavailable"
                  : "Loading message…"}
              </span>
            )}
          </div>
        </div>
      )}
    </div>
  );
}

// User markdown never loads an inline image; attachments have separate stored metadata.
function unavailableInlineImage(_key: string | undefined, alt: string) {
  return (
    <span class="stored-user-image">
      <span role="status">{alt ? `${alt} (image unavailable)` : "Image unavailable"}</span>
    </span>
  );
}

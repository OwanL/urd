import { useCallback } from "preact/hooks";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { PendingInputPreview } from "../../sessions/SessionSnapshot.ts";
import { useLatestRead } from "../useLatestRead.ts";
import { MarkdownContent, UserMarkdownBubble } from "./markdown/TranscriptMarkdown.tsx";
import { TranscriptUserImages } from "./images/TranscriptUserImages.tsx";
import type { ViewportActivity } from "./viewport/ViewportActivity.ts";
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
  const read = useCallback(
    (signal: AbortSignal) =>
      client.getPendingUserMessagePresentation(sessionId, submissionId, signal),
    [client, sessionId, submissionId],
  );
  const { value: presentation, failed: unavailable } = useLatestRead(read);

  const blocks = presentation?.markdown ?? [];
  const images = presentation?.images ?? [];
  const showPreview = !blocks.length && (!presentation || presentation.truncated);
  // A supplementary scalar can leave a truncated 256-unit preview at 255 units.
  const previewTruncated = presentation?.truncated || preview.length >= 255;
  return (
    <div class="transcript-block-content">
      <TranscriptUserImages images={images} sessionId={sessionId} viewport={viewport} />
      {blocks.map((markdown, index) => (
        <UserMarkdownBubble
          key={markdown.id}
          markdown={markdown}
          first={index === 0}
          last={index === blocks.length - 1}
        >
          <MarkdownContent markdown={markdown} renderImage={unavailableInlineImage} />
        </UserMarkdownBubble>
      ))}
      {showPreview && (preview || !images.length) && (
        <div class="message message-user" data-multiline={preview.includes("\n") || undefined}>
          <div class="markdown-renderer transcript-markdown">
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

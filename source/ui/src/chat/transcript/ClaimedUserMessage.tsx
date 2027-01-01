import { useCallback } from "preact/hooks";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { PendingInputPreview } from "../../sessions/SessionSnapshot.ts";
import { useLatestRead } from "../useLatestRead.ts";
import { MarkdownContent } from "./markdown/TranscriptMarkdown.tsx";
import { UserMessageBubble } from "./UserMessageBubble.tsx";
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
  const attachments = images.length > 0 && (
    <TranscriptUserImages images={images} sessionId={sessionId} viewport={viewport} />
  );
  const showPreview = (!presentation || presentation.truncated) && (preview || !images.length);
  // A supplementary scalar can leave a truncated 256-unit preview at 255 units.
  const previewTruncated = presentation?.truncated || preview.length >= 255;
  return (
    <div class="transcript-block-content">
      {blocks.map((markdown, index) => (
        <UserMessageBubble
          key={markdown.id}
          first={index === 0}
          last={index === blocks.length - 1}
          multiline={markdown.geometry.lineBreaks > 0}
          images={index === 0 && attachments}
        >
          <MarkdownContent markdown={markdown} renderImage={unavailableInlineImage} />
        </UserMessageBubble>
      ))}
      {!blocks.length && (
        <UserMessageBubble images={attachments} multiline={preview.includes("\n")}>
          {showPreview && (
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
          )}
        </UserMessageBubble>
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

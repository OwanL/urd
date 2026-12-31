import type { ComponentChildren } from "preact";
import {
  submissionPreview,
  type UserMessageSubmission,
} from "../../sessions/inputs/UserMessageSubmission.ts";
import type { PromptPreview } from "../prompt-queue/usePromptQueue.ts";
import { TranscriptUserImages } from "./images/TranscriptUserImages.tsx";
import { ViewportActivity } from "./viewport/ViewportActivity.ts";

// Between transcript windows only show thumbnails. Let the live row load the originals.
const inactive = new ViewportActivity();

export function SubmittedPrompt({
  prompt,
  sessionId,
  viewport = inactive,
}: {
  prompt: PromptPreview;
  sessionId: string;
  viewport?: ViewportActivity;
}) {
  return (
    <SubmissionPreview submission={prompt}>
      {prompt.images.length === prompt.imageIds?.length && (
        <TranscriptUserImages
          images={prompt.images}
          sessionId={sessionId}
          viewport={viewport}
          submissionId={prompt.submissionId}
          historyRevision={prompt.expectedHistoryRevision}
        />
      )}
    </SubmissionPreview>
  );
}

// Render the original text literally until the server supplies formatted blocks.
export function SubmissionPreview({
  submission,
  children,
}: {
  submission: UserMessageSubmission;
  children?: ComponentChildren;
}) {
  const text = children ? submission.text : submissionPreview(submission);
  return (
    <div class="transcript-block-content">
      {children}
      {text.trim() && (
        <div class="message message-user" data-multiline={text.includes("\n") || undefined}>
          <div class="transcript-markdown message-text">{text}</div>
        </div>
      )}
    </div>
  );
}

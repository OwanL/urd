import type { ComponentChildren } from "preact";
import {
  submissionPreview,
  type UserMessageSubmission,
} from "../../sessions/inputs/UserMessageSubmission.ts";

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

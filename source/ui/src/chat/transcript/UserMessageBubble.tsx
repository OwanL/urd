import type { ComponentChildren } from "preact";

// Keep fragments independently measurable and selectable, even when only part
// of the message is mounted in the transcript window.
export function UserMessageBubble({
  first = true,
  last = true,
  multiline = false,
  images,
  children,
}: {
  first?: boolean;
  last?: boolean;
  multiline?: boolean;
  images?: ComponentChildren;
  children?: ComponentChildren;
}) {
  if (!images && !children) return null;
  return (
    <div
      class="message message-user"
      data-multiline={!first || !last || (multiline && !!children) || undefined}
      data-joins-before={!first || undefined}
      data-joins-after={!last || undefined}
    >
      {images && <div class="transcript-user-images">{images}</div>}
      {children}
    </div>
  );
}

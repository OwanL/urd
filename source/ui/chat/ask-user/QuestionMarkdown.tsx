import type { TranscriptMarkdown } from "../../sessions/transcript/TranscriptProtocol.ts";
import { MarkdownContent } from "../transcript/TranscriptMarkdown.tsx";
import { InlineMarkdownPreview } from "../transcript/tool-calls/InlineMarkdownPreview.tsx";

// Question images are not captured as transcript attachments.
function unavailableImage(_key: string | undefined, alt: string) {
  return <span>{alt ? `${alt} (image unavailable)` : "Image unavailable"}</span>;
}

export function QuestionMarkdown({
  text,
  blocks,
  inline = false,
  pending = false,
}: {
  text: string;
  blocks?: readonly TranscriptMarkdown[] | null | undefined;
  inline?: boolean;
  pending?: boolean;
}) {
  if (!blocks?.length) return <>{text}</>;
  if (inline)
    return (
      <InlineMarkdownPreview blocks={blocks} limit={Number.MAX_SAFE_INTEGER} includeImageAlt />
    );
  return (
    <>
      {blocks.map((block, index) => (
        <MarkdownContent
          key={index}
          markdown={block}
          browserLinks={pending ? "question" : undefined}
          renderImage={unavailableImage}
        />
      ))}
    </>
  );
}

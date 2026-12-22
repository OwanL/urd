import type { UserQuestion } from "../../sessions/inputs/UserQuestion.ts";
import type { TranscriptMarkdown } from "../../sessions/transcript/TranscriptProtocol.ts";
import { TranscriptImage } from "../transcript/images/TranscriptImage.tsx";
import { MarkdownContent } from "../transcript/markdown/TranscriptMarkdown.tsx";
import type { ViewportActivity } from "../transcript/viewport/ViewportActivity.ts";
import { InlineMarkdownPreview } from "../transcript/tool-calls/InlineMarkdownPreview.tsx";

export function QuestionMarkdown({
  text,
  blocks,
  inline = false,
  pending = false,
  contextQuestion,
  viewport,
}: {
  text: string;
  blocks?: readonly TranscriptMarkdown[] | null | undefined;
  inline?: boolean;
  pending?: boolean;
  contextQuestion?: UserQuestion;
  viewport?: ViewportActivity | undefined;
}) {
  if (!blocks?.length) return <>{text}</>;
  if (inline)
    return (
      <InlineMarkdownPreview blocks={blocks} limit={Number.MAX_SAFE_INTEGER} includeImageAlt />
    );

  function renderImage(key: string | undefined, alt: string, canOpen: boolean) {
    const image = contextQuestion?.contextImages?.find((item) => item.key === key);
    if (!contextQuestion || !image || !viewport)
      return <span>{alt ? `${alt} (image unavailable)` : "Image unavailable"}</span>;
    return (
      <TranscriptImage
        sessionId={contextQuestion.askingSessionId}
        source={{ kind: "question", questionId: contextQuestion.id, ...image }}
        alt={alt}
        canOpen={canOpen}
        viewport={viewport}
      />
    );
  }

  return (
    <>
      {blocks.map((block, index) => (
        <MarkdownContent
          key={index}
          markdown={block}
          browserLinks={pending ? "question" : undefined}
          renderImage={renderImage}
        />
      ))}
    </>
  );
}

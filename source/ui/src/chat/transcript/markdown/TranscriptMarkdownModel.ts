import type { MarkdownValueKind } from "../../../markdown-rendering/MarkdownRenderModel.ts";
import type { TranscriptMarkdown } from "../../../sessions/transcript/TranscriptProtocol.ts";

export function transcriptMarkdownValue(
  markdown: TranscriptMarkdown,
  context: number,
  kind: MarkdownValueKind,
): string | undefined {
  const value = markdown.values.find(
    (candidate) => candidate.context === context && candidate.kind === kind,
  );
  return value?.text;
}

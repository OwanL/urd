import type { MarkdownValueKind } from "../../markdown-rendering/MarkdownRenderModel.ts";
import type { ProjectedTranscriptMarkdown } from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";

export type ProjectedMarkdownValues = ReadonlyMap<string, string>;

// Only an absent field can yield undefined. A keyed field is the complete,
// verified string before staging starts; it is not an optional render hint.
export function projectedMarkdownValue(
  values: ProjectedMarkdownValues,
  markdown: ProjectedTranscriptMarkdown,
  context: number,
  kind: MarkdownValueKind,
): string | undefined {
  const value = markdown.values.find(
    (candidate) => candidate.context === context && candidate.kind === kind,
  );
  if (!value) return undefined;
  if (value.key == null) return value.text;
  const resolved = values.get(value.key);
  if (resolved === undefined) throw new Error("Projected Markdown metadata was not resolved.");
  return resolved;
}

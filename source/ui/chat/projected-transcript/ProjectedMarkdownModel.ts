import type { MarkdownValueKind } from "../../markdown-rendering/MarkdownRenderModel.ts";
import type {
  ProjectedMarkdownValue,
  ProjectedTranscriptBlock,
  ProjectedTranscriptMarkdown,
} from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";

type Fragments = Map<number, { text: string; continued: boolean } | null>;

export type ProjectedMarkdownValues = ReadonlyMap<string, Fragments>;

function valueKey(markdown: ProjectedTranscriptMarkdown, value: ProjectedMarkdownValue): string {
  return JSON.stringify([
    markdown.representationVersion,
    markdown.identity.entryId,
    markdown.identity.messageId,
    value.source.start,
    value.source.end,
    value.kind,
    value.key,
  ]);
}

export function projectedMarkdownValues(
  blocks: readonly ProjectedTranscriptBlock[],
): ProjectedMarkdownValues {
  const result = new Map<string, Fragments>();
  for (const block of blocks) {
    const markdown = block.markdown;
    if (!markdown || markdown.kind !== "value") continue;
    for (const value of markdown.values) {
      if (value.key == null) continue;
      const key = valueKey(markdown, value);
      const fragments = result.get(key) ?? new Map();
      result.set(key, fragments);
      const part = value.part ?? 0;
      const fragment = { text: value.text, continued: value.continued ?? false };
      if (!Number.isSafeInteger(part) || part < 0) continue;
      if (fragments.has(part)) {
        const previous = fragments.get(part);
        if (
          !previous ||
          previous.text !== fragment.text ||
          previous.continued !== fragment.continued
        )
          fragments.set(part, null);
      } else {
        fragments.set(part, fragment);
      }
    }
  }
  return result;
}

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
  const fragments = values.get(valueKey(markdown, value));
  if (!fragments || fragments.size === 0) return undefined;
  const parts: string[] = [];
  for (let part = 0; part < fragments.size; part++) {
    const fragment = fragments.get(part);
    if (!fragment || fragment.continued !== part < fragments.size - 1) return undefined;
    parts.push(fragment.text);
  }
  return parts.join("");
}

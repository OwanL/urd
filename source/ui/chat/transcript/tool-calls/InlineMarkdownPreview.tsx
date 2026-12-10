import type { ComponentChildren } from "preact";
import type { TranscriptMarkdown } from "../../../sessions/transcript/TranscriptProtocol.ts";

function contextAt(markdown: TranscriptMarkdown, index: number) {
  return index > 0 ? markdown.contexts[index - 1] : undefined;
}

function ignored(markdown: TranscriptMarkdown, context: number, includeImageAlt: boolean): boolean {
  let current = context;
  while (current > 0) {
    const node = contextAt(markdown, current);
    if (!node) return true;
    if (node.kind === "image" && !includeImageAlt) return true;
    current = node.parent ?? 0;
  }
  return false;
}

function formatted(markdown: TranscriptMarkdown, context: number, children: ComponentChildren) {
  let current = context;
  let strong = false;
  let emphasis = false;
  let code = false;
  while (current > 0) {
    const node = contextAt(markdown, current);
    if (!node) break;
    strong ||= node.kind === "strong";
    emphasis ||= node.kind === "emphasis";
    code ||= node.kind === "inlineCode" || node.kind === "code";
    current = node.parent ?? 0;
  }
  let result = children;
  if (code) result = <code>{result}</code>;
  if (emphasis) result = <em>{result}</em>;
  if (strong) result = <strong>{result}</strong>;
  return result;
}

function contentContext(markdown: TranscriptMarkdown, context: number) {
  let current = context;
  let content = 0;
  while (current > 0) {
    const node = contextAt(markdown, current);
    if (!node) break;
    if (["paragraph", "heading", "item", "codeLine", "cell"].includes(node.kind)) content = current;
    current = node.parent ?? 0;
  }
  return content;
}

export function InlineMarkdownPreview({
  markdown,
  blocks,
  limit,
  truncated = false,
  includeImageAlt = false,
}: {
  markdown?: TranscriptMarkdown | null;
  blocks?: readonly TranscriptMarkdown[] | null;
  limit: number;
  truncated?: boolean;
  includeImageAlt?: boolean;
}) {
  const source = blocks ?? (markdown ? [markdown] : []);
  let remaining = limit;
  let didTruncate = false;
  const pieces: ComponentChildren[] = [];
  let previousBlockContext: string | null = null;
  for (const block of source) {
    for (const item of block.text) {
      if (ignored(block, item.context, includeImageAlt) || item.kind === "thematicBreak") continue;
      const blockContext = `${block.id}:${contentContext(block, item.context)}`;
      if (previousBlockContext !== null && blockContext !== previousBlockContext) pieces.push(" ");
      previousBlockContext = blockContext;
      const text =
        item.kind === "softBreak" || item.kind === "hardBreak"
          ? " "
          : item.text.replace(/\s+/gu, " ");
      if (!text) continue;
      if (remaining <= 0) {
        didTruncate = true;
        break;
      }
      const value = text.slice(0, remaining);
      if (value.length < text.length) didTruncate = true;
      remaining -= value.length;
      pieces.push(formatted(block, item.context, value));
    }
    if (remaining <= 0) break;
  }
  return (
    <>
      {pieces}
      {truncated || didTruncate ? "…" : ""}
    </>
  );
}

// Shared Markdown vocabulary and source coordinates.
export type MarkdownElementKind =
  | "document"
  | "paragraph"
  | "heading"
  | "quote"
  | "list"
  | "item"
  | "code"
  | "codeLine"
  | "table"
  | "row"
  | "cell"
  | "emphasis"
  | "strong"
  | "inlineCode"
  | "link"
  | "thematicBreak"
  | "image";
export type MarkdownTextKind =
  | "text"
  | "literal"
  | "code"
  | "softBreak"
  | "hardBreak"
  | "thematicBreak";
export type MarkdownSourceMapping = "exact" | "containing" | "container";
export type MarkdownValueKind =
  | "destination"
  | "title"
  | "language"
  | "fenceInfo"
  | "orderedStart"
  | "imageKey";

export function isMarkdownImageKey(value: string | undefined): value is string {
  return value?.length === 64 && /^[a-f0-9]+$/u.test(value);
}

// Half-open UTF-8 byte ranges in the original source; never JS string indices.
export interface MarkdownSourceRange {
  readonly start: number;
  readonly end: number;
}

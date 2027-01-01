import type {
  TranscriptBlock,
  TranscriptMarkdown,
  TranscriptMarkdownText,
} from "../../../sessions/transcript/TranscriptProtocol.ts";
import { transcriptMarkdownValue } from "./TranscriptMarkdownModel.ts";

// The server emits the next paragraph as a separate block. Require a single
// newline between them so a literal pipe after a blank line stays visible.
export function followsTable(previous: TranscriptBlock | undefined, block: TranscriptBlock) {
  return (
    previous?.entryOrder === block.entryOrder &&
    previous.markdown?.contexts[0]?.kind === "table" &&
    block.markdown?.source.start === previous.markdown.source.end + 1
  );
}

// Only project an ambiguous plain-text suffix. Never manufacture a link context
// or feed a guessed destination into navigation or the browser link policy.
const pendingLink = /(?:^|(?<=[\s(*_~"'“‘]))\[([^\[\]\r\n]*)(?:\](?:\(([^\[\]\r\n]*))?)?$/u;
const encoder = new TextEncoder();

function pendingDestination(value: string) {
  // Parentheses inside a path don't close the Markdown link. Stop guessing
  // on a literal space unless it can still introduce a quoted title.
  let depth = 0;
  for (let i = 0; i < value.length; i++) {
    const c = value[i];
    if (c === "(") depth++;
    if (c === ")") {
      if (!depth) return false;
      depth--;
    }
    if (c === " " || c === "\t")
      return depth === 0 && /^[ \t]+(?:"[^"]*"?|'[^']*'?)?$/u.test(value.slice(i));
  }
  return true;
}

function exactText(piece: TranscriptMarkdownText) {
  return piece.kind === "text" && (!piece.mapping || piece.mapping === "exact");
}

function textSlice(piece: TranscriptMarkdownText, from: number, to: number) {
  const text = piece.text.slice(from, to);
  const start = piece.source.start + encoder.encode(piece.text.slice(0, from)).length;
  return { ...piece, text, source: { start, end: start + encoder.encode(text).length } };
}

// Only predict a single, unfinished delimiter in exact paragraph text. The
// formatter can split off a trailing underscore while an identifier streams.
function pendingInlineCode(markdown: TranscriptMarkdown) {
  const { contexts, text } = markdown;
  const first = text.findLastIndex((piece) => piece.text.includes("`"));
  const opening = text[first];
  if (!opening) return;
  const paragraph = contexts[opening.context - 1];
  if (paragraph?.kind !== "paragraph") return;
  const match = /^([^`]*)(`{1,2})[^`\r\n]*$/u.exec(opening.text);
  if (!match) return;
  const prefix = match[1]!;
  const marker = match[2]!;
  const previous = text[first - 1];
  if (
    !prefix &&
    opening.source.start !== paragraph.sourceStart &&
    !(
      previous?.kind === "softBreak" ||
      previous?.kind === "hardBreak" ||
      (previous?.source.end === opening.source.start && /\s$/u.test(previous.text))
    )
  )
    return;
  if (prefix.endsWith("\\")) return;

  for (let i = first; i < text.length; i++) {
    const piece = text[i]!;
    if (
      piece.context !== opening.context ||
      !exactText(piece) ||
      (i > first && (text[i - 1]!.source.end !== piece.source.start || /[\r\n]/u.test(piece.text)))
    )
      return;
  }
  const code = textSlice(opening, prefix.length + marker.length, opening.text.length);
  if (!code.text && first === text.length - 1) return;
  const visible = text.slice(0, first);
  if (prefix) visible.push(textSlice(opening, 0, prefix.length));
  const textStart = visible.length;
  const context = contexts.length + 1;
  if (code.text) visible.push({ ...code, context });
  for (let i = first + 1; i < text.length; i++) visible.push({ ...text[i]!, context });
  const sourceStart = code.source.start - marker.length;
  return {
    ...markdown,
    contexts: [
      ...contexts,
      { kind: "inlineCode" as const, parent: opening.context, sourceStart, textStart },
    ],
    text: visible,
  };
}

// The formatter splits ** from plain text, then briefly parses **word* as
// a literal star and emphasis. Keep one strong run through both stages.
function pendingStrong(markdown: TranscriptMarkdown, tail: TranscriptMarkdownText) {
  const { contexts, text } = markdown;
  const marker = text.at(-2);
  const last = contexts[tail.context - 1];
  const closing = last?.kind === "emphasis";
  if (
    marker?.text !== (closing ? "*" : "**") ||
    !exactText(marker) ||
    !exactText(tail) ||
    tail.source.start !== marker.source.start + 2 ||
    !/^[\p{L}\p{N}][^*\r\n]*$/u.test(tail.text)
  )
    return;
  const parent = marker.context;
  const paragraph = contexts[parent - 1];
  const previous = text.at(-3);
  if (
    paragraph?.kind !== "paragraph" ||
    (marker.source.start !== paragraph.sourceStart &&
      !(previous?.source.end === marker.source.start && /\s$/u.test(previous.text)))
  )
    return;
  if (closing) {
    if (
      last.parent !== parent ||
      last !== contexts.at(-1) ||
      last.textStart !== text.length - 1 ||
      last.sourceStart !== marker.source.end ||
      tail.source.end + 1 !== markdown.source.end
    )
      return;
  } else if (tail.context !== parent) return;

  const shown = closing ? contexts.slice(0, -1) : [...contexts];
  shown.push({
    kind: "strong",
    parent,
    sourceStart: marker.source.start,
    textStart: text.length - 2,
  });
  return {
    ...markdown,
    contexts: shown,
    text: [...text.slice(0, -2), { ...tail, context: shown.length }],
  };
}

// A partial closing fence gets its own code line and a generated, zero-byte LF.
// Once a real newline arrives the backticks are literal code.
function pendingFence(markdown: TranscriptMarkdown, tail: TranscriptMarkdownText) {
  const { text, contexts, source } = markdown;
  const ticks = text.at(-2);
  if (
    tail.text !== "\n" ||
    tail.mapping !== "container" ||
    tail.source.start !== source.end ||
    tail.source.end !== source.end ||
    (ticks?.text !== "`" && ticks?.text !== "``")
  )
    return false;

  const line = contexts.at(-1);
  return (
    line?.kind === "codeLine" &&
    line.parent !== undefined &&
    (line.textStart ?? 0) === text.length - 2 &&
    line.sourceStart === ticks.source.start &&
    ticks.kind === "code" &&
    (!ticks.mapping || ticks.mapping === "exact") &&
    ticks.source.end === source.end &&
    ticks.context === contexts.length &&
    tail.context === ticks.context &&
    transcriptMarkdownValue(markdown, line.parent, "fenceInfo") !== undefined
  );
}

// Leave the header in place while the separator streams. Only the formatter
// decides when the two lines actually form a table.
function pendingTableSeparator(markdown: TranscriptMarkdown, tail: TranscriptMarkdownText) {
  const { text, contexts } = markdown;
  const header = text.at(-3);
  const newline = text.at(-2);
  const paragraph = contexts.at(-1);
  if (
    !header ||
    !exactText(header) ||
    !exactText(tail) ||
    newline?.kind !== "softBreak" ||
    newline.context !== tail.context ||
    header.context !== tail.context ||
    tail.context !== contexts.length ||
    paragraph?.kind !== "paragraph" ||
    paragraph.parent ||
    header.source.start !== paragraph.sourceStart ||
    header.source.end !== newline.source.start ||
    newline.source.end !== tail.source.start ||
    !header.text.startsWith("|") ||
    !header.text.endsWith("|") ||
    header.text.includes("\\")
  )
    return false;

  const labels = header.text.slice(1, -1).split("|");
  if (labels.length < 2 || labels.some((label) => !label.trim())) return false;
  const cells = tail.text.slice(1).split("|");
  if (cells.length > labels.length) return false;
  return cells.every((value, index) => {
    const cell = value.trim();
    if (index === cells.length - 1 && (!cell || cell === ":")) return true;
    return /^:?-+:?$/u.test(cell);
  });
}

export function streamingMarkdown(
  markdown: TranscriptMarkdown,
  afterTable: boolean,
): TranscriptMarkdown | null {
  const { text, contexts } = markdown;
  const tail = text.at(-1);
  if (!tail) return markdown;
  if (tail.kind === "code") {
    if (!pendingFence(markdown, tail)) return markdown;
    return { ...markdown, contexts: contexts.slice(0, -1), text: text.slice(0, -2) };
  }
  if (tail.text.startsWith("|") && pendingTableSeparator(markdown, tail))
    return { ...markdown, text: text.slice(0, -2) };
  if (!afterTable && !text.some((piece) => piece.text.includes("[")))
    return pendingInlineCode(markdown) ?? pendingStrong(markdown, tail) ?? markdown;

  // Treat formatted runs as opaque. An angle-bracket destination can
  // temporarily parse as an autolink before its outer link closes.
  function paragraphOf(piece: TranscriptMarkdownText) {
    const context = contexts[piece.context - 1];
    if (context?.kind === "paragraph") return piece.context;
    if (
      context?.kind === "strong" ||
      context?.kind === "emphasis" ||
      context?.kind === "inlineCode" ||
      (context?.kind === "link" && piece.mapping === "containing")
    )
      return context.parent;
  }
  const paragraph = paragraphOf(tail);
  if (!paragraph || contexts[paragraph - 1]?.kind !== "paragraph") return markdown;
  const runs: string[] = [];
  for (let i = text.length - 1; i >= 0; i--) {
    const piece = text[i]!;
    if (paragraphOf(piece) !== paragraph) break;
    if (piece.kind === "softBreak" || piece.kind === "hardBreak") {
      runs.push("\n");
      break;
    }
    if (piece.context === paragraph) {
      if (!exactText(piece)) break;
      const next = text[i + 1];
      if (next?.context === paragraph && next.source.start !== piece.source.end) break;
      runs.push(piece.text);
    } else runs.push("\uFFFC");
  }
  const first = text.length - runs.length;
  const suffix = runs.reverse().join("");
  if (afterTable && contexts.length === 1 && first === 0 && /^\|[ \t]*$/u.test(suffix)) return null;
  const match = pendingLink.exec(suffix);
  if (
    !match ||
    (match.index === 0 && text[first]!.source.start !== contexts[paragraph - 1]!.sourceStart)
  )
    return markdown;
  if (match[2] && !pendingDestination(match[2])) return markdown;

  // Preserve the parser's run indices for inline contexts. An isolated '['
  // becomes an empty run; a bracket within plain text splits its byte range.
  const visible = text.slice(0, first);
  let bracket = match.index;
  let end = bracket + 1 + match[1]!.length;
  let splitAt: number | undefined;
  for (let i = 0; end > 0 && i < runs.length; i++) {
    const piece = text[first + i]!;
    const length = runs[i]!.length;
    if (bracket >= length || (bracket < 0 && end >= length)) visible.push(piece);
    else {
      if (bracket > 0 || (bracket === 0 && length === 1))
        visible.push(textSlice(piece, 0, bracket));
      const start = Math.max(0, bracket + 1);
      if (start < Math.min(length, end)) {
        if (bracket > 0) splitAt = first + i;
        visible.push(textSlice(piece, start, end));
      }
    }
    bracket -= length;
    end -= length;
  }
  // Contexts are in source order. Trim the destination's elements as well
  // as its text, and account for a split before any formatted label runs.
  const firstHidden = visible.length - (splitAt === undefined ? 0 : 1);
  const shown = [];
  for (const context of contexts) {
    const at = context.textStart ?? 0;
    if (at >= firstHidden) break;
    shown.push(splitAt !== undefined && at > splitAt ? { ...context, textStart: at + 1 } : context);
  }
  return { ...markdown, text: visible, contexts: shown };
}

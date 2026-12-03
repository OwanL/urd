import type {
  ProjectedTranscriptAnchor,
  ProjectedTranscriptPosition,
} from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";
import { sourceStart, type ProjectedItem } from "./ProjectedLayout.ts";

const pieceSelector = "[data-projected-source-mapping]";
const utf8 = new TextEncoder();

export function utf8Index(text: string, bytes: number): number {
  let index = 0;
  for (const scalar of text) {
    const point = scalar.codePointAt(0)!;
    bytes -= point <= 0x7f ? 1 : point <= 0x7ff ? 2 : point <= 0xffff ? 3 : 4;
    if (bytes < 0) break;
    index += scalar.length;
  }
  return index;
}

function scalarStart(text: string, index: number): number {
  const unit = text.charCodeAt(index);
  return unit >= 0xdc00 && unit <= 0xdfff && index > 0 ? index - 1 : index;
}

function textBounds(text: Text, index: number): DOMRect | undefined {
  if (!text.length) return undefined;
  const range = text.ownerDocument.createRange();
  const start = scalarStart(text.data, Math.min(index, text.length - 1));
  range.setStart(text, start);
  range.setEnd(text, start + ((text.data.codePointAt(start) ?? 0) > 0xffff ? 2 : 1));
  return range.getBoundingClientRect();
}

function exactText(piece: HTMLElement): Text | null {
  if (piece.dataset.projectedSourceMapping !== "exact") return null;
  const child = piece.firstChild;
  return child?.nodeType === Node.TEXT_NODE && child === piece.lastChild ? (child as Text) : null;
}

function firstCharacterAt(text: Text, top: number): number {
  let low = 0;
  let high = text.length - 1;
  while (low < high) {
    const middle = (low + high) >>> 1;
    if ((textBounds(text, middle)?.bottom ?? top) > top) high = middle;
    else low = middle + 1;
  }
  return scalarStart(text.data, low);
}

export function anchorPoint(row: HTMLElement, anchor: ProjectedTranscriptAnchor | null): number {
  if (!anchor) return row.getBoundingClientRect().top;
  for (const piece of row.querySelectorAll<HTMLElement>(pieceSelector)) {
    const start = Number(piece.dataset.projectedSourceStart);
    const end = Number(piece.dataset.projectedSourceEnd);
    if (
      anchor.before
        ? anchor.utf8Offset <= start || anchor.utf8Offset > end
        : anchor.utf8Offset < start || anchor.utf8Offset >= end
    )
      continue;
    const text = exactText(piece);
    if (text) {
      const distance = anchor.utf8Offset - start;
      const index = utf8Index(text.data, distance);
      // Before-affinity at a slice boundary keeps the preceding visual line.
      const character = anchor.before && index > 0 ? index - 1 : index;
      return textBounds(text, character)?.top ?? piece.getBoundingClientRect().top;
    }
    const rect = piece.getClientRects()[0];
    if (rect) return rect.top;
  }
  return row.getBoundingClientRect().top;
}

export function captureReadingPoint(
  row: HTMLElement,
  item: ProjectedItem,
  top: number,
): ProjectedTranscriptPosition {
  const y = row.getBoundingClientRect().top;
  const entry = item.row.entry.entry;
  if (top > y) {
    for (const piece of row.querySelectorAll<HTMLElement>(pieceSelector)) {
      const bounds = piece.getBoundingClientRect();
      if (bounds.bottom <= top) continue;
      const start = Number(piece.dataset.projectedSourceStart);
      const text = exactText(piece);
      if (text?.length) {
        const index = firstCharacterAt(text, top);
        const line = textBounds(text, index);
        if (line && line.height > 0) {
          return {
            followsLatest: false,
            target: {
              kind: "anchor",
              entry,
              utf8Offset: start + utf8.encode(text.data.slice(0, index)).length,
            },
            viewportOffset: line.top - top,
          };
        }
      }
      const firstLine = piece.getClientRects()[0];
      if (firstLine)
        return {
          followsLatest: false,
          target: { kind: "anchor", entry, utf8Offset: start },
          viewportOffset: firstLine.top - top,
        };
    }
  }
  const target = {
    kind: "anchor",
    entry,
    utf8Offset: sourceStart(item),
    ...(item.block.kind === "workedFor" ? { before: true } : {}),
  } as const;
  return { followsLatest: false, target, viewportOffset: anchorPoint(row, target) - top };
}

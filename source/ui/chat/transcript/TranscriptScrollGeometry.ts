import type {
  TranscriptAnchor,
  TranscriptWindow,
} from "../../sessions/transcript/TranscriptProtocol.ts";
import type { BlockRange, TranscriptItem } from "./TranscriptLayout.ts";

const maximumScrollHeight = 8_000_000;
const entryHeaderWeight = 256;

// The port includes the native track beside any pinned dock; the surrounding area
// still ends at the last visible message pixel. Standalone consumers use the port.
export function visibleTranscriptArea(port: HTMLElement): HTMLElement {
  const area = port.parentElement;
  return area?.classList.contains("transcript-viewport") ? area : port;
}

export interface ScrollGeometry {
  readonly height: number;
  readonly viewport: number;
  readonly content: number;
  readonly width: number;
  readonly totalWeight: number;
  readonly nativePoint: number;
  readonly contentPoint: number;
  readonly nativeStart: number;
  readonly nativeEnd: number;
}

export function scrollEstimate(
  window: TranscriptWindow,
  items: readonly TranscriptItem[],
  range: BlockRange,
  content: number,
  viewport: number,
): number {
  const first = items[range.start];
  const last = items[range.end - 1];
  if (!first || !last) return content;
  const before = window.hasBefore || range.start > 0;
  const after = window.hasAfter || range.end < items.length;
  if (!before && !after) return content;
  const total = window.state.totalWeight;
  const start = before ? boundaryWeight(window, first, false) : 0;
  const end = after ? boundaryWeight(window, last, true) : total;
  const estimated =
    start !== null && end !== null && end > start
      ? (total * content) / (end - start)
      : (Math.max(window.state.entryCount, items.length) * content) / (range.end - range.start);
  return Math.min(maximumScrollHeight, Math.ceil(Math.max(content + viewport, estimated)));
}

export function scrollFraction(
  window: TranscriptWindow,
  item: TranscriptItem | undefined,
  anchor: TranscriptAnchor | null,
): number {
  if (!item) return 0;
  const { row, block } = item;
  const position =
    block.markdown && anchor && row.prefixWeight !== undefined && row.weight !== undefined
      ? row.prefixWeight +
        Math.min(row.weight, entryHeaderWeight + workHeader(window, item) + anchor.utf8Offset)
      : (boundaryWeight(window, item, false) ?? 0);
  return Math.min(1, position / Math.max(1, window.state.totalWeight));
}

function boundaryWeight(
  window: TranscriptWindow,
  item: TranscriptItem,
  end: boolean,
): number | null {
  const { row, block } = item;
  if (row.prefixWeight === undefined || row.weight === undefined) return null;
  const text = block.markdown?.source;
  const work = workHeader(window, item);
  if (block.kind === "workedFor") return row.prefixWeight + (end ? work || row.weight : 0);
  if (end && (!text || item.last)) return row.prefixWeight + row.weight;
  const header = work + (text && (end || text.start) ? entryHeaderWeight : 0);
  return (
    row.prefixWeight + Math.min(row.weight, header + (text ? (end ? text.end : text.start) : 0))
  );
}

function workHeader(window: TranscriptWindow, { row }: TranscriptItem): number {
  return row.entryOrder === row.fold?.firstOrder &&
    window.openWork?.has(row.entry.entry.executionId)
    ? entryHeaderWeight
    : 0;
}

export function placeScrollContent(
  height: number,
  viewport: number,
  content: number,
  width: number,
  totalWeight: number,
  nativePoint: number,
  contentPoint: number,
  before: boolean,
  after: boolean,
): ScrollGeometry {
  const limit = Math.max(0, height - viewport);
  const contentLimit = Math.max(0, content - viewport);
  nativePoint = clamp(nativePoint, limit);
  contentPoint = clamp(contentPoint, contentLimit);
  return {
    height,
    viewport,
    content,
    width,
    totalWeight,
    nativePoint,
    contentPoint,
    nativeStart: before ? Math.max(0, nativePoint - contentPoint) : 0,
    nativeEnd: after ? Math.min(limit, nativePoint + contentLimit - contentPoint) : limit,
  };
}

export function scrollContentTop(geometry: ScrollGeometry, nativeTop: number): number {
  const { nativeStart, nativeEnd, nativePoint, contentPoint, content, viewport } = geometry;
  const limit = Math.max(0, content - viewport);
  if (nativeTop === nativePoint) return contentPoint;
  const delta = nativeTop - nativePoint;
  const slope =
    delta < 0
      ? contentPoint / Math.max(1, nativePoint - nativeStart)
      : (limit - contentPoint) / Math.max(1, nativeEnd - nativePoint);
  return clamp(contentPoint + delta * slope, limit);
}

function clamp(value: number, limit: number): number {
  return Math.min(limit, Math.max(0, value));
}

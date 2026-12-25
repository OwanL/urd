import type { TranscriptEntryRef } from "../../../sessions/transcript/Messages.ts";
import { sameTarget as sameRequestedTarget } from "../../../sessions/transcript/TranscriptBoardCoverage.ts";
import type {
  TranscriptAnchor,
  TranscriptBlock,
  TranscriptPosition,
  TranscriptRow,
  TranscriptTarget,
  TranscriptWindow,
} from "../../../sessions/transcript/TranscriptProtocol.ts";

export interface TranscriptItem {
  readonly block: TranscriptBlock;
  readonly row: TranscriptRow;
  readonly first: boolean;
  readonly last: boolean;
}

export interface BlockRange {
  readonly start: number;
  readonly end: number;
}

export type Direction = "before" | "after";

export interface Destination {
  readonly index: number;
  readonly anchor: TranscriptAnchor | null;
  readonly offset: number;
  readonly tail: boolean;
}

export function transcriptItems(window: TranscriptWindow): readonly TranscriptItem[] {
  const rows = new Map(window.rows.map((row) => [row.entryOrder, row]));
  const { blocks } = window;
  return blocks.flatMap((block, index) => {
    const row = rows.get(block.entryOrder);
    if (!row) return [];
    const previous = blocks[index - 1];
    const next = blocks[index + 1];
    return [
      {
        block,
        row,
        first:
          block.kind !== "workedFor" &&
          (previous?.kind === "workedFor" || previous?.entryOrder !== block.entryOrder) &&
          (previous !== undefined || !window.hasBefore || (block.markdown?.order ?? 0) === 0),
        last:
          block.kind !== "workedFor" &&
          next?.entryOrder !== block.entryOrder &&
          (next !== undefined || !window.hasAfter || block.markdown == null),
      },
    ];
  });
}

export function mountedEditorOrder(
  items: readonly TranscriptItem[],
  target: TranscriptEntryRef | undefined,
): number | undefined {
  if (target?.kind !== "user") return undefined;
  return items.find(({ row, block }) => {
    const entry = row.entry.entry;
    return (
      block.kind !== "workedFor" &&
      !row.entry.agentQuestion &&
      entry.kind === "user" &&
      entry.entryId === target.entryId &&
      entry.executionId === target.executionId &&
      entry.historyRevision === target.historyRevision
    );
  })?.row.entryOrder;
}

export function sourceStart(item: TranscriptItem): number {
  return item.block.markdown?.source.start ?? 0;
}

function sourceEnd(item: TranscriptItem): number {
  return item.block.markdown?.source.end ?? 0;
}

export function anchorIndex(items: readonly TranscriptItem[], anchor: TranscriptAnchor) {
  let preceding = -1;
  let first = -1;
  let last = -1;
  for (let index = 0; index < items.length; index++) {
    const item = items[index]!;
    const entry = item.row.entry.entry;
    if (entry.entryId !== anchor.entry.entryId || entry.executionId !== anchor.entry.executionId)
      continue;
    if (item.block.kind === "workedFor") {
      // Before-affinity at zero names the disclosure, even when its source row is open.
      if (anchor.before && anchor.utf8Offset === 0) return index;
      if (first < 0) first = index;
      continue;
    }
    if (first < 0) first = index;
    last = index;
    const start = sourceStart(item);
    const end = sourceEnd(item);
    if (start < anchor.utf8Offset && anchor.utf8Offset < end) return index;
    if (anchor.before && start < anchor.utf8Offset && anchor.utf8Offset === end) return index;
    if (start <= anchor.utf8Offset) preceding = index;
  }
  if (first < 0) return -1;
  // A matching entry can span many windows. Mere entry identity is not coverage.
  if (last >= 0 && anchor.utf8Offset > sourceEnd(items[last]!)) return -1;
  if (anchor.utf8Offset < sourceStart(items[first]!)) return -1;
  return preceding < 0 ? first : preceding;
}

export function destinationFor(
  items: readonly TranscriptItem[],
  window: TranscriptWindow,
  target: TranscriptTarget | null,
  position: TranscriptPosition,
  preferCanonical: boolean,
  placement?: TranscriptPosition,
): Destination {
  if (placement?.target)
    return {
      index: anchorIndex(items, placement.target),
      anchor: placement.target,
      offset: placement.viewportOffset,
      tail: false,
    };
  if (!preferCanonical && !window.hasAfter && (placement ?? position).followsLatest)
    return { index: items.length - 1, anchor: null, offset: 0, tail: true };
  if (!preferCanonical && position.target) {
    const index = anchorIndex(items, position.target);
    if (index >= 0)
      return { index, anchor: position.target, offset: position.viewportOffset, tail: false };
  }
  const canonical = window.anchor ?? (target?.kind === "anchor" ? target : null);
  return {
    index: canonical ? anchorIndex(items, canonical) : 0,
    anchor: canonical,
    offset: 0,
    tail: false,
  };
}

export function sameTarget(left: TranscriptTarget | null, right: TranscriptTarget | null): boolean {
  return left && right ? sameRequestedTarget(left, right) : left === right;
}

function blockWork(item: TranscriptItem): number {
  const markdown = item.block.markdown;
  // Cost is only a scheduling estimate, not a memory or duration guarantee.
  return (
    16 + (markdown ? markdown.contexts.length + markdown.text.length + markdown.values.length : 8)
  );
}

export function growBlocks(
  items: readonly TranscriptItem[],
  range: BlockRange,
  direction: Direction,
  workBudget: number,
  blockLimit = Infinity,
): BlockRange {
  let { start, end } = range;
  let work = 0;
  let added = 0;
  while (added < blockLimit && (direction === "before" ? start > 0 : end < items.length)) {
    const index = direction === "before" ? start - 1 : end;
    const cost = blockWork(items[index]!);
    if (work && work + cost > workBudget) break;
    work += cost;
    added++;
    if (direction === "before") start--;
    else end++;
  }
  return { start, end };
}

export const stageSliceMs = 8;

export function viewportSlice(
  work: number,
  elapsed: number | null,
  deficit: number,
  addedHeight: number,
  addedRows: number,
): { work: number; blocks: number } {
  const pace =
    elapsed === null ? 1 : Math.max(0.5, Math.min(1.5, stageSliceMs / Math.max(1, elapsed)));
  return {
    work: Math.round(Math.min(192, Math.max(24, work * pace))),
    blocks: Math.max(1, Math.ceil((deficit * addedRows) / Math.max(1, addedHeight))),
  };
}

export function viewportWork(items: readonly TranscriptItem[], range: BlockRange): number {
  let work = 0;
  for (let index = range.start; index < range.end; index++) work += blockWork(items[index]!);
  return work;
}

export function incompleteViewport(
  range: BlockRange,
  count: number,
  point: number,
  contentHeight: number,
  viewportHeight: number,
  tail: boolean,
): Direction | null {
  // At a local history edge, imperfect estimates must not push content above the real viewport.
  if (tail) return contentHeight < viewportHeight && range.start > 0 ? "before" : null;
  if (point < 0 && range.start > 0) return "before";
  if (contentHeight < Math.max(0, point) + viewportHeight && range.end < count) return "after";
  if (contentHeight < viewportHeight && range.start > 0) return "before";
  return null;
}

export function viewportCoverage({
  range,
  count,
  point,
  contentHeight,
  viewportHeight,
  tail,
  hasBefore,
  hasAfter,
  paddingTop,
  paddingBottom,
}: {
  range: BlockRange;
  count: number;
  point: number;
  contentHeight: number;
  viewportHeight: number;
  tail: boolean;
  hasBefore: boolean;
  hasAfter: boolean;
  paddingTop: number;
  paddingBottom: number;
}): { need: Direction | null; adjacent: Direction | null; deficit: number } {
  // Edge padding belongs to the real beginning and end, not to a clipped window.
  const start = range.start > 0 || hasBefore ? paddingTop : 0;
  const end = contentHeight - (range.end < count || hasAfter ? paddingBottom : 0);
  const height = end - start;
  const offset = point - start;
  const need = incompleteViewport(range, count, offset, height, viewportHeight, tail);
  const before = !tail && offset < -1 ? -offset : viewportHeight - height;
  const after = viewportHeight + Math.max(0, offset) - height;
  let adjacent: Direction | null = null;
  if (!need) {
    if (hasBefore && range.start === 0 && (tail ? before > 1 : offset < -1)) adjacent = "before";
    else if (!tail && hasAfter && range.end === count && after > 1) adjacent = "after";
    else if (hasBefore && range.start === 0 && height + 1 < viewportHeight) adjacent = "before";
  }
  return { need, adjacent, deficit: (need ?? adjacent) === "before" ? before : after };
}

// In two overlapping slices of the same history, one slice starts inside the other.
export function shareUnchangedBlocks(
  left: readonly TranscriptItem[],
  right: readonly TranscriptItem[],
) {
  if (!left.length || !right.length) return false;
  return matchesFromStart(left, right) || matchesFromStart(right, left);
}

function matchesFromStart(items: readonly TranscriptItem[], other: readonly TranscriptItem[]) {
  const start = items.findIndex((item) => item.block.id === other[0]!.block.id);
  if (start < 0) return false;
  const end = Math.min(items.length, start + other.length);
  return reusableBlockRange(items, { start, end }, other, "measured") !== null;
}

// Revalidate a mounted slice without replacing its DOM when publication changed only
// offscreen. A separate metadata fragment can change layout without changing the slice stamp.
export function reusableBlockRange(
  previous: readonly TranscriptItem[],
  range: BlockRange,
  next: readonly TranscriptItem[],
  layout: "unmeasured" | "measured" = "unmeasured",
): BlockRange | null {
  const first = previous[range.start];
  if (!first) return next.length === 0 ? { start: 0, end: 0 } : null;
  const start = next.findIndex((item) => item.block.id === first.block.id);
  const size = range.end - range.start;
  if (start < 0 || start + size > next.length) return null;
  const checkedRows = new Set<TranscriptRow>();
  for (let offset = 0; offset < size; offset++) {
    const left = previous[range.start + offset]!;
    const right = next[start + offset]!;
    if (
      left.block.id !== right.block.id ||
      left.block.kind !== right.block.kind ||
      left.block.contentStamp !== right.block.contentStamp ||
      left.first !== right.first ||
      // A clipped page can hide whether its last block ends a message. Only a
      // measured replacement already accounts for that trailing status changing.
      (left.last !== right.last && (layout === "unmeasured" || offset !== size - 1))
    )
      return null;
    if (!checkedRows.has(right.row)) {
      if (left.row !== right.row && JSON.stringify(left.row) !== JSON.stringify(right.row))
        return null;
      checkedRows.add(right.row);
    }
  }
  return { start, end: start + size };
}

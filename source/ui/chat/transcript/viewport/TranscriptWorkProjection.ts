import type {
  TranscriptEntryRef,
  TranscriptPositionWindow,
  TranscriptWork,
} from "../../../sessions/transcript/Messages.ts";
import { topPadding } from "./TranscriptScrollLayout.ts";
import { sameEntry, type PositionedRow } from "./TranscriptRows.ts";
import type { TranscriptViewport, TranscriptViewportGeometry } from "./TranscriptViewport.ts";

export interface WorkTriggerAnchor {
  entry: TranscriptEntryRef;
  viewportOffset: number;
}

// Don't unmount selected text or a focused tool as its live run settles. Ordinary
// readers still get the closed projection; an explicit close always wins.
export function engagedWorkAtSettlement(
  next: TranscriptPositionWindow,
  retained: Iterable<PositionedRow>,
  open: readonly string[],
) {
  for (const row of retained) {
    const entry = row.descriptor.entry;
    if (
      row.work ||
      open.includes(entry.executionId) ||
      entry.kind === "user" ||
      entry.kind === "compaction"
    )
      continue;
    if (!next.entries.some(({ work }) => work?.first && work.executionId === entry.executionId))
      continue;
    const visible = next.entries.find(({ position }) => sameEntry(position, entry));
    if (!visible || visible.work?.first) return entry;
  }
  return null;
}

// Local choices and newly settled runs both change the rank space. Rebind the
// reader's identity, not the old rank, before accepting any more measurements.
export function applyWorkProjection(
  model: TranscriptViewport,
  geometry: TranscriptViewportGeometry,
  next: TranscriptPositionWindow,
  node: HTMLElement | null,
  trigger: WorkTriggerAnchor | null,
  open: readonly string[],
) {
  const reader = model.snapshot().anchor;
  const wanted = trigger ?? reader;
  const exact = wanted && next.entries.find(({ position }) => sameEntry(position, wanted.entry));
  const position = exact?.position ?? next.target;
  model.updateGeometry(geometry, null, true);
  if (model.snapshot().followsLatest && !trigger) return 0;
  if (!position) {
    model.recordAnchor(null);
    return 0;
  }
  const closedOpener = exact?.work?.first && !open.includes(exact.work.executionId);
  const previousOffset = exact && wanted ? wanted.viewportOffset : 0;
  const viewportOffset = closedOpener && !trigger ? Math.max(0, previousOffset) : previousOffset;
  model.jumpToAnchor({
    entry: position,
    rank: position.rank,
    viewportOffset,
    sourceCursor: !trigger && exact && !closedOpener ? (reader?.sourceCursor ?? null) : null,
  });
  return (
    topPadding +
    model.estimatedPrefixHeight(position.rank) -
    viewportOffset -
    (node?.scrollTop ?? 0)
  );
}

// The native rows remain independently virtualized. Only mirror the trigger
// once its inline button is above the scrollport, and only inside that group.
export function pinnedWork(
  rows: readonly PositionedRow[],
  model: TranscriptViewport | null,
  node: HTMLElement | null,
  open: readonly string[],
): { work: TranscriptWork; end: number } | null {
  if (!model || !node || !open.length) return null;
  const top = node.scrollTop;
  for (let i = 0; i < rows.length; i++) {
    const row = rows[i]!;
    if (!row.work || !open.includes(row.work.executionId)) continue;
    const end = topPadding + model.estimatedPrefixHeight(row.rank + 1);
    if (end <= top || topPadding + model.estimatedPrefixHeight(row.rank) > top) continue;
    if (row.work.first) {
      const id = CSS.escape(row.work.executionId);
      const button = node.querySelector<HTMLElement>(
        `[data-transcript-entry] :is([data-work-trigger="${id}"], [data-work-placeholder="${id}"])`,
      );
      if (!button || button.getBoundingClientRect().bottom > node.getBoundingClientRect().top)
        return null;
    }
    let last = i;
    while (
      rows[last + 1]?.work?.executionId === row.work.executionId &&
      rows[last + 1]!.rank === rows[last]!.rank + 1
    )
      last++;
    return { work: row.work, end: topPadding + model.estimatedPrefixHeight(rows[last]!.rank + 1) };
  }
  return null;
}

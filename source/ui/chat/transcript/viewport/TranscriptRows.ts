import type {
  TranscriptEntryDescriptor,
  TranscriptEntryRef,
  TranscriptPositionWindow,
  TranscriptWork,
  ToolCallLabel,
} from "../../../sessions/transcript/Messages.ts";
import { toolCallLabel } from "../tool-calls/ToolRowPresentation.ts";
import {
  subagentPresentation,
  type SubagentRowPresentation,
} from "../tool-calls/SubagentPresentation.ts";
import type { TranscriptViewport } from "./TranscriptViewport.ts";

export interface PositionedRow {
  readonly descriptor: TranscriptEntryDescriptor;
  readonly rank: number;
  readonly toolLabel: ToolCallLabel | null;
  readonly subagent: SubagentRowPresentation | undefined;
  readonly work?: TranscriptWork;
}

export function entryKey(entry: TranscriptEntryRef): string {
  return `${entry.executionId}/${entry.entryId}/${entry.kind}/${entry.historyRevision}`;
}

export function sameEntry(left: TranscriptEntryRef, right: TranscriptEntryRef): boolean {
  return (
    left.executionId === right.executionId &&
    left.entryId === right.entryId &&
    left.kind === right.kind &&
    left.historyRevision === right.historyRevision
  );
}

export function positionedRows(window: TranscriptPositionWindow): PositionedRow[] {
  const ranked = window.entries.map(({ descriptor, position, work }) => ({
    descriptor,
    rank: position.rank,
    ...(work && { work }),
  }));
  const subagents = subagentPresentation(ranked);
  return ranked.map((row) => ({
    ...row,
    toolLabel: row.descriptor.tool ? toolCallLabel(row.descriptor.tool, window.toolLabels) : null,
    subagent: subagents.get(row.rank),
  }));
}

export function windowCoversFraction(
  window: TranscriptPositionWindow,
  fraction: number,
  viewportWeight = 0,
): boolean {
  const entries = window.entries;
  if (entries.length === 0 || window.state.totalWeight <= 0) return true;
  const first = entries[0]!.position;
  const last = entries.at(-1)!.position;
  // Include a viewport and a half beyond its centre, but don't make a small
  // server window permanently uncovered or repeatedly fetch a giant entry.
  const span = last.prefixWeight + last.weight - first.prefixWeight;
  const edge = Math.min(span / 4, viewportWeight * 1.5);
  const offset = fraction * window.state.totalWeight;
  const before = window.hasBefore && offset < first.prefixWeight + edge;
  const after = window.hasAfter && offset > last.prefixWeight + last.weight - edge;
  return !before && !after;
}

export function visibleEntryElements(root: HTMLElement): HTMLElement[] {
  const bounds = root.getBoundingClientRect();
  return [...root.querySelectorAll<HTMLElement>("[data-transcript-entry]")].filter((row) => {
    const rect = row.getBoundingClientRect();
    return rect.bottom > bounds.top && rect.top < bounds.bottom;
  });
}

export function visibleRows(
  rows: readonly PositionedRow[],
  viewport: TranscriptViewport,
  scrollTop: number,
  viewportHeight: number,
  retainedKeys: ReadonlySet<string>,
  topPadding: number,
  onBounds?: (top: number, bottom: number) => void,
): PositionedRow[] {
  const from = Math.max(0, scrollTop - viewportHeight);
  const to = scrollTop + viewportHeight * 2;
  return rows.filter((row) => {
    if (retainedKeys.has(entryKey(row.descriptor.entry))) return true;
    const top = topPadding + viewport.estimatedPrefixHeight(row.rank);
    const bottom = topPadding + viewport.estimatedPrefixHeight(row.rank + 1);
    onBounds?.(top, bottom);
    return bottom > from && top < to;
  });
}

import type {
  TranscriptAnchor,
  TranscriptPosition,
  TranscriptWindow,
} from "../../../sessions/transcript/TranscriptProtocol.ts";
import { sourceStart, type TranscriptItem } from "./TranscriptLayout.ts";

interface MeasuredRow {
  readonly id: string;
  readonly anchor: TranscriptAnchor;
  readonly height: number;
}

// Retain geometry, never rendered content, and keep it bounded even on very long chats.
const maximumMeasuredRows = 8192;

export class MeasuredTranscript {
  private rows: readonly MeasuredRow[] = [];
  private offsets: readonly number[] = [0];
  private leading = 0;
  private trailing = 0;
  private layout: {
    width: number;
    historyRevision: number;
    formatterVersion: number;
    openWork: ReadonlySet<string> | undefined;
  } | null = null;
  private mountedStart = 0;
  private mountedEnd = 0;

  get before(): number {
    return this.mountedStart ? this.offsets[this.mountedStart]! : 0;
  }

  get after(): number {
    return this.mountedEnd < this.rows.length
      ? this.offsets[this.rows.length]! - this.offsets[this.mountedEnd]! + this.trailing
      : 0;
  }

  clear(): void {
    this.layout = null;
  }

  measure(
    body: HTMLElement,
    window: TranscriptWindow,
    items: readonly TranscriptItem[],
    startsHistory: boolean,
    endsHistory: boolean,
  ): void {
    const bounds = body.getBoundingClientRect();
    const prior = this.layout;
    this.layout = {
      width: bounds.width,
      historyRevision: window.state.historyRevision,
      formatterVersion: window.formatterVersion,
      openWork: window.openWork,
    };
    const previous =
      prior?.width === bounds.width &&
      prior.historyRevision === window.state.historyRevision &&
      prior.formatterVersion === window.formatterVersion &&
      prior.openWork === window.openWork
        ? this.rows
        : [];
    const measured = [...body.querySelectorAll<HTMLElement>("[data-transcript-index]")].map(
      (node) => {
        const item = items[Number(node.dataset.transcriptIndex)]!;
        return { item, bounds: node.getBoundingClientRect() };
      },
    );
    const indices = new Map(measured.map(({ item }, index) => [item.block.id, index]));
    // Preserve the outside portions only when the two measurements agree throughout their overlap.
    const first = previous.findIndex(({ id }) => indices.has(id));
    const offset = first < 0 ? 0 : first - indices.get(previous[first]!.id)!;
    const from = Math.max(0, offset);
    const to = Math.min(previous.length, offset + measured.length);
    const connected =
      first >= 0 &&
      previous
        .slice(from, to)
        .every(({ id }, i) => id === measured[from + i - offset]?.item.block.id);
    const prefix = connected && !startsHistory ? previous.slice(0, from) : [];
    const suffix = connected && !endsHistory ? previous.slice(to) : [];
    const budget = Math.max(0, maximumMeasuredRows - measured.length);
    const before = Math.min(prefix.length, Math.max(budget - suffix.length, budget >> 1));
    const after = Math.min(suffix.length, budget - before);
    const rows = measured.map(({ item, bounds }): MeasuredRow => ({
      id: item.block.id,
      height: bounds.height,
      anchor: {
        kind: "anchor",
        entry: item.row.entry.entry,
        utf8Offset: sourceStart(item),
        ...(item.block.kind === "workedFor" ? { before: true } : {}),
      },
    }));
    this.leading = before
      ? before === prefix.length
        ? this.leading
        : 0
      : (measured[0]?.bounds.top ?? bounds.top) - bounds.top;
    this.trailing = after
      ? after === suffix.length
        ? this.trailing
        : 0
      : bounds.bottom - (measured.at(-1)?.bounds.bottom ?? bounds.bottom);
    this.rows = [...prefix.slice(prefix.length - before), ...rows, ...suffix.slice(0, after)];
    this.mountedStart = before;
    this.mountedEnd = before + rows.length;
    const offsets = [this.leading];
    for (const row of this.rows) offsets.push(offsets[offsets.length - 1]! + row.height);
    this.offsets = offsets;
  }

  // Map only positions in measured spacers, not the visible surface or unknown history.
  positionAt(top: number, scrollHeight: number): TranscriptPosition | null {
    if (top >= this.before - 1 && top < scrollHeight - this.after - 1) return null;
    if (!this.rows.length) return null;
    let low = 0;
    let high = this.rows.length - 1;
    while (low < high) {
      const mid = (low + high) >>> 1;
      if (this.offsets[mid + 1]! <= top) low = mid + 1;
      else high = mid;
    }
    if (low >= this.mountedStart && low < this.mountedEnd) return null;
    return {
      target: this.rows[low]!.anchor,
      followsLatest: false,
      viewportOffset: this.offsets[low]! - top,
    };
  }
}

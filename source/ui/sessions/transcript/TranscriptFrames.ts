import {
  isCounter,
  maximumViewportBlocks,
  type TranscriptBlock,
  type TranscriptBlockVersion,
  type TranscriptFrame,
  type TranscriptReplaceRange,
  type TranscriptRow,
  type TranscriptTarget,
  type TranscriptWindow,
} from "./TranscriptProtocol.ts";
import type { ToolDraft } from "../SessionEvents.ts";
import { sameTarget } from "./TranscriptBoardCoverage.ts";

// One viewport may span bounded SSE frames. Only complete batches are applied.
const maxParts = 16;
const maxFrameCharacters = 48 * 1024;

export type TranscriptRecord = TranscriptBlock | TranscriptRow;

export interface TranscriptBatch {
  readonly frame: TranscriptFrame;
  readonly window: TranscriptWindow | null;
  readonly bytes: number;
  readonly reused: readonly TranscriptRecord[];
}

type BlockPin = ReadonlyMap<string, TranscriptBlock>;
const recordBytes = new WeakMap<TranscriptRecord, number>();

export class TranscriptFrames {
  private parts: TranscriptFrame[] = [];
  private snapshot = false;
  private bytes = 0;
  private reused: TranscriptRecord[] = [];

  get retainedBytes(): number {
    return this.bytes;
  }

  clear(): void {
    this.parts = [];
    this.bytes = 0;
    this.reused = [];
  }

  read(
    frame: TranscriptFrame,
    characters: number,
    snapshot: boolean,
    previous: TranscriptWindow | null,
    pins: BlockPin | null,
  ): TranscriptBatch | null {
    const index = frame.partIndex ?? 0;
    const count = frame.partCount ?? 1;
    const first = this.parts[0];
    if (
      characters > maxFrameCharacters ||
      !isCounter(index) ||
      !isCounter(count) ||
      count < 1 ||
      count > maxParts ||
      index !== this.parts.length ||
      index >= count ||
      (first &&
        (snapshot !== this.snapshot || !sameBatch(first, frame) || !sameViewport(first, frame)))
    )
      throw new Error("Incomplete transcript viewport.");

    this.snapshot = snapshot;
    this.parts.push(frame);
    // Conservative bound on JS string bytes plus retained records and arrays.
    this.bytes += characters * 6;
    if (index + 1 !== count) return null;

    try {
      const metadata = first ?? frame;
      const drafts: ToolDraft[] = [];
      let hasDrafts = false;
      for (const part of this.parts) {
        if (!sameIds(metadata.placedInputIds, part.placedInputIds))
          throw new Error("Inconsistent transcript input placement.");
        if (!part.drafts) continue;
        hasDrafts = true;
        drafts.push(...part.drafts);
      }
      const window = this.resolveWindow(metadata, snapshot, previous, pins);
      return {
        frame: hasDrafts ? { ...metadata, drafts } : metadata,
        window,
        bytes: this.bytes,
        reused: this.reused,
      };
    } finally {
      this.clear();
    }
  }

  private resolveWindow(
    frame: TranscriptFrame,
    snapshot: boolean,
    previous: TranscriptWindow | null,
    pins: BlockPin | null,
  ): TranscriptWindow | null {
    const base = frame.window;
    const range = frame.replaceRange;
    if (!base) {
      if (range !== undefined) throw new Error("A transcript replacement is missing its viewport.");
      return null;
    }
    if (
      !isCounter(base.blockCount) ||
      base.blockCount > maximumViewportBlocks ||
      typeof base.hasBefore !== "boolean" ||
      typeof base.hasAfter !== "boolean" ||
      (snapshot && (range !== undefined || base.rowRange !== undefined)) ||
      (!snapshot && (!previous || previous.formatterVersion !== frame.formatterVersion || !range))
    )
      throw new Error("Invalid transcript replacement range.");

    const blocks: TranscriptBlock[] = [];
    const rows: TranscriptRow[] = [];
    for (const part of this.parts) {
      const page = part.window;
      if (
        !page ||
        page.state?.sessionId !== frame.session ||
        page.state.historyRevision !== frame.historyRevision ||
        page.state.positionVersion !== base.state.positionVersion ||
        page.state.entryCount !== base.state.entryCount ||
        page.state.totalWeight !== base.state.totalWeight ||
        page.workVersion !== base.workVersion ||
        (page.workVersion != null && !isCounter(page.workVersion)) ||
        page.formatterVersion !== frame.formatterVersion ||
        page.hasBefore !== base.hasBefore ||
        page.hasAfter !== base.hasAfter ||
        page.blockCount !== base.blockCount ||
        !Array.isArray(page.blocks) ||
        !Array.isArray(page.rows) ||
        blocks.length + page.blocks.length > maximumViewportBlocks ||
        rows.length + page.rows.length > maximumViewportBlocks
      )
        throw new Error("Inconsistent transcript viewport.");
      rows.push(...page.rows);
      for (const block of page.blocks as (TranscriptBlock | TranscriptBlockVersion)[]) {
        if (!validVersion(block)) throw new Error("Invalid transcript block version.");
        if ("kind" in block) {
          if (
            !isCounter(block.entryOrder) ||
            !isLayoutBlock(block) ||
            block.markdown?.values.some((value) => "key" in value && value.key != null)
          )
            throw new Error("Invalid transcript layout block.");
          blocks.push(block);
        } else {
          if (!snapshot || "entryOrder" in block || "markdown" in block)
            throw new Error("An update omitted a transcript block body.");
          const retained = pins?.get(block.id);
          if (!retained || retained.contentStamp !== block.contentStamp)
            throw new Error("An exact transcript block body is missing.");
          this.retain(retained);
          blocks.push(retained);
        }
      }
    }

    if (previous && range) this.restore(blocks, previous.blocks, range);
    if (previous && base.rowRange !== undefined) this.restore(rows, previous.rows, base.rowRange);
    const rowOrders = new Set<number>();
    for (const row of rows) {
      const { prefixWeight, weight } = row;
      if (
        !isCounter(row.entryOrder) ||
        rowOrders.has(row.entryOrder) ||
        ((prefixWeight !== undefined || weight !== undefined) &&
          (!isCounter(prefixWeight) ||
            !isCounter(weight) ||
            !weight ||
            prefixWeight + weight > base.state.totalWeight))
      )
        throw new Error("Invalid transcript row facts.");
      rowOrders.add(row.entryOrder);
    }
    const ids = new Set<string>();
    const orders = new Set<number>();
    let lastOrder = -1;
    for (const block of blocks) {
      if (ids.has(block.id) || !rowOrders.has(block.entryOrder) || block.entryOrder < lastOrder)
        throw new Error("Transcript blocks do not match their ordered row facts.");
      ids.add(block.id);
      orders.add(block.entryOrder);
      lastOrder = block.entryOrder;
    }
    if (blocks.length !== base.blockCount || rows.length !== orders.size)
      throw new Error("Incomplete transcript coverage.");

    return {
      state: base.state,
      workVersion: base.workVersion ?? null,
      formatterVersion: base.formatterVersion,
      hasBefore: base.hasBefore,
      hasAfter: base.hasAfter,
      blocks,
      rows,
      anchor: frame.anchor ?? null,
      beforeCursor: frame.beforeCursor ?? null,
      afterCursor: frame.afterCursor ?? null,
    };
  }

  // Both ranges refer to the same confirmed sequence, even across multipart frames.
  private restore<T extends TranscriptRecord>(
    inserted: T[],
    previous: readonly T[],
    range: TranscriptReplaceRange,
  ): void {
    const { start, deleteCount } = range;
    if (
      !isCounter(start) ||
      !isCounter(deleteCount) ||
      start > previous.length ||
      deleteCount > previous.length - start ||
      previous.length - deleteCount + inserted.length > maximumViewportBlocks
    )
      throw new Error("Invalid transcript replacement range.");
    const before = previous.slice(0, start);
    const after = previous.slice(start + deleteCount);
    for (const record of before) this.retain(record);
    for (const record of after) this.retain(record);
    inserted.unshift(...before);
    inserted.push(...after);
  }

  private retain(record: TranscriptRecord): void {
    let bytes = recordBytes.get(record);
    if (bytes === undefined) {
      // Charge reused row facts once at the same conservative rate as incoming JSON.
      bytes = "kind" in record ? blockBytes(record) : JSON.stringify(record).length * 6;
      recordBytes.set(record, bytes);
    }
    this.bytes += bytes;
    this.reused.push(record);
  }
}

function blockBytes(block: TranscriptBlock): number {
  const markdown = block.markdown;
  let bytes = 512 + 2 * (block.id.length + block.contentStamp.length);
  if (markdown) {
    bytes += 768 + 2 * (markdown.id.length + markdown.contentStamp.length);
    for (const context of markdown.contexts) bytes += 192 + 2 * (context.flags?.length ?? 0);
    for (const run of markdown.text) bytes += 256 + run.text.length * 2;
    for (const value of markdown.values) bytes += 256 + value.text.length * 2;
  }
  return bytes;
}

export function retainedBytes(record: TranscriptRecord): number {
  return recordBytes.get(record) ?? 0;
}

function validVersion(block: TranscriptBlockVersion): boolean {
  return (
    typeof block?.id === "string" &&
    block.id.length > 0 &&
    block.id.length <= 160 &&
    typeof block.contentStamp === "string" &&
    block.contentStamp.length > 0 &&
    block.contentStamp.length <= 160
  );
}

function isLayoutBlock(block: TranscriptBlock): boolean {
  switch (block.kind) {
    case "markdown": {
      const markdown = block.markdown;
      return (
        markdown?.kind === "markdown" &&
        Array.isArray(markdown.contexts) &&
        Array.isArray(markdown.text) &&
        Array.isArray(markdown.values)
      );
    }
    case "user":
    case "text":
    case "tool":
    case "toolCompletion":
    case "compaction":
    case "workedFor":
      return block.markdown == null;
    default:
      return false;
  }
}

// Control facts normally live in part zero; repeated input IDs must be identical.
function sameIds(
  first: readonly string[] | undefined,
  next: readonly string[] | undefined,
): boolean {
  return (
    next === undefined ||
    (first !== undefined &&
      first.length === next.length &&
      first.every((id, index) => id === next[index]))
  );
}

function sameViewport(first: TranscriptFrame, next: TranscriptFrame): boolean {
  return (
    sameOptionalTarget(first.target, next.target) &&
    sameOptionalTarget(first.anchor, next.anchor) &&
    first.beforeCursor === next.beforeCursor &&
    first.afterCursor === next.afterCursor
  );
}

function sameOptionalTarget(
  left: TranscriptTarget | null | undefined,
  right: TranscriptTarget | null | undefined,
): boolean {
  return left && right ? sameTarget(left, right) : left === right;
}

function sameBatch(first: TranscriptFrame, next: TranscriptFrame): boolean {
  return (
    first.requestId === next.requestId &&
    first.epoch === next.epoch &&
    first.historyRevision === next.historyRevision &&
    first.sequence === next.sequence &&
    first.baseSequence === next.baseSequence &&
    first.watermark === next.watermark &&
    first.rowStamp === next.rowStamp &&
    first.formatterVersion === next.formatterVersion &&
    first.partCount === next.partCount &&
    Boolean(first.window) === Boolean(next.window) &&
    sameRange(first.replaceRange, next.replaceRange) &&
    sameRange(first.window?.rowRange, next.window?.rowRange)
  );
}

function sameRange(first?: TranscriptReplaceRange, next?: TranscriptReplaceRange): boolean {
  return (
    first === next ||
    (first !== undefined &&
      next !== undefined &&
      first.start === next.start &&
      first.deleteCount === next.deleteCount)
  );
}

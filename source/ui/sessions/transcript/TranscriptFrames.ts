import {
  isCounter,
  maximumViewportBlocks,
  type TranscriptBlock,
  type TranscriptBlockVersion,
  type TranscriptFrame,
  type TranscriptRow,
  type TranscriptTarget,
  type TranscriptWindow,
} from "./TranscriptProtocol.ts";
import type { ToolDraft } from "../SessionEvents.ts";
import { sameTarget } from "./TranscriptBoardCoverage.ts";

// One viewport may span bounded SSE frames. Only complete batches are applied.
const maxParts = 16;
const maxFrameCharacters = 48 * 1024;

export interface TranscriptBatch {
  readonly frame: TranscriptFrame;
  readonly window: TranscriptWindow | null;
  readonly bytes: number;
  readonly reusedBlocks: readonly TranscriptBlock[];
}

type BlockPin = ReadonlyMap<string, TranscriptBlock>;
const blockBytes = new WeakMap<TranscriptBlock, number>();

export class TranscriptFrames {
  private parts: TranscriptFrame[] = [];
  private snapshot = false;
  private bytes = 0;
  private reusedBlocks: TranscriptBlock[] = [];

  get retainedBytes(): number {
    return this.bytes;
  }

  clear(): void {
    this.parts = [];
    this.bytes = 0;
    this.reusedBlocks = [];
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
        reusedBlocks: this.reusedBlocks,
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
      (snapshot && range !== undefined) ||
      (!snapshot &&
        (!previous ||
          previous.formatterVersion !== frame.formatterVersion ||
          !range ||
          !isCounter(range.start) ||
          !isCounter(range.deleteCount) ||
          range.start > previous.blocks.length ||
          range.deleteCount > previous.blocks.length - range.start))
    )
      throw new Error("Invalid transcript replacement range.");

    const inserted: TranscriptBlock[] = [];
    const rows = new Map<number, TranscriptRow>();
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
        inserted.length + page.blocks.length > maximumViewportBlocks ||
        rows.size + page.rows.length > maximumViewportBlocks
      )
        throw new Error("Inconsistent transcript viewport.");
      for (const row of page.rows) {
        const { prefixWeight, weight } = row;
        if (
          !isCounter(row.entryOrder) ||
          rows.has(row.entryOrder) ||
          ((prefixWeight !== undefined || weight !== undefined) &&
            (!isCounter(prefixWeight) ||
              !isCounter(weight) ||
              !weight ||
              prefixWeight + weight > base.state.totalWeight))
        )
          throw new Error("Invalid transcript row facts.");
        rows.set(row.entryOrder, row);
      }
      for (const block of page.blocks as (TranscriptBlock | TranscriptBlockVersion)[]) {
        if (!validVersion(block)) throw new Error("Invalid transcript block version.");
        if ("kind" in block) {
          if (
            !isCounter(block.entryOrder) ||
            !isLayoutBlock(block) ||
            block.markdown?.values.some((value) => "key" in value && value.key != null)
          )
            throw new Error("Invalid transcript layout block.");
          inserted.push(block);
        } else {
          if (!snapshot || "entryOrder" in block || "markdown" in block)
            throw new Error("An update omitted a transcript block body.");
          const retained = pins?.get(block.id);
          if (!retained || retained.contentStamp !== block.contentStamp)
            throw new Error("An exact transcript block body is missing.");
          this.retainBlock(retained);
          inserted.push(retained);
        }
      }
    }

    const blocks = inserted;
    if (range && previous) {
      const before = previous.blocks.slice(0, range.start);
      const after = previous.blocks.slice(range.start + range.deleteCount);
      for (const block of before) this.retainBlock(block);
      for (const block of after) this.retainBlock(block);
      blocks.unshift(...before);
      blocks.push(...after);
    }
    const ids = new Set<string>();
    const orders = new Set<number>();
    let lastOrder = -1;
    for (const block of blocks) {
      if (ids.has(block.id) || !rows.has(block.entryOrder) || block.entryOrder < lastOrder)
        throw new Error("Transcript blocks do not match their ordered row facts.");
      ids.add(block.id);
      orders.add(block.entryOrder);
      lastOrder = block.entryOrder;
    }
    if (blocks.length !== base.blockCount || rows.size !== orders.size)
      throw new Error("Incomplete transcript coverage.");

    return {
      state: base.state,
      workVersion: base.workVersion ?? null,
      formatterVersion: base.formatterVersion,
      hasBefore: base.hasBefore,
      hasAfter: base.hasAfter,
      blocks,
      rows: [...rows.values()],
      anchor: frame.anchor ?? null,
      beforeCursor: frame.beforeCursor ?? null,
      afterCursor: frame.afterCursor ?? null,
    };
  }

  private retainBlock(block: TranscriptBlock): void {
    let bytes = blockBytes.get(block);
    if (bytes === undefined) {
      const markdown = block.markdown;
      bytes = 512 + 2 * (block.id.length + block.contentStamp.length);
      if (markdown) {
        bytes += 768 + 2 * (markdown.id.length + markdown.contentStamp.length);
        for (const context of markdown.contexts) bytes += 192 + 2 * (context.flags?.length ?? 0);
        for (const run of markdown.text) bytes += 256 + run.text.length * 2;
        for (const value of markdown.values) bytes += 256 + value.text.length * 2;
      }
      blockBytes.set(block, bytes);
    }
    this.bytes += bytes;
    this.reusedBlocks.push(block);
  }
}

export function retainedBlockBytes(block: TranscriptBlock): number {
  return blockBytes.get(block) ?? 0;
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
    first.replaceRange?.start === next.replaceRange?.start &&
    first.replaceRange?.deleteCount === next.replaceRange?.deleteCount
  );
}

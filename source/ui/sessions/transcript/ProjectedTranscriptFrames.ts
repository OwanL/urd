import {
  isCounter,
  type ProjectedTranscriptBlockBody,
  type ProjectedTranscriptBlockVersion,
  type ProjectedTranscriptFrame,
  type ProjectedTranscriptRow,
  type ProjectedTranscriptWindow,
} from "./ProjectedTranscriptProtocol.ts";
import type { ToolDraft } from "../SessionEvents.ts";
import { InvalidTranscriptSupport, validateSupportManifest } from "./ProjectedTranscriptSupport.ts";

// One viewport may span bounded SSE frames. No partial batches are visible or resumable.
const maxParts = 16;
export const maxTranscriptFrameCharacters = 48 * 1024;
const maxBlocks = 96;

export interface ProjectedTranscriptLayout extends Omit<
  ProjectedTranscriptWindow,
  "supportValues"
> {
  readonly blocks: readonly ProjectedTranscriptBlockBody[];
}

export interface ProjectedTranscriptResolvedWindow extends ProjectedTranscriptWindow {
  readonly blocks: readonly ProjectedTranscriptBlockBody[];
}

export interface ProjectedTranscriptBatch {
  readonly frame: ProjectedTranscriptFrame;
  readonly window: ProjectedTranscriptLayout | null;
  readonly bytes: number;
}

export class InvalidTranscriptBlockReference extends Error {}

type BlockPin = ReadonlyMap<string, ProjectedTranscriptBlockBody>;

export class ProjectedTranscriptFrames {
  private parts: ProjectedTranscriptFrame[] = [];
  private snapshot = false;
  private bytes = 0;
  private readonly blockBytes = new WeakMap<ProjectedTranscriptBlockBody, number>();

  private readonly bodyOnly: boolean;

  constructor(bodyOnly = false) {
    this.bodyOnly = bodyOnly;
  }

  get retainedBytes(): number {
    return this.bytes;
  }

  clear(): void {
    this.parts = [];
    this.bytes = 0;
  }

  read(
    frame: ProjectedTranscriptFrame,
    characters: number,
    snapshot: boolean,
    previous: ProjectedTranscriptResolvedWindow | null,
    pins: BlockPin | null,
  ): ProjectedTranscriptBatch | null {
    if (frame.support !== undefined) {
      if (this.bodyOnly || !frame.window) throw new InvalidTranscriptSupport();
      validateSupportManifest(frame.support);
    }
    const index = frame.partIndex ?? 0;
    const count = frame.partCount ?? 1;
    const first = this.parts[0];
    if (
      first &&
      (first.support?.id !== frame.support?.id ||
        first.support?.byteLength !== frame.support?.byteLength)
    )
      throw new InvalidTranscriptSupport();
    if (
      characters > maxTranscriptFrameCharacters ||
      !isCounter(index) ||
      !isCounter(count) ||
      count < 1 ||
      count > maxParts ||
      index !== this.parts.length ||
      index >= count ||
      (first && (snapshot !== this.snapshot || !sameBatch(first, frame)))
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
      return { frame: hasDrafts ? { ...metadata, drafts } : metadata, window, bytes: this.bytes };
    } finally {
      this.clear();
    }
  }

  private resolveWindow(
    frame: ProjectedTranscriptFrame,
    snapshot: boolean,
    previous: ProjectedTranscriptResolvedWindow | null,
    pins: BlockPin | null,
  ): ProjectedTranscriptLayout | null {
    const base = frame.window;
    const range = frame.replaceRange;
    if (!base) {
      if (range !== undefined) throw new Error("A transcript replacement is missing its viewport.");
      return null;
    }
    if (
      !isCounter(base.blockCount) ||
      base.blockCount > maxBlocks ||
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

    const reusable = snapshot ? pins : new Map(previous?.blocks.map((block) => [block.id, block]));
    const inserted: ProjectedTranscriptBlockBody[] = [];
    const rows = new Map<number, ProjectedTranscriptRow>();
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
        inserted.length + page.blocks.length > maxBlocks ||
        rows.size + page.rows.length > maxBlocks
      )
        throw new Error("Inconsistent transcript viewport.");
      for (const row of page.rows) {
        if (!isCounter(row.entryOrder) || rows.has(row.entryOrder))
          throw new Error("Invalid transcript row facts.");
        rows.set(row.entryOrder, row);
      }
      for (const block of page.blocks as (
        | ProjectedTranscriptBlockBody
        | ProjectedTranscriptBlockVersion
      )[]) {
        if (!validVersion(block))
          throw new InvalidTranscriptBlockReference("Invalid transcript block version.");
        if ("kind" in block) {
          if (!isCounter(block.entryOrder) || !isLayoutBlock(block))
            throw new Error("Invalid transcript layout block.");
          inserted.push(block);
        } else {
          if (this.bodyOnly)
            throw new InvalidTranscriptBlockReference("Missing transcript block body.");
          const retained = reusable?.get(block.id);
          if (!retained || retained.contentStamp !== block.contentStamp)
            throw new InvalidTranscriptBlockReference("An exact transcript block body is missing.");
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

  private retainBlock(block: ProjectedTranscriptBlockBody): void {
    let bytes = this.blockBytes.get(block);
    if (bytes === undefined) {
      const markdown = block.markdown;
      bytes = 512;
      if (markdown) {
        bytes += markdown.contexts.length * 128;
        for (const run of markdown.text) bytes += 224 + run.text.length * 2;
        for (const value of markdown.values)
          bytes += 224 + (value.text.length + (value.key?.length ?? 0)) * 2;
      }
      this.blockBytes.set(block, bytes);
    }
    this.bytes += bytes;
  }
}

function validVersion(block: ProjectedTranscriptBlockVersion): boolean {
  return (
    typeof block?.id === "string" &&
    block.id.length > 0 &&
    block.id.length <= 160 &&
    typeof block.contentStamp === "string" &&
    block.contentStamp.length > 0 &&
    block.contentStamp.length <= 160
  );
}

function isLayoutBlock(block: ProjectedTranscriptBlockBody): boolean {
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

function sameBatch(first: ProjectedTranscriptFrame, next: ProjectedTranscriptFrame): boolean {
  return (
    first.requestId === next.requestId &&
    first.epoch === next.epoch &&
    first.historyRevision === next.historyRevision &&
    first.sequence === next.sequence &&
    first.baseSequence === next.baseSequence &&
    first.watermark === next.watermark &&
    first.formatterVersion === next.formatterVersion &&
    first.partCount === next.partCount &&
    Boolean(first.window) === Boolean(next.window) &&
    first.replaceRange?.start === next.replaceRange?.start &&
    first.replaceRange?.deleteCount === next.replaceRange?.deleteCount
  );
}

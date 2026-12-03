import {
  isCounter,
  type ProjectedTranscriptBlock,
  type ProjectedTranscriptFrame,
  type ProjectedTranscriptRow,
  type ProjectedTranscriptWindow,
} from "./ProjectedTranscriptProtocol.ts";
import type { ToolDraft } from "../SessionEvents.ts";

// One viewport may span bounded SSE frames. No partial batches are visible or resumable.
const maxParts = 16;
const maxFrameCharacters = 48 * 1024;
const maxBlocks = 96;

export interface ProjectedTranscriptBatch {
  readonly frame: ProjectedTranscriptFrame;
  readonly window: ProjectedTranscriptWindow | null;
  readonly bytes: number;
}

export class ProjectedTranscriptFrames {
  private parts: ProjectedTranscriptFrame[] = [];
  private bytes = 0;

  clear(): void {
    this.parts = [];
    this.bytes = 0;
  }

  read(frame: ProjectedTranscriptFrame, characters: number): ProjectedTranscriptBatch | null {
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
      (first && (!sameBatch(first, frame) || Boolean(first.window) !== Boolean(frame.window)))
    )
      throw new Error("Incomplete transcript viewport.");

    this.parts.push(frame);
    // Conservative bound on JS string bytes; include retained records and arrays separately.
    this.bytes += characters * 2;
    if (index + 1 !== count) return null;

    try {
      let window: ProjectedTranscriptWindow | null = null;
      const base = (first ?? frame).window;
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
      if (base) {
        const blocks: ProjectedTranscriptBlock[] = [];
        const rows = new Map<number, ProjectedTranscriptRow>();
        const ids = new Set<string>();
        for (const part of this.parts) {
          const page = part.window;
          if (
            !page ||
            page.state?.sessionId !== frame.session ||
            page.state.historyRevision !== frame.historyRevision ||
            page.state.positionVersion !== base.state.positionVersion ||
            page.formatterVersion !== frame.formatterVersion ||
            page.hasBefore !== base.hasBefore ||
            page.hasAfter !== base.hasAfter ||
            !Array.isArray(page.blocks) ||
            !Array.isArray(page.rows)
          )
            throw new Error("Inconsistent transcript viewport.");
          for (const row of page.rows) rows.set(row.entryOrder, row);
          for (const block of page.blocks) {
            if (typeof block.id !== "string" || ids.has(block.id))
              throw new Error("Duplicate transcript block.");
            ids.add(block.id);
            blocks.push(block);
          }
          if (blocks.length > maxBlocks || rows.size > maxBlocks)
            throw new Error("Unbounded transcript viewport.");
        }
        if (blocks.some((block) => !rows.has(block.entryOrder)))
          throw new Error("Transcript block is missing its row facts.");
        window = {
          ...base,
          blocks,
          rows: [...rows.values()],
          anchor: metadata.anchor ?? null,
          beforeCursor: metadata.beforeCursor ?? null,
          afterCursor: metadata.afterCursor ?? null,
        };
      }
      return { frame: hasDrafts ? { ...metadata, drafts } : metadata, window, bytes: this.bytes };
    } finally {
      this.clear();
    }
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
    first.formatterVersion === next.formatterVersion &&
    first.partCount === next.partCount
  );
}

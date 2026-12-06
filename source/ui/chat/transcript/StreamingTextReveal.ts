import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import { StreamingTextPace, streamingFadeWidth } from "./StreamingTextPace.ts";
import "./streaming-text.css";

const levels = 8;
const tailCodeUnits = 512;
const highlightName = (level: number) => `urd-streaming-${level}`;

interface Grapheme {
  readonly node: Text;
  readonly start: number;
  readonly end: number;
  readonly sourceEnd: number;
  readonly text: string;
}

interface PaintRun {
  readonly node: Text;
  readonly start: number;
  end: number;
  readonly level: number;
}

export function supportsStreamingReveal(): boolean {
  return (
    typeof Highlight === "function" &&
    typeof StaticRange === "function" &&
    typeof Intl.Segmenter === "function" &&
    typeof CSS.highlights !== "undefined"
  );
}

// Only paint exact prose in the last block. Structures such as code, links, images and
// tables arrive as rendered; a Markdown rewrite never asks a reader to reread old text.
export class StreamingTextReveal {
  private readonly segmenter = new Intl.Segmenter(undefined, { granularity: "grapheme" });
  private readonly encoder = new TextEncoder();
  private pace = new StreamingTextPace();
  private ranges: ReadonlyMap<number, readonly StaticRange[]> = new Map();
  private graphemes: readonly Grapheme[] = [];
  private root: HTMLElement | null = null;
  private entryId: string | null = null;
  private frame: number | null = null;

  update(root: HTMLElement, entryId: string | null, blockId: string | null) {
    const wasVisible = this.root !== null;
    this.root = root;
    const points = blockId ? this.readProse(root, blockId) : [];
    const previous = this.graphemes;
    const sameEntry = entryId === this.entryId;
    this.graphemes = points;
    this.entryId = entryId;
    if (!wasVisible || !sameEntry || !previous.length) {
      this.finish();
      this.pace = new StreamingTextPace();
    }
    if (!wasVisible || points.length === 0 || this.bypass()) {
      this.finish();
      return;
    }
    const added = appendedGraphemes(sameEntry ? previous : [], points);
    if (added === null) {
      this.finish();
      return;
    }
    if (added) this.pace.append(added, performance.now());
    this.paint();
    if (this.pace.pending && this.frame === null) this.frame = requestAnimationFrame(this.advance);
  }

  reset() {
    this.finish();
    this.root = null;
    this.entryId = null;
    this.graphemes = [];
  }

  finish = () => {
    if (this.frame !== null) cancelAnimationFrame(this.frame);
    this.frame = null;
    this.pace.finish();
    this.clearRanges();
  };

  private advance = (now: number) => {
    this.frame = null;
    if (this.bypass()) {
      this.finish();
      return;
    }
    this.pace.advance(now);
    this.paint();
    if (this.pace.pending) this.frame = requestAnimationFrame(this.advance);
  };

  private bypass(): boolean {
    const root = this.root;
    if (!root?.isConnected || prefersReducedMotion() || document.hidden) return true;
    const selection = root.ownerDocument.getSelection();
    return Boolean(
      selection &&
      !selection.isCollapsed &&
      selection.rangeCount &&
      selection.getRangeAt(0).intersectsNode(root),
    );
  }

  private readProse(root: HTMLElement, blockId: string): Grapheme[] {
    const pieces = root
      .querySelector(`[data-transcript-block="${CSS.escape(blockId)}"] .message-assistant`)
      ?.querySelectorAll<HTMLElement>("[data-text-kind]");
    if (!pieces) return [];
    const tail: Grapheme[] = [];
    let budget = tailCodeUnits;
    for (let index = pieces.length - 1; index >= 0 && budget > 0; index--) {
      const piece = pieces[index]!;
      if (piece.dataset.textKind === "hardBreak") continue;
      const node = piece.firstChild;
      if (
        !(node instanceof Text) ||
        piece.dataset.transcriptSourceMapping !== "exact" ||
        !piece.closest("p") ||
        piece.closest("a, code, table, [data-kind=image]")
      )
        break;
      const offset = Math.max(0, node.length - budget);
      const text = node.data.slice(offset);
      budget -= text.length;
      let sourceEnd = Number(piece.dataset.transcriptSourceEnd) - this.encoder.encode(text).length;
      const run: Grapheme[] = [];
      for (const { index: start, segment } of this.segmenter.segment(text)) {
        sourceEnd += this.encoder.encode(segment).length;
        // The storage bound may cut through the first grapheme; leave that one alone.
        if (offset > 0 && start === 0) continue;
        run.push({
          node,
          start: offset + start,
          end: offset + start + segment.length,
          sourceEnd,
          text: segment,
        });
      }
      for (let position = run.length - 1; position >= 0; position--) tail.push(run[position]!);
    }
    return tail.reverse();
  }

  private paint() {
    const next = new Map<number, StaticRange[]>();
    if (this.pace.pending) {
      const { graphemes } = this;
      const remaining = this.pace.remaining;
      let run: PaintRun | undefined;
      const first = Math.max(0, Math.floor(graphemes.length - remaining - streamingFadeWidth));
      for (let index = first; index < graphemes.length; index++) {
        const { node, start, end } = graphemes[index]!;
        const coverage = Math.min(
          1,
          Math.max(0, (graphemes.length - index - remaining) / streamingFadeWidth),
        );
        const level = Math.round(levels * coverage * coverage * (3 - 2 * coverage));
        if (run?.level === level && run.node === node && run.end === start) {
          run.end = end;
          continue;
        }
        if (run) addRange(next, run);
        run = level < levels ? { node, start, end, level } : undefined;
      }
      if (run) addRange(next, run);
    }
    this.clearRanges();
    for (const [level, ranges] of next) {
      const name = highlightName(level);
      const highlight = CSS.highlights.get(name) ?? new Highlight();
      highlight.priority = -1;
      for (const range of ranges) highlight.add(range);
      CSS.highlights.set(name, highlight);
    }
    this.ranges = next;
  }

  private clearRanges() {
    // Highlight names are document-wide; never remove another transcript's ranges.
    for (const [level, ranges] of this.ranges) {
      const name = highlightName(level);
      const highlight = CSS.highlights.get(name);
      for (const range of ranges) highlight?.delete(range);
      if (highlight?.size === 0) CSS.highlights.delete(name);
    }
    this.ranges = new Map();
  }
}

function addRange(levels: Map<number, StaticRange[]>, { node, start, end, level }: PaintRun) {
  const list = levels.get(level) ?? [];
  list.push(
    new StaticRange({
      startContainer: node,
      startOffset: start,
      endContainer: node,
      endOffset: end,
    }),
  );
  levels.set(level, list);
}

function appendedGraphemes(
  previous: readonly Grapheme[],
  next: readonly Grapheme[],
): number | null {
  const last = previous.at(-1);
  if (!last) return next.length;
  const overlap = next.findIndex(({ sourceEnd }) => sourceEnd === last.sourceEnd);
  if (overlap < 0) return null;
  for (let index = 0; index < Math.min(previous.length, overlap + 1); index++) {
    const before = previous[previous.length - 1 - index]!;
    const after = next[overlap - index]!;
    if (before.sourceEnd !== after.sourceEnd || before.text !== after.text) return null;
  }
  return next.length - 1 - overlap;
}

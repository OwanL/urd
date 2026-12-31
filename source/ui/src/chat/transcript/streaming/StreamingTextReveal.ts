import { prefersReducedMotion } from "../../../preferences/MotionPreference.ts";
import { StreamingTextPace, streamingFadeWidth } from "./StreamingTextPace.ts";
import { appendedGraphemes, readStreamingText, type Grapheme } from "./StreamingTextReader.ts";
import "./streaming-text.css";

const levels = 8;
// A live batch can have 16 draft rows with three text fields each.
const maximumTracks = 64;
const highlightName = (level: number) => `urd-streaming-${level}`;

export interface StreamingTextTarget {
  readonly key: string;
  readonly element: HTMLElement;
  readonly kind: "prose" | "plain";
  readonly animateNew?: boolean;
}

interface Track {
  kind: StreamingTextTarget["kind"];
  graphemes: readonly Grapheme[];
  pace: StreamingTextPace;
}

interface PaintRun {
  node: Text;
  start: number;
  end: number;
  level: number;
}

export function supportsStreamingReveal(): boolean {
  return (
    typeof Highlight === "function" &&
    typeof StaticRange === "function" &&
    typeof Intl.Segmenter === "function" &&
    typeof CSS.highlights !== "undefined"
  );
}

export class StreamingTextReveal {
  private readonly tracks = new Map<string, Track>();
  private ranges: ReadonlyMap<number, readonly StaticRange[]> = new Map();
  private highlighted = new Set<HTMLElement>();
  private root: HTMLElement | null = null;
  private frame: number | null = null;
  private listening = false;

  update(root: HTMLElement, targets: readonly StreamingTextTarget[], animate = true) {
    if (this.root !== root) {
      this.finish();
      this.root = root;
    }
    const bypass = !animate || this.bypass();
    const seen = new Set<string>();
    // The caller puts the most recent or important text last.
    for (const target of targets.slice(-maximumTracks)) {
      if (seen.has(target.key)) continue;
      seen.add(target.key);
      const graphemes = readStreamingText(target.element, target.kind);
      let track = this.tracks.get(target.key);
      if (!track || track.kind !== target.kind) {
        track = { kind: target.kind, graphemes, pace: new StreamingTextPace() };
        this.tracks.set(target.key, track);
        if (!bypass && target.animateNew && graphemes.length)
          track.pace.append(graphemes.length, performance.now());
        continue;
      }
      const added = appendedGraphemes(track.graphemes, graphemes);
      track.graphemes = graphemes;
      if (bypass || added === null) track.pace = new StreamingTextPace();
      else if (added) track.pace.append(added, performance.now());
    }
    for (const key of this.tracks.keys()) if (!seen.has(key)) this.tracks.delete(key);
    if (bypass) {
      this.finish();
      return;
    }
    this.paint();
    this.schedule();
  }

  reset() {
    this.finish();
    this.root = null;
    this.tracks.clear();
  }

  finish = () => {
    if (this.frame !== null) cancelAnimationFrame(this.frame);
    this.frame = null;
    for (const track of this.tracks.values()) track.pace = new StreamingTextPace();
    this.replaceRanges(new Map());
    this.stopListening();
  };

  private advance = (now: number) => {
    this.frame = null;
    if (this.bypass()) {
      this.finish();
      return;
    }
    for (const { pace } of this.tracks.values()) if (pace.pending) pace.advance(now);
    this.paint();
    this.schedule();
  };

  private schedule() {
    for (const { pace } of this.tracks.values()) {
      if (!pace.pending) continue;
      this.startListening();
      if (this.frame === null) this.frame = requestAnimationFrame(this.advance);
      return;
    }
    this.stopListening();
  }

  private startListening() {
    if (this.listening || !this.root) return;
    this.listening = true;
    this.root.addEventListener("pointerdown", this.finish, true);
    const doc = this.root.ownerDocument;
    doc.addEventListener("keydown", this.onKeyDown, true);
    doc.addEventListener("visibilitychange", this.onVisibilityChange);
    doc.addEventListener("selectionchange", this.onSelectionChange);
  }

  private stopListening() {
    if (!this.listening || !this.root) return;
    this.listening = false;
    this.root.removeEventListener("pointerdown", this.finish, true);
    const doc = this.root.ownerDocument;
    doc.removeEventListener("keydown", this.onKeyDown, true);
    doc.removeEventListener("visibilitychange", this.onVisibilityChange);
    doc.removeEventListener("selectionchange", this.onSelectionChange);
  }

  private onKeyDown = (event: KeyboardEvent) => {
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "f") this.finish();
  };

  private onVisibilityChange = () => {
    if (this.root?.ownerDocument.hidden) this.finish();
  };

  private onSelectionChange = () => {
    if (this.bypass()) this.finish();
  };

  private bypass(): boolean {
    const root = this.root;
    if (
      !root?.isConnected ||
      prefersReducedMotion() ||
      root.ownerDocument.hidden ||
      root.ownerDocument.defaultView?.matchMedia("(forced-colors: active)").matches
    )
      return true;
    const selection = root.ownerDocument.getSelection();
    return Boolean(
      selection &&
      !selection.isCollapsed &&
      selection.rangeCount &&
      selection.getRangeAt(0).intersectsNode(root),
    );
  }

  private paint() {
    const next = new Map<number, StaticRange[]>();
    for (const { graphemes, pace } of this.tracks.values()) {
      if (!pace.pending) continue;
      const remaining = pace.remaining;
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
    this.replaceRanges(next);
  }

  private replaceRanges(next: ReadonlyMap<number, readonly StaticRange[]>) {
    if (!this.ranges.size && !next.size) return;
    // Highlight names are document-wide; never remove another transcript's ranges.
    for (const [level, ranges] of this.ranges) {
      const name = highlightName(level);
      const highlight = CSS.highlights.get(name);
      for (const range of ranges) highlight?.delete(range);
      if (highlight?.size === 0) CSS.highlights.delete(name);
    }

    const highlighted = new Set<HTMLElement>();
    for (const [level, ranges] of next) {
      const name = highlightName(level);
      const highlight = CSS.highlights.get(name) ?? new Highlight();
      highlight.priority = -1;
      for (const range of ranges) {
        highlight.add(range);
        const parent = range.startContainer.parentElement;
        if (parent) highlighted.add(parent);
      }
      CSS.highlights.set(name, highlight);
    }
    // Global ::highlight rules make the browser resolve every fade level on every element.
    // Mark only the text parents, and leave them alone while the fade moves within a node.
    for (const parent of this.highlighted)
      if (!highlighted.has(parent)) parent.removeAttribute("data-streaming-reveal");
    for (const parent of highlighted)
      if (!this.highlighted.has(parent)) parent.setAttribute("data-streaming-reveal", "");
    this.highlighted = highlighted;
    this.ranges = next;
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

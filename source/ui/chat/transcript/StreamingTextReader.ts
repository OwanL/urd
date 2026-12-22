// A point's sourceEnd identifies its position independently of the current DOM node,
// so a freshly mounted rendering can be compared with the previous rendering.
export interface Grapheme {
  readonly node: Text;
  readonly start: number;
  readonly end: number;
  readonly sourceEnd: number;
  readonly text: string;
}

const tailCodeUnits = 512;

class StreamingTextReader {
  private readonly segmenter = new Intl.Segmenter(undefined, { granularity: "grapheme" });
  private readonly encoder = new TextEncoder();

  // Match the reveal's existing eligibility rules: only exact paragraph text in
  // the final uninterrupted run, with hard breaks skipped rather than stopping it.
  readProse(root: HTMLElement): Grapheme[] {
    const pieces = root.querySelectorAll<HTMLElement>("[data-text-kind]");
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

  // Plain targets use UTF-16 offsets across all descendant text nodes.
  readPlain(root: HTMLElement): Grapheme[] {
    const walker = root.ownerDocument.createTreeWalker(root, NodeFilter.SHOW_TEXT);
    let length = 0;
    while (walker.nextNode()) length += (walker.currentNode as Text).length;
    const tail: Grapheme[] = [];
    let budget = tailCodeUnits;
    let node = walker.currentNode === root ? null : (walker.currentNode as Text);
    while (node && budget > 0) {
      const nodeStart = length - node.length;
      const offset = Math.max(0, node.length - budget);
      const text = node.data.slice(offset);
      budget -= text.length;
      const run: Grapheme[] = [];
      for (const { index, segment } of this.segmenter.segment(text)) {
        if (offset > 0 && index === 0) continue;
        const start = offset + index;
        const end = start + segment.length;
        run.push({ node, start, end, sourceEnd: nodeStart + end, text: segment });
      }
      for (let position = run.length - 1; position >= 0; position--) tail.push(run[position]!);
      length = nodeStart;
      node = walker.previousNode() as Text | null;
    }
    return tail.reverse();
  }
}

let reader: StreamingTextReader | undefined;

export function readStreamingText(element: HTMLElement, kind: "plain" | "prose"): Grapheme[] {
  reader ??= new StreamingTextReader();
  return kind === "plain" ? reader.readPlain(element) : reader.readProse(element);
}

// Compare stable source coordinates and text, never DOM identity: Markdown or
// plain text can remount while representing the same source content.
export function appendedGraphemes(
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

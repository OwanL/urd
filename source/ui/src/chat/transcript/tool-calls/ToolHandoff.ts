import { previewFadeTiming } from "../viewport/LiveTranscriptHeight.ts";

interface Snapshot {
  readonly entryId: string;
  readonly rect: DOMRect;
  readonly anchor: Element;
  readonly offset: number;
  readonly clone: HTMLElement;
}

const duration = 180;
// Allow only subpixel layout rounding.
const positionTolerance = 1;

export class ToolHandoff {
  private root: HTMLElement | null = null;
  private scrollport: HTMLElement | null = null;
  private snapshots: Snapshot[] = [];
  private active = new Map<HTMLElement, () => void>();
  private preference: MutationObserver | null = null;
  private media: MediaQueryList | null = null;

  update(root: HTMLElement, scrollport: HTMLElement, eligible: ReadonlySet<string> | null): void {
    if (this.root !== root || this.scrollport !== scrollport) {
      this.reset();
      this.root = root;
      this.scrollport = scrollport;
      root.addEventListener("tool-handoff-snapshot", this.capture);
      root.addEventListener("pointerdown", this.interrupt);
      root.addEventListener("focusin", this.interrupt);
      this.media = matchMedia("(prefers-reduced-motion: reduce)");
      this.media.addEventListener("change", this.preferenceChanged);
      this.preference = new MutationObserver(() => {
        if (this.reduced()) this.cancel();
      });
      this.preference.observe(root.ownerDocument.documentElement, {
        attributes: true,
        attributeFilter: ["data-reduced-motion"],
      });
      return;
    }
    if (this.active.size && !root.querySelector("[data-tool-handoff-incoming]")) this.cancel();
    const snapshots = this.snapshots;
    this.snapshots = [];
    if (!eligible || this.reduced()) {
      this.cancel();
      return;
    }
    for (const snapshot of snapshots) {
      if (!eligible.has(snapshot.entryId) || !snapshot.anchor.isConnected) continue;
      const row = root.querySelector<HTMLElement>(
        `[data-transcript-row="${CSS.escape(snapshot.entryId)}"][data-transcript-kind="tool"],` +
          `[data-transcript-row="${CSS.escape(snapshot.entryId)}"][data-transcript-kind="toolCompletion"]`,
      );
      const content = row?.firstElementChild;
      if (!row || !(content instanceof HTMLElement) || !this.visible(row)) continue;
      const rect = row.getBoundingClientRect();
      const offset = rect.top - snapshot.anchor.getBoundingClientRect().top;
      if (
        Math.abs(rect.left - snapshot.rect.left) > positionTolerance ||
        Math.abs(offset - snapshot.offset) > positionTolerance ||
        Math.abs(rect.width - snapshot.rect.width) > positionTolerance
      )
        continue;
      this.start(row, content, snapshot);
    }
  }

  reset(): void {
    this.cancel();
    this.snapshots = [];
    this.root?.removeEventListener("tool-handoff-snapshot", this.capture);
    this.root?.removeEventListener("pointerdown", this.interrupt);
    this.root?.removeEventListener("focusin", this.interrupt);
    this.media?.removeEventListener("change", this.preferenceChanged);
    this.media = null;
    this.preference?.disconnect();
    this.preference = null;
    this.root = null;
    this.scrollport = null;
  }

  private interrupt = (): void => this.cancel();

  private preferenceChanged = (): void => {
    if (this.reduced()) this.cancel();
  };

  private capture = (event: Event): void => {
    if (!(event instanceof CustomEvent) || !this.root || this.reduced()) return;
    for (const entryId of event.detail as string[]) {
      const node = this.root.querySelector<HTMLElement>(
        `[data-streaming-draft="${CSS.escape(entryId)}"]`,
      );
      if (!node || !this.visible(node)) continue;
      const clone = node.cloneNode(true) as HTMLElement;
      // Promotion can follow the start of the preview fade. Cloning the DOM
      // alone would restore the command to full opacity for a frame.
      const closing = node.querySelector("[data-live-height-outgoing]");
      if (closing) clone.style.opacity = getComputedStyle(closing).opacity;
      for (const element of [clone, ...clone.querySelectorAll<HTMLElement>("*")]) {
        element.removeAttribute("id");
        element.removeAttribute("data-streaming-draft");
        element.removeAttribute("data-streaming-field");
      }
      // Promotion can clamp scrollTop and recycle rows at the other end of the
      // window. Measure from the last durable block before the draft group.
      const anchor = node.parentElement?.previousElementSibling ?? this.root;
      const rect = node.getBoundingClientRect();
      const offset = rect.top - anchor.getBoundingClientRect().top;
      this.snapshots.push({ entryId, rect, anchor, offset, clone });
    }
    // A snapshot without a corresponding live update is not a handoff.
    queueMicrotask(() => {
      this.snapshots = [];
    });
  };

  private visible(node: HTMLElement): boolean {
    if (
      !this.root?.isConnected ||
      !this.scrollport ||
      !node.isConnected ||
      node.closest("[inert], [aria-hidden=true]")
    )
      return false;
    const style = getComputedStyle(node);
    if (style.visibility !== "visible" || style.display === "none") return false;
    const rect = node.getBoundingClientRect();
    const bounds = this.scrollport.getBoundingClientRect();
    return (
      rect.width > 0 &&
      rect.height > 0 &&
      rect.bottom > bounds.top &&
      rect.top < bounds.bottom &&
      rect.right > bounds.left &&
      rect.left < bounds.right
    );
  }

  private reduced(): boolean {
    return (
      !!this.root?.ownerDocument.documentElement.hasAttribute("data-reduced-motion") ||
      matchMedia("(prefers-reduced-motion: reduce)").matches
    );
  }

  private start(row: HTMLElement, content: HTMLElement, snapshot: Snapshot): void {
    this.active.get(row)?.();
    const clone = snapshot.clone;
    clone.setAttribute("aria-hidden", "true");
    clone.setAttribute("inert", "");
    clone.setAttribute("data-tool-handoff-outgoing", "");
    Object.assign(clone.style, {
      position: "absolute",
      top: "0",
      left: "0",
      width: `${snapshot.rect.width}px`,
      height: `${snapshot.rect.height}px`,
      overflow: "clip",
      margin: "0",
      pointerEvents: "none",
      zIndex: "1",
    });
    const position = row.style.position;
    row.style.position = "relative";
    row.appendChild(clone);
    const preview = clone.querySelector<HTMLElement>(
      "[data-live-height-preview], [data-live-height-outgoing]",
    );
    // Fade the closing preview below the new header without superimposing
    // the old title (such as Terminal) on the command itself.
    if (preview) {
      const header = clone.querySelector<HTMLElement>(".tool-call-header");
      if (header) header.style.visibility = "hidden";
      preview.scrollTop = preview.scrollHeight;
    }
    content.setAttribute("data-tool-handoff-incoming", "");
    const outgoing = clone.animate(
      [{ opacity: clone.style.opacity || 1 }, { opacity: 0 }],
      preview ? { ...previewFadeTiming, fill: "both" } : { duration, easing: "ease-out" },
    );
    const incoming = preview
      ? null
      : content.animate([{ opacity: 0 }, { opacity: 1 }], { duration, easing: "ease-out" });
    const finish = () => {
      outgoing.cancel();
      incoming?.cancel();
      clone.remove();
      content.removeAttribute("data-tool-handoff-incoming");
      row.style.position = position;
      if (this.active.get(row) === finish) this.active.delete(row);
    };
    this.active.set(row, finish);
    outgoing.onfinish = finish;
  }

  private cancel(): void {
    for (const finish of this.active.values()) finish();
    this.snapshots = [];
  }
}

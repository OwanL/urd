export interface LiveHeightTarget {
  readonly key: string;
  readonly row: HTMLElement;
  readonly content: HTMLElement;
  readonly enter: boolean;
  readonly entryFloor?: HTMLElement;
  readonly preview?: HTMLElement;
}

interface HeightState {
  target: LiveHeightTarget;
  height: number;
  width: number;
  animation: Animation | null;
  outgoing: HTMLElement | null;
  from: number;
  to: number;
  overflow: string;
  overflowPriority: string;
}

const duration = 180;
const tolerance = 0.25;

// A padding-free row wraps a margin-free, unconstrained content element.
function measure(content: HTMLElement): { height: number; width: number } {
  const { height, width } = content.getBoundingClientRect();
  return { height, width };
}

function clonePreview(preview: HTMLElement): HTMLElement {
  const outgoing = preview.cloneNode(true) as HTMLElement;
  outgoing.removeAttribute("data-live-height-preview");
  outgoing.setAttribute("data-live-height-outgoing", "");
  outgoing.setAttribute("aria-hidden", "true");
  outgoing.inert = true;
  outgoing.querySelector("[data-streaming-field]")?.removeAttribute("data-streaming-field");
  return outgoing;
}

export class LiveTranscriptHeight {
  private root: HTMLElement | null = null;
  private states = new Map<string, HeightState>();
  private contents = new Map<Element, HeightState>();
  private observer: ResizeObserver | null = null;
  private preference: MutationObserver | null = null;
  private observing = false;
  private rootWidth = 0;

  update(
    root: HTMLElement,
    targets: readonly LiveHeightTarget[],
    animate: boolean,
    observeChanges = true,
  ): void {
    if (this.root !== root) {
      this.reset();
      this.attach(root);
    }
    this.observing = observeChanges;
    const width = root.getBoundingClientRect().width;
    const widthChanged = Math.abs(width - this.rootWidth) > tolerance;
    this.rootWidth = width;
    // Read every height before cancelling or starting any animation.
    const measurements = targets.map((target) => {
      const previous = this.states.get(target.key);
      return {
        target,
        previous,
        size: measure(target.content),
        current: previous ? this.currentHeight(previous) : 0,
        entryHeight: previous ? 0 : (target.entryFloor?.getBoundingClientRect().height ?? 0),
      };
    });
    const retained = new Set(targets.map(({ key }) => key));
    for (const [key, state] of this.states) {
      if (!retained.has(key)) {
        this.remove(state);
        this.states.delete(key);
      }
    }
    for (const { target, previous, size, current, entryHeight } of measurements) {
      const replaced =
        previous &&
        (previous.target.row !== target.row || previous.target.content !== target.content);
      const resumeAt = previous?.animation?.currentTime;
      const preview = previous?.outgoing ?? previous?.target.preview;
      if (replaced) this.remove(previous);
      const state = replaced || !previous ? this.create(target, size) : previous;
      const contentWidthChanged = previous && Math.abs(previous.width - size.width) > tolerance;
      const changed = previous && Math.abs(previous.height - size.height) > tolerance;
      state.target = target;
      state.height = size.height;
      state.width = size.width;
      this.states.set(target.key, state);
      if (
        !animate ||
        widthChanged ||
        contentWidthChanged ||
        this.reduced() ||
        this.interacting(target.row)
      ) {
        this.finish(state);
      } else if (changed) {
        this.start(state, current, size.height, preview);
      } else if (replaced && resumeAt != null) {
        // A new viewport with the same geometry must not restart the easing.
        this.start(state, previous.from, previous.to, preview, resumeAt);
      } else if (!previous && target.enter && size.height - entryHeight > tolerance) {
        this.start(state, entryHeight, size.height);
      }
    }
  }

  suspend(): void {
    this.observing = false;
  }

  reset(): void {
    for (const state of this.states.values()) this.remove(state);
    this.states.clear();
    this.contents.clear();
    this.observer?.disconnect();
    this.preference?.disconnect();
    if (this.root) {
      this.root.removeEventListener("pointerdown", this.finishAll);
      this.root.removeEventListener("focusin", this.finishAll);
      this.root.removeEventListener("beforematch", this.finishAll);
      this.root.ownerDocument.removeEventListener("selectionchange", this.selectionChanged);
      this.root.ownerDocument.removeEventListener("keydown", this.keyDown, true);
    }
    this.root = null;
    this.observer = null;
    this.preference = null;
    this.observing = false;
    this.rootWidth = 0;
  }

  private attach(root: HTMLElement): void {
    this.root = root;
    this.rootWidth = root.getBoundingClientRect().width;
    this.observer = new ResizeObserver((entries) => {
      if (!this.observing) return;
      const width = root.getBoundingClientRect().width;
      const widthChanged = Math.abs(width - this.rootWidth) > tolerance;
      this.rootWidth = width;
      const measurements = entries.flatMap(({ target }) => {
        const state = this.contents.get(target);
        return state
          ? [{ state, size: measure(state.target.content), current: this.currentHeight(state) }]
          : [];
      });
      if (widthChanged) this.finishAll();
      for (const { state, size, current } of measurements) {
        const changed = Math.abs(state.height - size.height) > tolerance;
        const contentWidthChanged = Math.abs(state.width - size.width) > tolerance;
        state.height = size.height;
        state.width = size.width;
        if (
          widthChanged ||
          contentWidthChanged ||
          this.reduced() ||
          this.interacting(state.target.row)
        ) {
          this.finish(state);
        } else if (changed) {
          this.start(state, current, size.height);
        }
      }
    });
    this.preference = new MutationObserver(() => {
      if (this.reduced()) this.finishAll();
    });
    this.preference.observe(root.ownerDocument.documentElement, {
      attributes: true,
      attributeFilter: ["data-reduced-motion"],
    });
    root.addEventListener("pointerdown", this.finishAll);
    root.addEventListener("focusin", this.finishAll);
    root.addEventListener("beforematch", this.finishAll);
    root.ownerDocument.addEventListener("selectionchange", this.selectionChanged);
    root.ownerDocument.addEventListener("keydown", this.keyDown, true);
  }

  private create(target: LiveHeightTarget, size: { height: number; width: number }): HeightState {
    const state: HeightState = {
      target,
      ...size,
      animation: null,
      outgoing: null,
      from: 0,
      to: 0,
      overflow: "",
      overflowPriority: "",
    };
    this.contents.set(target.content, state);
    this.observer?.observe(target.content);
    return state;
  }

  private remove(state: HeightState): void {
    this.finish(state);
    this.observer?.unobserve(state.target.content);
    this.contents.delete(state.target.content);
  }

  private currentHeight(state: HeightState): number {
    if (!state.animation) return state.height;
    if (state.target.row.isConnected) return state.target.row.getBoundingClientRect().height;
    const progress = state.animation.effect?.getComputedTiming().progress ?? 1;
    return state.from + (state.to - state.from) * progress;
  }

  private start(
    state: HeightState,
    from: number,
    to: number,
    preview = state.outgoing ?? undefined,
    resumeAt?: CSSNumberish,
  ): void {
    this.finish(state);
    if (Math.abs(from - to) <= tolerance) return;
    const { row, entryFloor } = state.target;
    if (from > to && entryFloor && !state.target.preview && preview) {
      // Preview text has already left the layout. Keep a visual copy under the
      // header so the same height animation clips the text, not empty space.
      const outgoing = preview.hasAttribute("data-live-height-outgoing")
        ? preview
        : clonePreview(preview);
      outgoing.style.insetBlockStart = `${entryFloor.getBoundingClientRect().bottom - row.getBoundingClientRect().top}px`;
      row.appendChild(outgoing);
      outgoing.scrollTop = outgoing.scrollHeight;
      state.outgoing = outgoing;
    }
    state.overflow = row.style.getPropertyValue("overflow");
    state.overflowPriority = row.style.getPropertyPriority("overflow");
    row.style.setProperty("overflow", "clip");
    state.from = Math.max(0, from);
    state.to = Math.max(0, to);
    const animation = row.animate([{ height: `${state.from}px` }, { height: `${state.to}px` }], {
      duration,
      easing: "cubic-bezier(0.2, 0, 0, 1)",
      fill: "both",
    });
    if (resumeAt !== undefined) animation.currentTime = resumeAt;
    state.animation = animation;
    animation.onfinish = () => {
      if (state.animation === animation) this.finish(state);
    };
  }

  private finish(state: HeightState): void {
    if (!state.animation) return;
    state.animation.cancel();
    state.animation = null;
    state.outgoing?.remove();
    state.outgoing = null;
    if (state.overflow)
      state.target.row.style.setProperty("overflow", state.overflow, state.overflowPriority);
    else state.target.row.style.removeProperty("overflow");
  }

  private reduced(): boolean {
    return this.root?.ownerDocument.documentElement.hasAttribute("data-reduced-motion") ?? false;
  }

  private interacting(row: HTMLElement): boolean {
    const document = row.ownerDocument;
    if (row.contains(document.activeElement)) return true;
    const selection = document.getSelection();
    if (!selection || selection.isCollapsed) return false;
    for (let i = 0; i < selection.rangeCount; i++) {
      if (selection.getRangeAt(i).intersectsNode(row)) return true;
    }
    return false;
  }

  private finishAll = (): void => {
    for (const state of this.states.values()) this.finish(state);
  };

  private selectionChanged = (): void => {
    for (const state of this.states.values()) {
      if (state.animation && this.interacting(state.target.row)) this.finish(state);
    }
  };

  private keyDown = (event: KeyboardEvent): void => {
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "f") this.finishAll();
  };
}

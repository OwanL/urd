export interface LiveHeightTarget {
  readonly key: string;
  readonly row: HTMLElement;
  readonly content: HTMLElement;
  readonly enter: boolean;
  readonly continuationOf?: string;
  readonly entryFloor?: HTMLElement;
  readonly preview?: HTMLElement;
  readonly awaitingQuestion?: boolean;
}

interface Entrance {
  progress: number;
  start: number;
  end: number;
  preceding: number;
}

interface HeightState {
  target: LiveHeightTarget;
  height: number;
  width: number;
  animation: Animation | null;
  entrance: Entrance | null;
  outgoing: HTMLElement | null;
  from: number;
  to: number;
  overflow: string;
  overflowPriority: string;
}

export const liveHeightTiming = { duration: 180, easing: "cubic-bezier(0.2, 0, 0, 1)" };
const tolerance = 0.25;

function playback(animation?: Animation | null) {
  if (!animation || animation.currentTime == null) return null;
  return {
    elapsed: animation.currentTime,
    startTime: animation.startTime,
    progress: animation.effect?.getComputedTiming().progress ?? 0,
  };
}

// A response header can change the remaining distance mid-flight. Keep the
// original clock and interpolate from the visible height over the remaining arc.
function retarget(entrance: Entrance | null, progress = 0): Entrance | null {
  if (!entrance || progress <= entrance.progress) return entrance;
  return { progress, start: progress, end: 1, preceding: 0 };
}

// Height reveals successive blocks in order. Their content moves as one, including
// the bottom padding and any distance still to be revealed in preceding blocks.
function heightFrames(from: number, to: number, entrance: Entrance | null): Keyframe[] {
  const initial = { height: `${from}px` };
  const final = { height: `${to}px` };
  if (!entrance) return [initial, final];
  const { progress, start, end, preceding } = entrance;
  const offset = (at: number, extra = 0) =>
    `calc(var(--transcript-bottom-space) * ${1 - at} + ${extra}px)`;
  const first = { ...initial, "--composer-offset": offset(progress, preceding) };
  const frames: Keyframe[] = [first];
  if (progress > 0) frames.push({ ...first, offset: progress });
  if (start > progress)
    frames.push({ ...initial, offset: start, "--composer-offset": offset(start) });
  if (end < 1) frames.push({ ...final, offset: end });
  frames.push({ ...final, "--composer-offset": "0px" });
  return frames;
}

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
        entrance: previous?.entrance ?? null,
        clock: playback(previous?.animation),
        size: measure(target.content),
        from: previous
          ? this.currentHeight(previous)
          : (target.entryFloor?.getBoundingClientRect().height ?? 0),
      };
    });
    // One pending row can become several consecutive blocks. Carry its visible
    // height into those blocks instead of leaving a gap below the first one.
    let first: (typeof measurements)[number] | undefined;
    for (const block of measurements) {
      const { continuationOf } = block.target;
      if (!continuationOf) {
        first = block;
        continue;
      }
      if (block.previous || first?.target.key !== continuationOf) continue;
      if (first.entrance) block.clock = first.clock;
      const remaining = first.from - first.size.height;
      if (remaining <= 0) continue;
      block.from = Math.min(remaining, block.size.height);
      first.from -= block.from;
    }
    const tail = measurements.findLast(({ size }) => size.height > 0);
    const user = tail?.target.continuationOf ?? tail?.target.key;
    // Only the bottommost new submission has free space below it. Reveal its
    // blocks together, offsetting each by the unrevealed height above it.
    if (
      tail &&
      !tail.previous &&
      tail.target.enter &&
      user?.startsWith("tail/user/") &&
      root.scrollHeight > root.clientHeight
    ) {
      const blocks = measurements.filter(
        ({ target }) => (target.continuationOf ?? target.key) === user,
      );
      const total = blocks.reduce(
        (sum, block) => sum + Math.max(0, block.size.height - block.from),
        0,
      );
      let preceding = 0;
      for (const block of blocks) {
        const progress = block.clock?.progress ?? 0;
        const remaining = Math.max(0, block.size.height - block.from);
        if (total && (block.clock || remaining)) {
          const start = progress + (1 - progress) * (preceding / total);
          const end = progress + (1 - progress) * ((preceding + remaining) / total);
          block.entrance = { progress, start, end, preceding };
        }
        preceding += remaining;
      }
    }
    const retained = new Set(targets.map(({ key }) => key));
    for (const [key, state] of this.states) {
      if (!retained.has(key)) {
        this.remove(state);
        this.states.delete(key);
      }
    }
    for (const { target, previous, size, from, entrance, clock } of measurements) {
      const replaced =
        previous &&
        (previous.target.row !== target.row || previous.target.content !== target.content);
      const preview = previous?.outgoing ?? previous?.target.preview;
      if (replaced) this.remove(previous);
      const state = replaced || !previous ? this.create(target, size) : previous;
      const contentWidthChanged = previous && Math.abs(previous.width - size.width) > tolerance;
      const changed = previous && Math.abs(previous.height - size.height) > tolerance;
      const release = previous?.target.awaitingQuestion && !target.awaitingQuestion;
      state.target = target;
      state.height = size.height;
      state.width = size.width;
      this.states.set(target.key, state);
      if (
        !animate ||
        release ||
        widthChanged ||
        contentWidthChanged ||
        this.reduced() ||
        this.interacting(target.row)
      ) {
        this.finish(state);
      } else if (changed || (!previous && target.enter && (entrance || size.height > from))) {
        this.start(
          state,
          from,
          size.height,
          retarget(entrance, clock?.progress),
          preview,
          entrance ? clock : null,
        );
      } else if (replaced && clock) {
        // A new viewport with the same geometry must not restart the easing.
        this.start(state, previous.from, previous.to, entrance, preview, clock);
      }
    }
  }

  releaseQuestionPreview(): void {
    for (const state of this.states.values()) {
      if (state.target.awaitingQuestion) this.finish(state);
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
      entrance: null,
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
    let progress = state.animation.effect?.getComputedTiming().progress ?? 1;
    if (state.entrance) {
      const { start, end } = state.entrance;
      if (start === end) return state.to;
      progress = Math.max(0, Math.min(1, (progress - start) / (end - start)));
    }
    return state.from + (state.to - state.from) * progress;
  }

  private start(
    state: HeightState,
    from: number,
    to: number,
    entrance = retarget(state.entrance, state.animation?.effect?.getComputedTiming().progress ?? 0),
    preview = state.outgoing ?? undefined,
    clock = state.entrance ? playback(state.animation) : null,
  ): void {
    this.finish(state);
    if (!entrance && Math.abs(from - to) <= tolerance) return;
    const { row, entryFloor } = state.target;
    state.entrance = entrance;
    if (entrance) row.setAttribute("data-from-composer", "");
    const closingPreview = from > to && !state.target.preview && preview;
    if (closingPreview && (entryFloor || state.target.awaitingQuestion)) {
      // Preview text has already left the layout. Keep a visual copy under the
      // header so the same height animation clips the text, not empty space.
      const outgoing = preview.hasAttribute("data-live-height-outgoing")
        ? preview
        : clonePreview(preview);
      if (entryFloor)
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
    const animation = row.animate(heightFrames(state.from, state.to, entrance), {
      ...liveHeightTiming,
      ...(entrance && { easing: "ease-out" }),
      fill: "both",
    });
    if (clock?.startTime != null) animation.startTime = clock.startTime;
    else if (clock) animation.currentTime = clock.elapsed;
    // The question is fetched separately. Transfer the space to its tray on arrival
    // instead of collapsing the preview and then pushing the transcript back up.
    if (closingPreview && state.target.awaitingQuestion) animation.pause();
    state.animation = animation;
    animation.onfinish = () => {
      if (state.animation === animation) this.finish(state);
    };
  }

  private finish(state: HeightState): void {
    if (!state.animation) return;
    state.animation.cancel();
    state.animation = null;
    state.entrance = null;
    state.target.row.removeAttribute("data-from-composer");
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

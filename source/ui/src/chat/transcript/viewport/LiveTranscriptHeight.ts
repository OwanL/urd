export interface LiveHeightTarget {
  readonly key: string;
  readonly row: HTMLElement;
  readonly content: HTMLElement;
  readonly enter: boolean;
  readonly continuationOf?: string;
  readonly foldedKeys?: readonly string[];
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
  limit: { from: number; to: number; animation: Animation } | null;
  from: number;
  to: number;
  overflow: string;
  overflowPriority: string;
}

export const liveHeightTiming = { duration: 180, easing: "cubic-bezier(0.2, 0, 0, 1)" };
export const collapseTiming = { duration: 215, easing: "cubic-bezier(0.33, 0, 0.2, 1)" };
export const previewFadeTiming = { duration: 220, easing: "ease-in-out" };
const tolerance = 0.25;

// Only the last preview in a batch leaves space for a line of prose. Shrink
// excess lines first, then release the remainder if no reply took its place.
// Put both phases in the easing so currentHeight also works on detached rows.
function previewCollapseTiming(preview: HTMLElement, distance: number) {
  if (preview.dataset.continueBatch === "true") return previewFadeTiming;
  const replyLine = 40;
  const reserved = Math.min(1, replyLine / distance);
  const releaseAt = 500;
  const duration = releaseAt + previewFadeTiming.duration;
  const samples = 36;
  const ease = (t: number) => t * t * (3 - 2 * t);
  const points = Array.from({ length: samples + 1 }, (_, index) => {
    const elapsed = (index / samples) * duration;
    const shrink = ease(Math.min(1, elapsed / 260));
    const release = ease(Math.max(0, (elapsed - releaseAt) / previewFadeTiming.duration));
    return (1 - reserved) * shrink + reserved * release;
  });
  return { duration, easing: `linear(${points.join(",")})` };
}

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

interface MeasuredRow {
  target: LiveHeightTarget;
  previous: HeightState | undefined;
  size: { height: number; width: number };
  from: number;
  limit: number | undefined;
  limitFrom: number;
}

// Make room in the nearest closing preview for each new line below it. A
// draft's header is already visible, so transfer its share immediately.
function sharePreviewSpace(rows: MeasuredRow[]) {
  let growth = 0;
  let immediate = 0;
  for (let i = rows.length - 1; i >= 0; i--) {
    const row = rows[i]!;
    const { previous, target, size, from } = row;
    if (
      target.awaitingQuestion ||
      target.key.startsWith("tail/") ||
      previous?.outgoing?.hasAttribute("data-work-fold")
    )
      continue;
    if (growth > 0 && !target.preview && (previous?.outgoing || previous?.target.preview)) {
      // Space already retracted or promised to an earlier row can't be spent twice.
      const available = Math.min(from, row.limit ?? from);
      const taken = Math.min(growth, Math.max(0, available - size.height));
      row.limit = available - taken;
      row.limitFrom = Math.max(row.limit, from - immediate);
      growth -= taken;
      immediate = Math.max(0, immediate - taken);
    }
    if (previous) growth += Math.max(0, size.height - previous.height);
    else if (target.enter) {
      growth += size.height;
      immediate += from;
    }
  }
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
      const size = measure(target.content);
      const fold =
        target.foldedKeys && !previous && animate && !widthChanged && !this.reduced()
          ? this.foldWork(target.foldedKeys, size.height, root.clientHeight)
          : null;
      return {
        target,
        previous,
        fold,
        entrance: previous?.entrance ?? null,
        clock: playback(previous?.animation),
        limit: previous?.limit?.to,
        limitFrom: 0,
        size,
        from: previous
          ? this.currentHeight(previous)
          : (fold?.height ?? target.entryFloor?.getBoundingClientRect().height ?? 0),
      };
    });
    // One pending row can become several consecutive blocks. Carry its visible
    // height into those blocks instead of leaving a gap below the first one.
    const tail = measurements.findLast(({ size }) => size.height > 0);
    let first: (typeof measurements)[number] | undefined;
    for (const block of measurements) {
      const { continuationOf } = block.target;
      if (!continuationOf) {
        first = block;
        continue;
      }
      if (block.previous) continue;
      // A tall message can fill the viewport without its first block. Work back
      // from the bottom, carrying only what the preview still has left to reveal.
      if (first?.target.key !== continuationOf) {
        block.from = block.size.height;
        const preview = this.states.get(continuationOf);
        if (block === tail && block.target.enter && preview && block.from > root.clientHeight) {
          // The response header below the bubble is new, even for a settled preview.
          const bubble = block.target.content.querySelector(".message-user");
          if (bubble) block.from = bubble.getBoundingClientRect().height;
          if (preview.entrance) {
            block.clock = playback(preview.animation);
            block.from -= preview.height - this.currentHeight(preview);
          }
          // Never uncover history that the virtual window hasn't mounted yet.
          block.from = Math.max(root.clientHeight, block.from);
        }
        continue;
      }
      if (first.entrance) block.clock = first.clock;
      const remaining = first.from - first.size.height;
      if (remaining <= 0) continue;
      block.from = Math.min(remaining, block.size.height);
      first.from -= block.from;
    }
    // A queued input is already on screen in the status section. Spend its
    // vacated height on the promoted blocks, in order, before growing either.
    const status = measurements.find(({ target }) => target.key === "tail/status");
    let promoted: string | undefined;
    if (status && status.from > status.size.height) {
      for (const block of measurements) {
        const { target, previous } = block;
        const key = target.continuationOf ?? target.key;
        if (previous || !target.enter || !key.startsWith("tail/user/")) continue;
        promoted = key;
        const transfer = Math.min(status.from - status.size.height, block.size.height - block.from);
        block.from += transfer;
        status.from -= transfer;
        if (status.from <= status.size.height) break;
      }
    }
    const user = tail?.target.continuationOf ?? tail?.target.key;
    // Only the bottommost new submission has free space below it. Reveal its
    // blocks together, offsetting each by the unrevealed height above it.
    if (
      tail &&
      !tail.previous &&
      user !== promoted &&
      tail.target.enter &&
      user?.startsWith("tail/user/") &&
      // A header can extend the last slice of an already settled bubble.
      // Only carry a composer offset across the split if it's still moving.
      (!this.states.has(user) || tail.clock) &&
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
    sharePreviewSpace(measurements);
    const retained = new Set(targets.map(({ key }) => key));
    for (const [key, state] of this.states) {
      if (!retained.has(key)) {
        this.remove(state);
        this.states.delete(key);
      }
    }
    for (const {
      target,
      previous,
      fold,
      size,
      from,
      entrance,
      clock,
      limit,
      limitFrom,
    } of measurements) {
      const replaced =
        previous &&
        (previous.target.row !== target.row || previous.target.content !== target.content);
      const preview = fold?.content ?? previous?.outgoing ?? previous?.target.preview;
      if (replaced) this.remove(previous);
      const state = replaced || !previous ? this.create(target, size) : previous;
      const contentWidthChanged = previous && Math.abs(previous.width - size.width) > tolerance;
      const changed =
        previous &&
        (Math.abs(previous.height - size.height) > tolerance ||
          (target === status?.target && !!promoted));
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
      } else if (
        fold ||
        changed ||
        (!previous && target.enter && (entrance || size.height > from))
      ) {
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
      if (state.outgoing && limit !== undefined && state.limit?.to !== limit) {
        // Cap the timed collapse with the same easing as the incoming rows.
        state.limit?.animation.cancel();
        const start = limitFrom || from;
        const animation = target.row.animate(
          [{ maxHeight: `${start}px` }, { maxHeight: `${limit}px` }],
          { ...liveHeightTiming, fill: "both" },
        );
        state.limit = { from: start, to: limit, animation };
      }
      // The slide borrows the bottom padding only until another row, e.g. a
      // fast question draft, occupies it. Keep revealing within the row itself.
      if (state.entrance && (target.continuationOf ?? target.key) !== user)
        target.row.removeAttribute("data-from-composer");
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
      limit: null,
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

  // Carry only a short mounted group into its replacement. The inert copy
  // fades within the shrinking row, never in the viewport's anchor list.
  private foldWork(keys: readonly string[], summary: number, viewport: number) {
    const rows: HTMLElement[] = [];
    let height = 0;
    for (const key of keys) {
      const state = this.states.get(key);
      if (!state) return null;
      height += this.currentHeight(state);
      if (height > viewport) return null;
      rows.push(state.target.content);
    }
    if (height <= summary || rows.some((row) => row.querySelector("img, video, iframe")))
      return null;
    const content = document.createElement("div");
    content.setAttribute("data-work-fold", "");
    content.setAttribute("data-live-height-outgoing", "");
    content.setAttribute("aria-hidden", "true");
    content.inert = true;
    for (const row of rows) content.append(row.cloneNode(true));
    for (const node of content.querySelectorAll(
      "[id], [data-streaming-field], [data-transcript-source-mapping], [data-live-height-content]",
    )) {
      node.removeAttribute("id");
      node.removeAttribute("data-streaming-field");
      node.removeAttribute("data-transcript-source-mapping");
      node.removeAttribute("data-live-height-content");
    }
    return { height, content };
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
    const height = state.from + (state.to - state.from) * progress;
    if (!state.limit) return height;
    const { from, to, animation } = state.limit;
    const capped = animation.effect?.getComputedTiming().progress ?? 1;
    return Math.min(height, from + (to - from) * capped);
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
    const folding = closingPreview && preview.hasAttribute("data-work-fold");
    const tool = closingPreview && !folding && !state.target.awaitingQuestion;
    // A surface swap can remove the handoff overlay mid-collapse. Carry the
    // preview and its clock across that swap, without painting a second copy.
    if (tool && row.querySelector("[data-tool-handoff-outgoing]")) {
      state.outgoing = preview;
    } else if (closingPreview) {
      // Preview text has already left the layout. Keep a visual copy under the
      // header so the same height animation clips the text, not empty space.
      const outgoing = preview.hasAttribute("data-live-height-outgoing")
        ? preview
        : clonePreview(preview);
      if (entryFloor)
        outgoing.style.insetBlockStart = `${entryFloor.getBoundingClientRect().bottom - row.getBoundingClientRect().top}px`;
      row.appendChild(outgoing);
      if (tool) {
        const fade = outgoing.animate([{ opacity: 1 }, { opacity: 0 }], {
          ...previewFadeTiming,
          fill: "both",
        });
        if (clock) fade.currentTime = clock.elapsed;
      }
      outgoing.scrollTop = outgoing.scrollHeight;
      state.outgoing = outgoing;
    }
    state.overflow = row.style.getPropertyValue("overflow");
    state.overflowPriority = row.style.getPropertyPriority("overflow");
    row.style.setProperty("overflow", "clip");
    state.from = Math.max(0, from);
    state.to = Math.max(0, to);
    const animation = row.animate(heightFrames(state.from, state.to, entrance), {
      ...(folding
        ? collapseTiming
        : tool
          ? previewCollapseTiming(preview, from - to)
          : liveHeightTiming),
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
    state.limit?.animation.cancel();
    state.limit = null;
    state.entrance = null;
    state.target.row.removeAttribute("data-from-composer");
    if (state.outgoing?.parentElement === state.target.row) state.outgoing.remove();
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

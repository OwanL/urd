import { visibleTranscriptArea } from "./TranscriptVisibleArea.ts";

type Priority = "outside" | "retained" | "near" | "visible";

type ImageWork = {
  bytes: number;
  start(): Promise<void>;
  stop(): Promise<void>;
  decoded(): boolean;
  pinned(): boolean;
  blocked(value: boolean): void;
};

type ImageDemand = {
  work: ImageWork;
  priority: Priority;
  distance: number;
  keepOversizedUntil: number;
  state: "idle" | "loading" | "releasing";
  disposed: boolean;
};

const rank: Record<Priority, number> = { outside: 0, retained: 1, near: 2, visible: 3 };
const byteLimit = 24 * 1024 * 1024;
const retainedLimit = 8;
const decodeLimit = 2;
const oversizedGraceMs = 1_200;
const oversizedRetentionDistance = 144;

// Images share a small budget across transcript panes. Releasing work keeps its
// slot until abort and decode have settled, so rapid scrolling cannot exceed it.
class ImageQueue {
  private items = new Set<ImageDemand>();
  private starting = 0;
  private scheduled = false;
  private graceTimer: ReturnType<typeof setTimeout> | undefined;

  watch(work: ImageWork) {
    const item: ImageDemand = {
      work,
      priority: "outside",
      distance: Infinity,
      keepOversizedUntil: 0,
      state: "idle",
      disposed: false,
    };
    this.items.add(item);
    return {
      update: (priority: Priority, distance: number) => {
        if (item.disposed) return;
        if (item.priority === "visible" && priority !== "visible" && work.bytes > byteLimit)
          item.keepOversizedUntil = work.decoded() ? performance.now() + oversizedGraceMs : 0;
        item.priority = priority;
        item.distance = distance;
        if (priority !== "visible") work.blocked(false);
        this.schedule();
      },
      dispose: () => {
        item.disposed = true;
        item.priority = "outside";
        this.schedule();
      },
    };
  }

  private schedule() {
    if (this.scheduled) return;
    this.scheduled = true;
    queueMicrotask(() => {
      this.scheduled = false;
      this.drain();
    });
  }

  private drain() {
    clearTimeout(this.graceTimer);
    this.graceTimer = undefined;
    for (const item of this.items) {
      if (item.state === "idle" && item.disposed) this.items.delete(item);
      else if (
        item.state === "loading" &&
        (item.disposed || (item.priority === "outside" && !item.work.pinned()))
      )
        this.release(item);
    }
    const owned = [...this.items].filter((item) => item.state !== "idle");
    if (owned.some((item) => item.state === "releasing")) return;
    let bytes = owned.reduce((sum, item) => sum + item.work.bytes, 0);
    if (owned.length > retainedLimit || bytes > byteLimit) {
      const victim = owned
        .filter((item) => item.priority !== "visible" && !item.work.pinned())
        .sort((a, b) => rank[a.priority] - rank[b.priority] || b.distance - a.distance)[0];
      if (victim) {
        const grace = victim.keepOversizedUntil - performance.now();
        if (
          owned.length === 1 &&
          victim.distance <= oversizedRetentionDistance &&
          grace > 0 &&
          ![...this.items].some((item) => item.priority === "visible" && item.state === "idle")
        ) {
          // A short reversal keeps the same image and GIF playback, unless visible work needs its slot.
          this.graceTimer = setTimeout(() => this.schedule(), grace);
          return;
        }
        this.release(victim);
        return;
      }
    }
    if (this.starting >= decodeLimit) return;
    const candidates = [...this.items]
      .filter((item) => item.state === "idle" && rank[item.priority] >= rank.near)
      .sort((a, b) => rank[b.priority] - rank[a.priority] || a.distance - b.distance);
    for (const item of candidates) {
      const visible = item.priority === "visible";
      if (!visible && item.work.bytes > byteLimit) continue;
      if (owned.length + 1 > retainedLimit || bytes + item.work.bytes > byteLimit) {
        const victim = owned
          .filter((active) => rank[active.priority] < rank[item.priority] && !active.work.pinned())
          .sort((a, b) => rank[a.priority] - rank[b.priority] || b.distance - a.distance)[0];
        if (victim) {
          this.release(victim);
          return;
        }
        // One visible image may exceed the soft byte limit, but never two.
        if (!visible || owned.length) {
          if (visible) item.work.blocked(true);
          continue;
        }
      }
      item.state = "loading";
      item.work.blocked(false);
      owned.push(item);
      bytes += item.work.bytes;
      this.starting++;
      const finished = () => {
        this.starting--;
        this.schedule();
      };
      void item.work.start().then(finished, finished);
      if (this.starting >= decodeLimit) return;
    }
  }

  private release(item: ImageDemand) {
    item.keepOversizedUntil = 0;
    item.state = "releasing";
    const finished = () => {
      item.state = "idle";
      this.schedule();
    };
    void item.work.stop().then(finished, finished);
  }
}

export const imageQueue = new ImageQueue();

type Listener = (priority: Priority, distance: number) => void;
const windows = new WeakMap<HTMLElement, ImageWindow>();

export function observeImage(root: HTMLElement, target: HTMLElement, listener: Listener) {
  let window = windows.get(root);
  if (!window) {
    window = new ImageWindow(root);
    windows.set(root, window);
  }
  return window.observe(target, listener);
}

// IntersectionObserver bounds the set measured during scrolling. The wider
// retention window avoids repeated decode/revoke at the edge of the near window.
class ImageWindow {
  private targets = new Map<HTMLElement, Listener>();
  private nearby = new Map<HTMLElement, boolean>();
  private observer: IntersectionObserver;
  private resize: ResizeObserver;
  private frame = 0;
  private top: number;
  private direction: "forward" | "backward" | null = null;

  private root: HTMLElement;
  private area: HTMLElement;

  constructor(root: HTMLElement) {
    this.root = root;
    this.area = visibleTranscriptArea(root);
    this.top = root.scrollTop;
    this.observer = new IntersectionObserver(
      (entries) => {
        for (const entry of entries) {
          const target = entry.target as HTMLElement;
          if (!this.targets.has(target)) continue;
          this.nearby.set(target, entry.isIntersecting);
        }
        this.schedule();
      },
      { root, rootMargin: "448px 0px" },
    );
    this.resize = new ResizeObserver(this.schedule);
    this.resize.observe(this.area);
    root.addEventListener("scroll", this.schedule, { passive: true });
  }

  observe(target: HTMLElement, listener: Listener) {
    this.targets.set(target, listener);
    this.observer.observe(target);
    this.resize.observe(target);
    return () => {
      this.targets.delete(target);
      this.nearby.delete(target);
      this.observer.unobserve(target);
      this.resize.unobserve(target);
      if (this.targets.size) return;
      cancelAnimationFrame(this.frame);
      this.observer.disconnect();
      this.resize.disconnect();
      this.root.removeEventListener("scroll", this.schedule);
      windows.delete(this.root);
    };
  }

  private schedule = () => {
    if (!this.frame)
      this.frame = requestAnimationFrame(() => {
        this.frame = 0;
        this.measure();
      });
  };

  private measure() {
    if (!this.area.clientHeight) return;
    const movement = this.root.scrollTop - this.top;
    this.top = this.root.scrollTop;
    if (movement) this.direction = movement > 0 ? "forward" : "backward";
    const top = this.root.getBoundingClientRect().top + this.root.clientTop;
    const bottom = top + this.area.clientHeight;
    for (const [target, intersects] of this.nearby) {
      const rect = target.getBoundingClientRect();
      const distance = Math.max(top - rect.bottom, rect.top - bottom, 0);
      const side = rect.top >= bottom ? "forward" : "backward";
      const lead = side === this.direction ? 320 : 144;
      const outside = distance >= 448;
      if (outside && !intersects) this.nearby.delete(target);
      this.targets.get(target)?.(
        outside ? "outside" : distance === 0 ? "visible" : distance <= lead ? "near" : "retained",
        distance,
      );
    }
  }
}

import { visibleTranscriptArea } from "./TranscriptVisibleArea.ts";

type Priority = "outside" | "retained" | "near" | "visible";
export type ImageActionState = "pending" | "busy" | "pinned" | null;

type ImageWork = {
  bytes: number;
  start(requested: boolean): Promise<boolean>;
  stop(): Promise<void>;
  decoded(): boolean;
  pinned(): boolean;
  blocked(value: boolean): void;
  action(value: ImageActionState): void;
};

type ImageDemand = {
  work: ImageWork;
  priority: Priority;
  distance: number;
  keepOversizedUntil: number;
  state: "idle" | "owned" | "releasing" | "failed";
  deferred: boolean;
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
  private requested: ImageDemand | undefined;

  watch(work: ImageWork) {
    const item: ImageDemand = {
      work,
      priority: "outside",
      distance: Infinity,
      keepOversizedUntil: 0,
      state: "idle",
      deferred: false,
      disposed: false,
    };
    this.items.add(item);
    return {
      update: (priority: Priority, distance: number) => {
        if (item.disposed) return;
        if (item.priority === "visible" && priority !== "visible" && work.bytes > byteLimit)
          item.keepOversizedUntil = work.decoded() ? performance.now() + oversizedGraceMs : 0;
        if (item.priority !== "visible" && priority === "visible") item.deferred = false;
        item.priority = priority;
        item.distance = distance;
        if (priority !== "visible") {
          if (this.requested === item && item.state !== "owned") {
            this.requested = undefined;
            work.action(null);
          }
          work.blocked(false);
        }
        this.schedule();
      },
      request: () => {
        if (item.disposed || item.priority !== "visible" || item.state === "owned") return;
        if (this.requested) {
          if (this.requested !== item) work.action("busy");
          return;
        }
        this.requested = item;
        work.action("pending");
        this.schedule();
      },
      fail: () => {
        if (item.state === "owned") this.release(item, "failed");
      },
      dispose: () => {
        if (this.requested === item) this.requested = undefined;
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
      if ((item.state === "idle" || item.state === "failed") && item.disposed)
        this.items.delete(item);
      else if (
        item.state === "owned" &&
        (item.disposed || (item.priority === "outside" && !item.work.pinned()))
      )
        this.release(item);
    }
    if ([...this.items].some((item) => item.state === "releasing")) return;
    const owned = [...this.items].filter((item) => item.state === "owned");
    let bytes = owned.reduce((sum, item) => sum + item.work.bytes, 0);
    if (this.requested && this.requested.state !== "owned" && this.starting < decodeLimit) {
      const item = this.requested;
      const victims = this.swapVictims(item, owned, bytes);
      if (victims?.length) {
        for (const victim of victims) {
          if (victim.priority === "visible") {
            // Do not automatically trade back while the displaced image remains in view.
            victim.deferred = true;
            victim.work.blocked(true);
          }
          this.release(victim);
        }
        return;
      }
      if (victims) {
        this.start(item);
        owned.push(item);
        bytes += item.work.bytes;
      } else {
        this.requested = undefined;
        item.work.action("pinned");
      }
    }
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
          ![...this.items].some(
            (item) => item.priority === "visible" && item.state === "idle" && !item.deferred,
          )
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
      .filter((item) => item.state === "idle" && !item.deferred && rank[item.priority] >= rank.near)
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
      this.start(item);
      owned.push(item);
      bytes += item.work.bytes;
      if (this.starting >= decodeLimit) return;
    }
  }

  private swapVictims(item: ImageDemand, owned: ImageDemand[], bytes: number) {
    const available = owned
      .filter((active) => !active.work.pinned())
      .sort((a, b) => rank[a.priority] - rank[b.priority] || b.distance - a.distance);
    const victims: ImageDemand[] = [];
    while (
      owned.length > victims.length &&
      (owned.length - victims.length + 1 > retainedLimit || bytes + item.work.bytes > byteLimit)
    ) {
      const victim = available.shift();
      if (!victim) return;
      victims.push(victim);
      bytes -= victim.work.bytes;
    }
    return victims;
  }

  private start(item: ImageDemand) {
    const requested = this.requested === item;
    item.state = "owned";
    item.deferred = false;
    item.work.blocked(false);
    this.starting++;
    const finished = (decoded: boolean) => {
      if (requested && this.requested === item) this.requested = undefined;
      this.starting--;
      if (!decoded && item.state === "owned") this.release(item, "failed");
      this.schedule();
    };
    void item.work.start(requested).then(finished, () => finished(false));
  }

  private release(item: ImageDemand, next: "idle" | "failed" = "idle") {
    item.keepOversizedUntil = 0;
    item.state = "releasing";
    const finished = () => {
      item.state = next;
      this.schedule();
    };
    void item.work.stop().then(finished, finished);
  }
}

export const imageQueue = new ImageQueue();

export type ImageFailure = "retryable" | "unavailable";
const managedImageTypes = ["image/png", "image/jpeg", "image/webp", "image/gif"];

export async function readTranscriptImage(address: URL, userImage: boolean, signal: AbortSignal) {
  const first = await read();
  if (first !== "retryable") return first;
  await waitBeforeRetry(signal);
  return read();

  async function read(): Promise<Blob | ImageFailure> {
    signal.throwIfAborted();
    const attempt = AbortSignal.any([signal, AbortSignal.timeout(8_000)]);
    let response: Response;
    try {
      // Keep the reason for a rejected response separate from a failed transport/body read.
      response = await fetch(address, {
        headers: {
          "X-Urd-Client": "browser",
          Accept: userImage ? "image/*, application/octet-stream" : managedImageTypes.join(", "),
        },
        cache: "no-store",
        credentials: "omit",
        redirect: "manual",
        signal: attempt,
      });
    } catch {
      signal.throwIfAborted();
      return "retryable";
    }
    const type = response.headers.get("content-type")?.split(";")[0]?.trim().toLowerCase();
    const supported = userImage
      ? type?.startsWith("image/") || type === "application/octet-stream"
      : type && managedImageTypes.includes(type);
    if (!response.ok || !supported) {
      await response.body?.cancel().catch(() => undefined);
      signal.throwIfAborted();
      const { status } = response;
      return status === 408 || status === 429 || status >= 500 ? "retryable" : "unavailable";
    }
    try {
      return await response.blob();
    } catch {
      signal.throwIfAborted();
      return "retryable";
    }
  }
}

function waitBeforeRetry(signal: AbortSignal) {
  signal.throwIfAborted();
  return new Promise<void>((resolve) => {
    const timer = setTimeout(finish, 150);
    signal.addEventListener("abort", finish, { once: true });
    function finish() {
      clearTimeout(timer);
      signal.removeEventListener("abort", finish);
      resolve();
    }
  });
}

export async function jpegSwapsAxes(blob: Blob): Promise<boolean> {
  if (blob.type.split(";")[0] !== "image/jpeg") return false;
  const jpeg = new DataView(await blob.arrayBuffer());
  if (jpeg.byteLength < 2 || jpeg.getUint16(0) !== 0xffd8) return false;
  for (let offset = 2; offset + 4 <= jpeg.byteLength;) {
    if (jpeg.getUint8(offset++) !== 0xff) break;
    const marker = jpeg.getUint8(offset);
    if (marker === 0xff) continue;
    if (marker === 0xda || marker === 0xd9) break;
    const size = jpeg.getUint16(++offset);
    const end = offset + size;
    if (size < 2 || end > jpeg.byteLength) break;
    if (
      marker === 0xe1 &&
      size >= 16 &&
      jpeg.getUint32(offset + 2) === 0x45786966 &&
      !jpeg.getUint16(offset + 6)
    ) {
      const orientation = exifOrientation(jpeg, offset + 8, end);
      if (orientation !== undefined) return orientation >= 5 && orientation <= 8;
    }
    offset = end;
  }
  return false;
}

function exifOrientation(jpeg: DataView, start: number, end: number) {
  const order = jpeg.getUint16(start);
  if (order !== 0x4949 && order !== 0x4d4d) return;
  const little = order === 0x4949;
  if (jpeg.getUint16(start + 2, little) !== 42) return;
  const offset = jpeg.getUint32(start + 4, little);
  const directory = start + offset;
  if (offset < 8 || directory + 2 > end) return;
  const entries = jpeg.getUint16(directory, little);
  for (let index = 0; index < entries; index++) {
    const entry = directory + 2 + 12 * index;
    if (entry + 12 > end) return;
    if (jpeg.getUint16(entry, little) !== 0x0112) continue;
    if (jpeg.getUint16(entry + 2, little) === 3 && jpeg.getUint32(entry + 4, little) === 1)
      return jpeg.getUint16(entry + 8, little);
    return;
  }
}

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

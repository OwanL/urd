import { Warmth, type WarmthPriority } from "./TranscriptWarmth.ts";

interface ResourceWork {
  start(): Promise<void>;
  stop(): Promise<void>;
  estimate?: number;
  pinned?(): boolean;
  blocked?(blocked: boolean): void;
}

type Resource = {
  readonly work: ResourceWork;
  estimate: number;
  priority: WarmthPriority;
  distance: number;
  state: "unused" | "owned" | "releasing";
  disposed: boolean;
};

interface ResourceLimits {
  readonly retained: number;
  readonly concurrent: number;
  readonly estimatedBytes: number;
  readonly visibleCeiling?: number;
}

// Shared across scrollports. Read visible resources first, then speculate within
// the soft budget. Keep slots charged until abort/release has drained.
export class TranscriptResourceBudget {
  private readonly limits: ResourceLimits;
  private readonly demand = new Set<Resource>();
  private owned = 0;
  private starting = 0;
  private releasing = 0;
  private estimatedBytes = 0;
  private scheduled = false;

  constructor(limits: ResourceLimits) {
    this.limits = limits;
  }

  watch(work: ResourceWork) {
    const resource: Resource = {
      work,
      estimate: work.estimate ?? 0,
      priority: Warmth.outside,
      distance: Infinity,
      state: "unused",
      disposed: false,
    };
    return {
      update: (priority: WarmthPriority, distance = Infinity) => {
        if (resource.disposed || (priority === resource.priority && distance === resource.distance))
          return;
        resource.priority = priority;
        resource.distance = distance;
        if (priority < Warmth.visible) work.blocked?.(false);
        this.queue(resource);
      },
      estimate: (bytes: number) => {
        if (resource.estimate === bytes) return;
        if (resource.state !== "unused") this.estimatedBytes += bytes - resource.estimate;
        resource.estimate = bytes;
        this.schedule();
      },
      dispose: () => {
        resource.disposed = true;
        resource.priority = Warmth.outside;
        if (resource.state === "owned") this.release(resource);
        else this.queue(resource);
      },
    };
  }

  private queue(resource: Resource) {
    if (resource.state !== "unused" || resource.priority >= Warmth.warm) this.demand.add(resource);
    else this.demand.delete(resource);
    this.schedule();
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
    for (const item of this.demand)
      if (item.state === "owned" && item.priority === Warmth.outside && !item.work.pinned?.())
        this.release(item);
    if (!this.releasing && !this.fits(0, 0)) {
      const victim = this.victim(Warmth.visible);
      if (victim) {
        this.release(victim);
        return;
      }
    }
    if (this.starting >= this.limits.concurrent) return;
    const candidates = [...this.demand]
      .filter((item) => item.state === "unused" && item.priority >= Warmth.warm)
      .sort((a, b) => b.priority - a.priority || a.distance - b.distance);
    for (const item of candidates) {
      const visible = item.priority >= Warmth.visible;
      if (!visible && item.estimate > this.limits.estimatedBytes) continue;
      if (!this.fits(1, item.estimate)) {
        if (this.releasing) return;
        const victim = this.victim(item.priority);
        if (victim) {
          this.release(victim);
          return;
        }
        if (!visible) continue;
        if (this.owned >= (this.limits.visibleCeiling ?? Infinity)) {
          item.work.blocked?.(true);
          continue;
        }
      }
      this.start(item);
      if (this.starting >= this.limits.concurrent) return;
    }
  }

  private fits(extra: number, bytes: number): boolean {
    return (
      this.owned + extra <= this.limits.retained &&
      this.estimatedBytes + bytes <= this.limits.estimatedBytes
    );
  }

  private victim(priority: WarmthPriority): Resource | undefined {
    return [...this.demand]
      .filter(
        (active) =>
          active.state === "owned" && active.priority < priority && !active.work.pinned?.(),
      )
      .sort((a, b) => a.priority - b.priority || b.distance - a.distance)[0];
  }

  private start(item: Resource) {
    this.owned++;
    this.estimatedBytes += item.estimate;
    this.starting++;
    item.state = "owned";
    item.work.blocked?.(false);
    const finished = () => {
      this.starting--;
      this.schedule();
    };
    void item.work.start().then(finished, finished);
  }

  private release(item: Resource) {
    item.state = "releasing";
    this.releasing++;
    const finished = () => {
      this.releasing--;
      item.state = "unused";
      this.owned--;
      this.estimatedBytes -= item.estimate;
      this.queue(item);
    };
    // Callers report release failures. The server still enforces its lease cap and
    // reclaims disconnected streams; do not leak a local slot across reconnects.
    void item.work.stop().then(finished, finished);
  }
}

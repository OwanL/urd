import {
  transcriptRetentionMargin,
  transcriptTargetGeometry,
  transcriptViewportGeometry,
  type TranscriptRegion,
  type TranscriptScrollDirection,
} from "./TranscriptGeometry.ts";
import { visibleTranscriptArea } from "./TranscriptVisibleArea.ts";

type Observer = (region: TranscriptRegion, distance: number) => void;
const viewports = new WeakMap<HTMLElement, TranscriptRegionObserver>();

export function observeImage(root: HTMLElement, target: HTMLElement, observer: Observer) {
  let viewport = viewports.get(root);
  if (!viewport) {
    viewport = new TranscriptRegionObserver(root);
    viewports.set(root, viewport);
  }
  return viewport.observe(target, observer);
}

// Measure rows in the retention envelope once per frame; intersection changes bound the set.
class TranscriptRegionObserver {
  private readonly root: HTMLElement;
  private readonly area: HTMLElement;
  private readonly targets = new Map<Element, Observer>();
  private readonly nearby = new Map<HTMLElement, boolean>();
  private readonly intersection: IntersectionObserver;
  private readonly resize: ResizeObserver;
  private top: number;
  private direction: TranscriptScrollDirection | null = null;
  private frame = 0;
  private disposed = false;

  constructor(root: HTMLElement) {
    this.root = root;
    this.area = visibleTranscriptArea(root);
    this.top = root.scrollTop;
    this.intersection = new IntersectionObserver(
      (entries) => {
        for (const { target, isIntersecting } of entries) {
          if (!(target instanceof HTMLElement) || !this.targets.has(target)) continue;
          // Measure once on departure too; an async intersection can precede a reversal.
          this.nearby.set(target, isIntersecting);
        }
        this.schedule();
      },
      { root, rootMargin: `${transcriptRetentionMargin}px 0px` },
    );
    this.resize = new ResizeObserver(this.schedule);
    this.resize.observe(this.area);
    root.addEventListener("scroll", this.schedule, { passive: true });
  }

  observe(target: HTMLElement, observer: Observer) {
    this.targets.set(target, observer);
    this.intersection.observe(target);
    this.resize.observe(target);
    let observing = true;
    return () => {
      if (!observing) return;
      observing = false;
      this.targets.delete(target);
      this.nearby.delete(target);
      this.intersection.unobserve(target);
      this.resize.unobserve(target);
      if (this.targets.size) return;
      this.disposed = true;
      cancelAnimationFrame(this.frame);
      this.intersection.disconnect();
      this.resize.disconnect();
      this.root.removeEventListener("scroll", this.schedule);
      if (viewports.get(this.root) === this) viewports.delete(this.root);
    };
  }

  private schedule = () => {
    if (this.disposed || this.frame) return;
    this.frame = requestAnimationFrame(() => {
      this.frame = 0;
      if (!this.disposed) this.measure();
    });
  };

  private measure() {
    // Keep the last geometry and direction while the scrollport is hidden.
    const viewportHeight = this.area.clientHeight;
    if (!viewportHeight) return;
    const movement = this.root.scrollTop - this.top;
    this.top = this.root.scrollTop;
    if (movement !== 0) this.direction = movement > 0 ? "forward" : "backward";
    if (!this.nearby.size) return;
    const viewport = transcriptViewportGeometry(this.root, viewportHeight);
    for (const [target, intersects] of this.nearby) {
      const { distance, region } = transcriptTargetGeometry(viewport, target, this.direction);
      if (region === "outside" && !intersects) this.nearby.delete(target);
      this.targets.get(target)?.(region, distance);
    }
  }
}

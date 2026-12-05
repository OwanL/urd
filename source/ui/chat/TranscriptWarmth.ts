import { visibleTranscriptArea } from "./transcript/TranscriptScrollGeometry.ts";

export const Warmth = {
  outside: -1,
  paused: 0,
  retained: 1,
  warm: 2,
  visible: 3,
  pinned: 4,
} as const;

export type WarmthPriority = (typeof Warmth)[keyof typeof Warmth];
export type ScrollDirection = "forward" | "backward";
type Observer = (
  priority: WarmthPriority,
  distance: number,
  direction: ScrollDirection | null,
  height: number,
) => void;

export function hasTranscriptPin(element: HTMLElement): boolean {
  if (element.contains(element.ownerDocument.activeElement)) return true;
  const selection = element.ownerDocument.getSelection();
  return Boolean(
    selection &&
    !selection.isCollapsed &&
    selection.rangeCount > 0 &&
    selection.getRangeAt(0).intersectsNode(element),
  );
}

const symmetricLead = 144;
const forwardLead = 320;
const retentionMargin = 448;
const viewports = new WeakMap<HTMLElement, TranscriptWarmth>();

export function observeTranscriptWarmth(
  root: HTMLElement,
  target: HTMLElement,
  observer: Observer,
) {
  let viewport = viewports.get(root);
  if (!viewport) {
    viewport = new TranscriptWarmth(root);
    viewports.set(root, viewport);
  }
  return viewport.observe(target, observer);
}

// A retained panel can regain layout before its transcript resumes at the saved offset.
export function refreshTranscriptWarmth(
  root: HTMLElement | null | undefined,
  target: HTMLElement | null,
) {
  if (root && target) viewports.get(root)?.remeasure(target);
}

// Keep pending user movement while excluding a Markdown anchor correction.
export function adjustTranscriptWarmthScroll(root: HTMLElement, adjustment: number) {
  viewports.get(root)?.adjustScroll(adjustment);
}

// One geometry pass per scrollport per frame. Only rows inside the retention envelope
// are measured during scrolling; IntersectionObserver tracks arrivals and departures.
class TranscriptWarmth {
  private readonly root: HTMLElement;
  private readonly area: HTMLElement;
  private readonly targets = new Map<Element, Observer>();
  private readonly nearby = new Map<HTMLElement, boolean>();
  private readonly intersection: IntersectionObserver;
  private readonly resize: ResizeObserver;
  private top: number;
  private direction: ScrollDirection | null = null;
  private frame = 0;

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
      { root, rootMargin: `${retentionMargin}px 0px` },
    );
    this.resize = new ResizeObserver(this.schedule);
    this.resize.observe(this.area);
    root.addEventListener("scroll", this.schedule, { passive: true });
  }

  observe(target: HTMLElement, observer: Observer) {
    this.targets.set(target, observer);
    this.intersection.observe(target);
    this.resize.observe(target);
    return () => {
      this.targets.delete(target);
      this.nearby.delete(target);
      this.intersection.unobserve(target);
      this.resize.unobserve(target);
      if (this.targets.size) return;
      cancelAnimationFrame(this.frame);
      this.intersection.disconnect();
      this.resize.disconnect();
      this.root.removeEventListener("scroll", this.schedule);
      viewports.delete(this.root);
    };
  }

  adjustScroll(adjustment: number) {
    this.top += adjustment;
  }

  remeasure(target: HTMLElement) {
    if (!this.targets.has(target)) return;
    if (!this.nearby.has(target)) this.nearby.set(target, false);
    this.schedule();
  }

  private schedule = () => {
    if (!this.frame)
      this.frame = requestAnimationFrame(() => {
        this.frame = 0;
        this.measure();
      });
  };

  private measure() {
    const { root, area, nearby } = this;
    // Display:none has no geometry and is not evidence of leaving the warm window.
    // Keep the last layout until the scrollport has a box again.
    if (!area.clientHeight) return;
    const movement = root.scrollTop - this.top;
    this.top = root.scrollTop;
    if (movement !== 0) this.direction = movement > 0 ? "forward" : "backward";
    if (!nearby.size) return;
    const port = root.getBoundingClientRect();
    const top = port.top + root.clientTop;
    const bottom = top + area.clientHeight;
    for (const [target, intersects] of nearby) {
      const rect = target.getBoundingClientRect();
      const distance = Math.max(top - rect.bottom, rect.top - bottom, 0);
      const side = rect.top >= bottom ? "forward" : "backward";
      const lead = this.direction === side ? forwardLead : symmetricLead;
      const outside = distance >= retentionMargin;
      if (outside && !intersects) nearby.delete(target);
      this.targets.get(target)?.(
        outside
          ? Warmth.outside
          : distance === 0
            ? Warmth.visible
            : distance <= lead
              ? Warmth.warm
              : Warmth.retained,
        distance,
        this.direction,
        rect.height,
      );
    }
  }
}

import type { TranscriptScrollDirection } from "./transcript/TranscriptGeometry.ts";
import { createTranscriptRegionObservers } from "./transcript/TranscriptRegionObserver.ts";

export const Warmth = {
  outside: -1,
  paused: 0,
  retained: 1,
  warm: 2,
  visible: 3,
  pinned: 4,
} as const;

export type WarmthPriority = (typeof Warmth)[keyof typeof Warmth];
export type ScrollDirection = TranscriptScrollDirection;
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

const viewports = createTranscriptRegionObservers();

export function observeTranscriptWarmth(
  root: HTMLElement,
  target: HTMLElement,
  observer: Observer,
) {
  return viewports.observe(root, target, (region, distance, direction, height) =>
    observer(region === "near" ? Warmth.warm : Warmth[region], distance, direction, height),
  );
}

// A retained panel can regain layout before its transcript resumes at the saved offset.
export const refreshTranscriptWarmth = viewports.remeasure;

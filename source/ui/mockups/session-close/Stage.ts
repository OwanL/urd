/** DOM plumbing shared by every study: ghosts of departing UI, tab gap motion and the highlight glide. */
import { easing, settled } from "./motion.ts";

export type Timing = { delay: number; duration: number; easing: string };

export const transcriptArea = () =>
  document.querySelector<HTMLElement>(".chat-view .transcript-area");

export const tabElement = (id: string) =>
  document.querySelector<HTMLElement>(`.chat-tabs .chat-tab[data-tab-id="${CSS.escape(id)}"]`);

export function place(element: HTMLElement, rect: DOMRect, origin = { left: 0, top: 0 }): void {
  Object.assign(element.style, {
    left: `${rect.left - origin.left}px`,
    top: `${rect.top - origin.top}px`,
    width: `${rect.width}px`,
    height: `${rect.height}px`,
  });
}

/** An inert, absolutely positioned copy of `source` over its current position within `host`. */
function copy(source: Element, host: HTMLElement): HTMLElement {
  const element = source.cloneNode(true) as HTMLElement;
  for (const node of [element, ...element.querySelectorAll("[id]")]) node.removeAttribute("id");
  element.classList.add("motion-ghost");
  element.inert = true;
  place(element, source.getBoundingClientRect(), host.getBoundingClientRect());
  return element;
}

/**
 * Everything one transition draws outside the app's own DOM. The overlay is deliberately not a
 * stacking context, so the highlight pill can blend with the real tab strip beneath it.
 */
export class MotionStage {
  readonly layer = document.createElement("div");
  private readonly borrowed: HTMLElement[] = [];

  constructor() {
    this.layer.className = "motion-layer";
    this.layer.setAttribute("aria-hidden", "true");
    document.body.append(this.layer);
  }

  /**
   * A ghost of a departing tab, painted beneath the real strip so neighbours slide over it rather
   * than through it. It sits outside the tab list so the app's tab queries never find it.
   */
  ghostTab(tab: HTMLElement): HTMLElement {
    const element = copy(tab, this.layer);
    element.classList.add("is-beneath");
    tab.closest(".chat-tab-bar")!.prepend(element);
    this.borrowed.push(element);
    return element;
  }

  /** A copy of the visible transcript, keeping its scroll position. */
  ghostTranscript(): HTMLElement | null {
    const area = transcriptArea();
    if (!area) return null;
    const element = copy(area, this.layer);
    element.classList.add("is-transcript");
    this.layer.append(element);
    const scroller = area.querySelector(".transcript");
    const copied = element.querySelector(".transcript");
    if (scroller && copied) copied.scrollTop = scroller.scrollTop;
    return element;
  }

  /**
   * Moves the active highlight from `from` to the newly active tab. A lightening blend lets the
   * pill pass over other tabs without hiding their titles.
   */
  glideHighlight(from: DOMRect, delay = 0): void {
    const active = document.querySelector<HTMLElement>(".chat-tabs .chat-tab.is-active");
    if (!active) return;
    const to = active.getBoundingClientRect();
    const timing = { delay, duration: 340, easing: easing.settle };
    const pill = document.createElement("div");
    pill.className = "highlight-pill";
    place(pill, to);
    this.layer.append(pill);
    pill.animate(
      [
        {
          transform: `translateX(${from.left - to.left}px) scaleX(${from.width / to.width})`,
        },
        { offset: 0.85, transform: "none", opacity: 1 },
        { transform: "none", opacity: 0 },
      ],
      { ...timing, fill: "both" },
    );
    // Hold the real highlight back until the pill arrives.
    const unlit = { background: "#151515", borderColor: "transparent" };
    active.animate([unlit, { ...unlit, offset: 0.8 }, {}], {
      ...timing,
      easing: "linear",
      fill: "backwards",
    });
  }

  /** Removes everything once the animations it holds have finished. */
  retire(): void {
    // Wait a frame so animations started in the same task are included.
    const elements = [this.layer, ...this.borrowed];
    requestAnimationFrame(() => {
      void Promise.all(elements.map(settled)).then(() => {
        for (const element of elements) element.remove();
      });
    });
  }
}

/**
 * Jumps every scripted animation to its end, so a new transition starts from a settled layout.
 * CSS animations belong to the app and are left alone; some of them never end.
 */
export function finishMotion(): void {
  for (const animation of document.getAnimations())
    if (!(animation instanceof CSSAnimation) && !(animation instanceof CSSTransition))
      animation.finish();
}

export function measureTabs(): Map<string, DOMRect> {
  return new Map(
    [...document.querySelectorAll<HTMLElement>(".chat-tabs .chat-tab")].map((tab) => [
      tab.dataset.tabId!,
      tab.getBoundingClientRect(),
    ]),
  );
}

/** Slides tabs from their recorded positions into the layout that replaced them. */
export function closeGap(before: Map<string, DOMRect>, timing: Timing): void {
  for (const tab of document.querySelectorAll<HTMLElement>(".chat-tabs .chat-tab")) {
    const from = before.get(tab.dataset.tabId!);
    const shift = from && from.left - tab.getBoundingClientRect().left;
    if (!shift) continue;
    tab.animate([{ transform: `translateX(${shift}px)` }, { transform: "none" }], {
      ...timing,
      fill: "backwards",
    });
  }
}

import type { RefObject } from "preact";
import { useLayoutEffect, useRef, useState } from "preact/hooks";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import { readVisibleTab } from "./TabVisibility.ts";

// A narrow desktop window also needs phone proportions. On touch phones allow
// rotation and keyboard resizes without replacing the tab bar under the user.
const compactTabs = `
  (max-width: 600px) and (max-aspect-ratio: 2/3),
  (pointer: coarse) and (hover: none) and (max-width: 960px)
    and ((max-width: 600px) or (min-aspect-ratio: 16/9))
`;

const selectedTab = ".chat-tab.is-active[data-tab-id]";
const travel = { duration: 180, easing: "cubic-bezier(0.2, 0.7, 0.3, 1)" };
const entrance = { opacity: [0.4, 1], scale: ["0.96 0.89", "1"] };
// Allow for browsers that wait 300 ms for a second tap before sending click.
const tapClickTimeout = 350;

function captureSelection(workspace: HTMLElement | null) {
  const tab = workspace?.querySelector<HTMLElement>(selectedTab);
  return { id: tab?.dataset.tabId, visible: readVisibleTab(tab) };
}

function moveIntoStrip(tab: HTMLElement, from: DOMRect) {
  const to = tab.getBoundingClientRect();
  // A joined working tab sizes its own slot. Ordinary tabs reserve their
  // destination with opposite margins so their neighbours stay in place.
  const attached = tab.parentElement?.classList.contains("working-tab-slot");
  function frame(bounds: DOMRect) {
    const width = `${bounds.width}px`;
    if (attached) return { inlineSize: width, maxInlineSize: width };
    return {
      flexBasis: width,
      marginInlineStart: `${bounds.left - to.left}px`,
      marginInlineEnd: `${to.right - bounds.right}px`,
      zIndex: 1,
    };
  }
  return tab.animate([frame(from), frame(to)], travel);
}

function animateSwitch(
  bar: HTMLElement,
  compact: boolean,
  from: ReturnType<typeof captureSelection>,
) {
  const tab = bar.querySelector<HTMLElement>(selectedTab);
  const origin = tab && tab.dataset.tabId === from.id ? from.visible : null;
  const animations: Animation[] = [];
  if (compact) {
    const switcher = bar.querySelector<HTMLElement>(".chat-switcher");
    if (!switcher) return;
    let overlap = 0;
    if (tab && origin) {
      // Give a wide tab time to make room for the chevron. Negative margins
      // keep a partially scrolled title at its original edges as it slides in.
      const { left, right } = tab.parentElement!.getBoundingClientRect();
      const { bounds, clip } = origin;
      overlap = Math.max(0, (clip ?? bounds).right - right);
      const margins = {
        marginInlineStart: [`${bounds.left - left}px`, "0px"],
        marginInlineEnd: [`${right + overlap - bounds.right}px`, "0px"],
      };
      animations.push(tab.animate(margins, travel));
    }
    const reveal =
      overlap > 0
        ? {
            ...entrance,
            marginInlineStart: [`calc(var(--strip-gap) - ${overlap}px)`, "var(--strip-gap)"],
            clipPath: [`inset(0 0 0 ${overlap}px)`, "inset(0)"],
          }
        : entrance;
    animations.push(switcher.animate(reveal, travel));
  } else {
    // Measure the destination after revealing the selection in a scrolling strip.
    tab?.scrollIntoView({ block: "nearest", inline: "nearest" });
    const entering = bar.querySelectorAll(".chat-tabs .chat-tab:not(.is-active)");
    for (const node of [...entering].filter(readVisibleTab))
      animations.push(node.animate(entrance, travel));
    if (tab && origin) animations.push(moveIntoStrip(tab, origin.bounds));
  }

  if (animations.length) return handleSwitchInput(bar, animations, compact);
}

function handleSwitchInput(bar: HTMLElement, animations: Animation[], compact: boolean) {
  const input = new AbortController();
  const capture = { signal: input.signal, capture: true };
  const cancel = () => animations.forEach((animation) => animation.cancel());
  let fallback: number | undefined;
  let heldPointer: number | undefined;
  function release(event: PointerEvent) {
    if (heldPointer !== event.pointerId) return;
    heldPointer = undefined;
    // A touch tap hit-tests again after pointerup. Settle on the actual click,
    // with a fallback for gestures that don't produce one.
    if (event.type === "pointercancel") cancel();
    else fallback = window.setTimeout(cancel, event.pointerType === "mouse" ? 0 : tapClickTimeout);
  }
  function press(event: PointerEvent) {
    if (!event.isPrimary || heldPointer !== undefined) return;
    const button =
      event.target instanceof Element ? event.target.closest(".chat-tabs [role=tab]") : null;
    if (button && !compact && event.button === 0 && event.pointerType !== "touch") {
      // A reorder needs the settled slots, not the overlapping animation.
      // Keep the original tab as the target if this turns out to be a click.
      button.setPointerCapture(event.pointerId);
      return cancel();
    }
    // Freeze buttons without capturing the pointer: dragging off Close must
    // still cancel the click.
    heldPointer = event.pointerId;
    window.clearTimeout(fallback);
    for (const animation of animations) animation.playbackRate = 0;
    window.addEventListener("pointerup", release, capture);
    window.addEventListener("pointercancel", release, capture);
    window.addEventListener("blur", cancel, { signal: input.signal });
  }
  bar.addEventListener("pointerdown", press, capture);
  bar.addEventListener("click", cancel, capture);
  bar.addEventListener("keydown", cancel, capture);
  const observer = new MutationObserver(() => {
    if (prefersReducedMotion()) cancel();
  });
  observer.observe(document.documentElement, { attributeFilter: ["data-reduced-motion"] });
  void Promise.allSettled(animations.map((animation) => animation.finished)).then(() => {
    observer.disconnect();
    input.abort();
    window.clearTimeout(fallback);
  });
  return cancel;
}

export function useCompactTabs(workspace: RefObject<HTMLElement | null>) {
  const [query] = useState(() => window.matchMedia(compactTabs));
  const [compact, setCompact] = useState(query.matches);
  const previous = useRef<ReturnType<typeof captureSelection> | null>(null);
  useLayoutEffect(() => {
    const update = () => {
      // Read the live position before Preact replaces the keyed tab bar, including
      // unfinished travel when a resize reverses direction.
      previous.current = prefersReducedMotion() ? null : captureSelection(workspace.current);
      setCompact(query.matches);
    };
    query.addEventListener("change", update);
    setCompact(query.matches);
    return () => query.removeEventListener("change", update);
  }, [query, workspace]);
  useLayoutEffect(() => {
    const from = previous.current;
    previous.current = null;
    if (!from || prefersReducedMotion()) return;
    const bar = workspace.current?.querySelector<HTMLElement>(".chat-tab-bar");
    if (bar) return animateSwitch(bar, compact, from);
  }, [compact, workspace]);
  return compact;
}

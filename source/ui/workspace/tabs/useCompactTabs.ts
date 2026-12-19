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

function captureSelection(workspace: HTMLElement | null) {
  const tab = workspace?.querySelector<HTMLElement>(selectedTab);
  return { id: tab?.dataset.tabId, bounds: readVisibleTab(tab)?.bounds };
}

function moveSelection(tab: HTMLElement, from: DOMRect, compact: boolean) {
  const to = tab.getBoundingClientRect();
  if (compact && !tab.classList.contains("is-pinned")) {
    // Let the tab keep filling the strip as the window shrinks. Start inside
    // the new chevron even when the old tab was against the scroll edge.
    const space = Math.max(0, to.width - from.width);
    const start = Math.min(space, Math.max(0, from.left - to.left));
    return tab.animate(
      { marginInlineStart: [`${start}px`, "0px"], marginInlineEnd: [`${space - start}px`, "0px"] },
      travel,
    );
  }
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
  // Measure the destination after revealing the selection in a scrolling strip.
  if (!compact) tab?.scrollIntoView({ block: "nearest", inline: "nearest" });
  const entering = compact ? ".chat-switcher" : ".chat-tabs .chat-tab:not(.is-active)";
  const visible = [...bar.querySelectorAll(entering)].filter(readVisibleTab);
  const animations = visible.map((node) =>
    node.animate({ opacity: [0.4, 1], scale: ["0.96 0.89", "1"] }, travel),
  );
  if (tab && from.bounds && from.id === tab.dataset.tabId)
    animations.push(moveSelection(tab, from.bounds, compact));

  // Settle before a drag measures its targets or keyboard navigation moves focus.
  const cancel = () => animations.forEach((animation) => animation.cancel());
  bar.addEventListener("pointerdown", cancel, true);
  bar.addEventListener("keydown", cancel, true);
  const observer = new MutationObserver(() => {
    if (prefersReducedMotion()) cancel();
  });
  observer.observe(document.documentElement, { attributeFilter: ["data-reduced-motion"] });
  void Promise.allSettled(animations.map((animation) => animation.finished)).then(() => {
    observer.disconnect();
    bar.removeEventListener("pointerdown", cancel, true);
    bar.removeEventListener("keydown", cancel, true);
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

import type { RefObject } from "preact";
import { useLayoutEffect } from "preact/hooks";
import { visibleTranscriptArea } from "../TranscriptVisibleArea.ts";
import type { ActiveTarget } from "./ToolRowInteractionTypes.ts";

export function isToolAnchorVisible(anchor: HTMLElement, root: HTMLElement | null) {
  if (!anchor.isConnected || anchor.closest("[inert]") || (root && !root.contains(anchor)))
    return false;
  if (!anchor.checkVisibility({ visibilityProperty: true })) return false;
  const bounds = root ? visibleTranscriptArea(root).getBoundingClientRect() : null;
  const rect = anchor.getBoundingClientRect();
  return (
    rect.width > 0 &&
    rect.height > 0 &&
    rect.bottom > Math.max(0, bounds?.top ?? 0) &&
    rect.top < Math.min(window.innerHeight, bounds?.bottom ?? window.innerHeight) &&
    rect.right > Math.max(0, bounds?.left ?? 0) &&
    rect.left < Math.min(window.innerWidth, bounds?.right ?? window.innerWidth)
  );
}

export function useToolAnchorVisibility(
  active: ActiveTarget | null,
  activeRef: RefObject<ActiveTarget | null>,
  root: HTMLElement | null,
  dismiss: (returnFocus: boolean) => void,
) {
  const activeId = active?.id;
  const anchor = active?.anchor;
  useLayoutEffect(() => {
    if (!anchor || activeId === undefined) return;
    if (!isToolAnchorVisible(anchor, root)) {
      dismiss(false);
      return;
    }
    // Source registration reconciles a detached anchor after the surface commit.
    function stillWatching() {
      const current = activeRef.current;
      return (
        current !== null &&
        current.id === activeId &&
        current.anchor === anchor &&
        anchor?.isConnected
      );
    }
    function outsideRoot() {
      if (anchor && stillWatching() && !isToolAnchorVisible(anchor, root)) dismiss(false);
    }
    const observer =
      typeof IntersectionObserver === "undefined"
        ? null
        : new IntersectionObserver(
            ([entry]) => {
              if (entry && !entry.isIntersecting && stillWatching()) dismiss(false);
            },
            { root },
          );
    observer?.observe(anchor);
    window.addEventListener("scroll", outsideRoot, true);
    window.addEventListener("resize", outsideRoot);
    return () => {
      observer?.disconnect();
      window.removeEventListener("scroll", outsideRoot, true);
      window.removeEventListener("resize", outsideRoot);
    };
  }, [activeId, activeRef, anchor, dismiss, root]);
}

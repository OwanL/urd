import type { RefObject } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import { prefersReducedMotion } from "../preferences/MotionPreference.ts";

const enterClass = "transcript-tab-enter";

// The staged viewport is already measured when the workspace makes it visible.
export function useTranscriptFade(
  stack: RefObject<HTMLDivElement | null>,
  visibleRoot: string | null,
  requested: string | null,
) {
  const previous = useRef<string | null>(null);
  useLayoutEffect(() => {
    const outgoing = previous.current;
    previous.current = visibleRoot;
    if (
      !outgoing ||
      !visibleRoot ||
      outgoing === visibleRoot ||
      visibleRoot !== requested ||
      prefersReducedMotion()
    )
      return;

    const viewport = stack.current?.querySelector<HTMLElement>(
      "#chat-view[data-chat-session] .transcript-viewport",
    );
    if (!viewport) return;

    const stop = () => {
      viewport.classList.remove(enterClass);
      viewport.removeEventListener("animationend", onAnimationDone);
      viewport.removeEventListener("animationcancel", onAnimationDone);
    };
    const onAnimationDone = (event: AnimationEvent) => {
      if (event.target === viewport && event.animationName === "transcript-tab-fade") stop();
    };

    viewport.addEventListener("animationend", onAnimationDone);
    viewport.addEventListener("animationcancel", onAnimationDone);
    viewport.classList.add(enterClass);
    return stop;
  }, [requested, stack, visibleRoot]);
}

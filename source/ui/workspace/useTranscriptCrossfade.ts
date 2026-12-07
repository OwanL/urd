import type { RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef } from "preact/hooks";
import { prefersReducedMotion } from "../preferences/MotionPreference.ts";

type TranscriptStack = HTMLDivElement & {
  startViewTransition?(update: ViewTransitionUpdateCallback): ViewTransition;
};

type Crossfade = {
  session: string;
  stack: TranscriptStack;
  source: HTMLElement;
  transition: ViewTransition;
  revealed?: () => void;
};

const sourceClass = "transcript-crossfade-source";
const clipProperty = "--transcript-crossfade-clip";

function visibleTranscript(stack: HTMLElement) {
  return stack.querySelector<HTMLElement>("#chat-view[data-chat-session] .transcript-viewport");
}

// The browser snapshots only the old viewport. The new transcript stays live under it.
export function useTranscriptCrossfade(
  stackRef: RefObject<HTMLDivElement | null>,
  visible: string | null,
) {
  const running = useRef<Crossfade | null>(null);
  const clear = useCallback((fade: Crossfade) => {
    if (running.current !== fade) return;
    running.current = null;
    fade.revealed?.();
    fade.source.classList.remove(sourceClass);
    fade.stack.style.removeProperty(clipProperty);
  }, []);
  const cancel = useCallback(
    (except?: string | null) => {
      const fade = running.current;
      if (!fade || fade.session === except) return;
      clear(fade);
      fade.transition.skipTransition();
    },
    [clear],
  );
  useLayoutEffect(() => {
    const resize = () => cancel();
    window.addEventListener("resize", resize);
    return () => {
      window.removeEventListener("resize", resize);
      cancel();
    };
  }, [cancel]);
  useLayoutEffect(() => {
    const fade = running.current;
    if (fade?.session === visible) fade.revealed?.();
  }, [visible]);

  const play = useCallback(
    (session: string, commit: () => boolean) => {
      if (running.current?.session === session) return;
      cancel();
      const stack: TranscriptStack | null = stackRef.current;
      const source = stack && visibleTranscript(stack);
      if (!stack?.startViewTransition || !source || prefersReducedMotion()) {
        commit();
        return;
      }

      source.classList.add(sourceClass);
      const transition = stack.startViewTransition(async () => {
        const before = running.current === fade ? source.getBoundingClientRect() : null;
        const revealed =
          before &&
          new Promise<void>((resolve) => {
            fade.revealed = resolve;
          });
        if (before) source.classList.remove(sourceClass);
        // Even a skipped transition invokes this callback. Only the handoff can
        // decide whether the measured destination is still wanted.
        if (!stack.isConnected || !commit()) {
          transition.skipTransition();
          return;
        }
        if (!before || !revealed) return;
        // Wait for the new active pane's layout effect before sizing the snapshot clip.
        await revealed;
        if (running.current !== fade) return;
        const after = visibleTranscript(stack)?.getBoundingClientRect();
        if (!after || prefersReducedMotion()) {
          transition.skipTransition();
          return;
        }
        // Drafts and question trays can leave the new viewport a different size.
        // Restrict the old pixels to the new viewport, never the new composer.
        const clip = [
          after.top - before.top,
          before.right - after.right,
          before.bottom - after.bottom,
          after.left - before.left,
        ].map((inset) => `${Math.max(0, inset)}px`);
        stack.style.setProperty(clipProperty, clip.join(" "));
      });
      const fade: Crossfade = { session, stack, source, transition };
      running.current = fade;
      void transition.ready.catch(() => {});
      const finish = () => clear(fade);
      void transition.finished.then(finish, finish);
    },
    [cancel, clear, stackRef],
  );
  return { play, cancel };
}

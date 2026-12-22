import { useLayoutEffect, useRef } from "preact/hooks";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import type { TranscriptWindow } from "../../sessions/transcript/TranscriptProtocol.ts";
import type { TranscriptItem } from "./TranscriptLayout.ts";
import type { ViewportActivity } from "./ViewportActivity.ts";

interface LiveSurface {
  readonly viewport: ViewportActivity;
  readonly segment: {
    readonly window: TranscriptWindow;
    readonly items: readonly TranscriptItem[];
  };
}

// Only soften newly appended rows. The real text, heights and hit targets are
// immediately final, including when several drafts become calls in the same frame.
export function useLiveTranscriptMotion(
  surface: LiveSurface | null,
  applied: TranscriptWindow | null | undefined,
  epoch: string | undefined,
) {
  const last = useRef<{ epoch: string; revision: number; order: number } | null>(null);
  useLayoutEffect(() => {
    if (!surface || !epoch) {
      last.current = null;
      return;
    }
    const { window, items } = surface.segment;
    if (window !== applied) return;
    const revision = window.state.historyRevision;
    const order = window.rows.at(-1)?.entryOrder ?? -1;
    const previous = last.current;
    last.current = { epoch, revision, order };
    if (
      previous?.epoch !== epoch ||
      previous.revision !== revision ||
      previous.order >= order ||
      prefersReducedMotion()
    )
      return;

    const rows = surface.viewport.node?.querySelectorAll<HTMLElement>("[data-transcript-index]");
    if (!rows) return;
    for (const row of rows) {
      const item = items[Number(row.dataset.transcriptIndex)];
      if (item && item.row.entryOrder > previous.order)
        row.animate({ opacity: [0.72, 1] }, { duration: 120, easing: "ease-out" });
    }
  }, [surface, applied, epoch]);
}

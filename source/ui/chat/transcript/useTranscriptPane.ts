import { useCallback, useLayoutEffect, useRef } from "preact/hooks";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";
import type {
  TranscriptPosition,
  TranscriptTarget,
  TranscriptWindow,
} from "../../sessions/transcript/TranscriptProtocol.ts";
import type {
  TranscriptSync,
  TranscriptUnderfill,
} from "../../sessions/transcript/TranscriptSync.ts";
import { useTranscript } from "../../sessions/transcript/useTranscript.ts";

// A pane reveals only after it has measured the board it will display.
export function useTranscriptPane(
  sync: TranscriptSync,
  session: string,
  staging: boolean,
  reveal: ((session: string) => void) | undefined,
) {
  const view = useTranscript(sync, session);
  const incoming = view.staging ?? view.ready;
  const appliedWindow = view.current ? view.ready?.window : null;
  const measured = useRef(new WeakSet<TranscriptWindow>());
  useLayoutEffect(() => {
    if (
      staging &&
      appliedWindow &&
      measured.current.has(appliedWindow) &&
      sync.canApply(session, appliedWindow)
    )
      reveal?.(session);
  }, [staging, appliedWindow, sync, session, reveal]);

  return {
    view,
    incoming,
    appliedWindow,
    placement: view.staging?.placement,
    failedSeek: Boolean(view.error),
    onApplied: useCallback(
      (window: TranscriptWindow) => {
        measured.current.add(window);
        sync.apply(session, window);
        // A measured retained board can reveal before confirming its watch.
        if (
          staging &&
          sync.read(session).ready?.window === window &&
          sync.canApply(session, window)
        )
          reveal?.(session);
      },
      [sync, session, staging, reveal],
    ),
    validateViewport: useCallback(
      (window: TranscriptWindow) => sync.canApply(session, window),
      [sync, session],
    ),
    onIncomplete: useCallback(
      (window: TranscriptWindow, underfill?: TranscriptUnderfill) =>
        sync.failLayout(session, window, underfill),
      [sync, session],
    ),
    onSeek: useCallback((target: TranscriptTarget) => sync.seek(session, target), [sync, session]),
    onToggleFold: useCallback(
      (entry: TranscriptEntryRef, offset: number, reading?: TranscriptPosition) =>
        sync.toggleFold(session, entry, offset, reading),
      [sync, session],
    ),
    onPositionChange: useCallback(
      (position: TranscriptPosition) => sync.setPosition(session, position),
      [sync, session],
    ),
  };
}

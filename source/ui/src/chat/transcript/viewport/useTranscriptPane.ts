import { useCallback, useLayoutEffect, useRef } from "preact/hooks";
import type { TranscriptEntryRef } from "../../../sessions/transcript/Messages.ts";
import type {
  TranscriptAnchor,
  TranscriptPosition,
  TranscriptTarget,
  TranscriptWindow,
} from "../../../sessions/transcript/TranscriptProtocol.ts";
import type { TranscriptSync } from "../../../sessions/transcript/TranscriptSync.ts";
import type {
  AdjacentCoverage,
  TranscriptUnderfill,
} from "../../../sessions/transcript/TranscriptCoverage.ts";
import { useTranscript } from "../../../sessions/transcript/useTranscript.ts";

// Only staged panes need a reveal signal. A selected tab is already visible.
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
  const revealMeasured = useCallback(
    (window: TranscriptWindow) => {
      if (!staging || !measured.current.has(window)) return;
      // A cached window can be measured early, but its tail may have moved while away.
      const latest = sync.read(session);
      if (latest.current && latest.ready?.window === window && sync.canApply(session, window))
        reveal?.(session);
    },
    [sync, session, staging, reveal],
  );
  // Confirming a retained window can make it eligible without another measurement.
  useLayoutEffect(() => {
    if (appliedWindow) revealMeasured(appliedWindow);
  }, [appliedWindow, revealMeasured]);

  return {
    view,
    incoming,
    appliedWindow,
    streamingEpoch: view.current ? view.ready?.cursor.epoch : undefined,
    placement: view.staging?.placement,
    loadingAdjacent: view.loadingAdjacent,
    extendedReadAhead: sync.extendedReadAhead,
    historyUnavailable: !!(view.error || view.projection),
    requestedWork: view.error ? undefined : view.openWork,
    onApplied: useCallback(
      (window: TranscriptWindow) => {
        measured.current.add(window);
        sync.apply(session, window);
        revealMeasured(window);
      },
      [sync, session, revealMeasured],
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
    onLoadAdjacent: useCallback(
      (window: TranscriptWindow, anchor: TranscriptAnchor, coverage: AdjacentCoverage) =>
        sync.loadAdjacent(session, window, anchor, coverage),
      [sync, session],
    ),
    onToggleFold: useCallback(
      (entry: TranscriptEntryRef, offset: number, reading?: TranscriptPosition) =>
        sync.toggleFold(session, entry, offset, reading),
      [sync, session],
    ),
    readPosition: useCallback(() => sync.readingPosition(session), [sync, session]),
    onPositionChange: useCallback(
      (position: TranscriptPosition) => sync.recordPosition(session, position),
      [sync, session],
    ),
  };
}

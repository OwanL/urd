import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type {
  TranscriptEntryRef,
  TranscriptPositionWindow,
} from "../../../sessions/transcript/Messages.ts";
import type { TranscriptNavigationStore } from "../navigation/useTranscriptNavigation.ts";
import { windowCoversFraction } from "../viewport/TranscriptRows.ts";
import { layoutProfile } from "../viewport/TranscriptScrollLayout.ts";
import {
  TranscriptPositionReader,
  type TranscriptPositionTarget,
} from "./TranscriptPositionReader.ts";

const seekIntervalMs = 75;

interface PositionWindowOptions {
  client: SessionClient;
  sessionId: string;
  historyRevision: number | null;
  notice: string | null;
  transcriptRemoval: { readonly boot: string; readonly version: number } | null;
  visible: boolean;
  documentInactive: boolean;
  root: HTMLDivElement | null;
  hasWindow: boolean;
  store: TranscriptNavigationStore;
  getReadFraction: (fallbackWithoutScrollport?: number) => number | null;
  getRefreshAnchor: () => TranscriptEntryRef | null;
  setWindow: (
    next: TranscriptPositionWindow,
    seekFraction: number,
    initial: boolean,
    finishRead: (accepted: boolean) => void,
    notice: string | null,
    transcriptRemoval: { readonly boot: string; readonly version: number } | null,
  ) => void;
  onSuspended: () => void;
  onReadFailed?: (revision: number) => void;
}

// Owns reads and their lifecycle; the viewport applies each accepted window to its model.
export function usePositionWindow({
  client,
  sessionId,
  historyRevision,
  notice,
  transcriptRemoval,
  visible,
  documentInactive,
  root,
  hasWindow,
  store,
  getReadFraction,
  getRefreshAnchor,
  setWindow,
  onSuspended,
  onReadFailed,
}: PositionWindowOptions) {
  const positionReader = useMemo(
    () => new TranscriptPositionReader(client, sessionId),
    [client, sessionId],
  );
  const [readEpoch, setReadEpoch] = useState(0);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const loadWindowRef = useRef<
    (fraction: number, anchor?: TranscriptEntryRef | null) => Promise<void>
  >(async () => {});
  const suspended = useRef(false);
  const initialized = useRef(false);
  const seekTimer = useRef<number | null>(null);
  const desiredFraction = useRef(1);
  const seekGeneration = useRef(0);
  const activeRead = useRef<Promise<TranscriptPositionWindow | null> | null>(null);
  const pendingSeek = useRef(false);
  const lastSeekStarted = useRef(Number.NEGATIVE_INFINITY);
  const latest = useRef({ historyRevision, visible, notice, transcriptRemoval });
  latest.current = { historyRevision, visible, notice, transcriptRemoval };

  const clearSeekTimer = useCallback(() => {
    if (seekTimer.current === null) return;
    window.clearTimeout(seekTimer.current);
    seekTimer.current = null;
  }, []);
  const scheduleSeek = useCallback(() => {
    if (seekTimer.current !== null) return;
    const start = () => {
      seekTimer.current = null;
      if (activeRead.current) {
        pendingSeek.current = true;
        return;
      }
      lastSeekStarted.current = performance.now();
      void loadWindowRef.current(desiredFraction.current);
    };
    const delay = Math.max(0, seekIntervalMs - (performance.now() - lastSeekStarted.current));
    if (delay === 0) start();
    else seekTimer.current = window.setTimeout(start, delay);
  }, []);
  const cancelRead = useCallback(() => {
    pendingSeek.current = false;
    activeRead.current = null;
    positionReader.cancel();
  }, [positionReader]);
  const isSuspended = useCallback(() => suspended.current, []);
  const isInitialized = useCallback(() => initialized.current, []);

  const suspend = useCallback(() => {
    if (suspended.current) return;
    suspended.current = true;
    cancelRead();
    clearSeekTimer();
    setLoading(false);
    onSuspended();
  }, [cancelRead, clearSeekTimer, onSuspended]);
  const resume = useCallback(() => {
    if (!suspended.current) return;
    suspended.current = false;
    if (!latest.current.visible || latest.current.historyRevision === null) return;
    const fraction = getReadFraction(0);
    if (fraction === null) {
      setReadEpoch((epoch) => epoch + 1);
      return;
    }
    void loadWindowRef.current(fraction, getRefreshAnchor());
  }, [getReadFraction, getRefreshAnchor]);

  const canPublish = useCallback(
    (read: Promise<TranscriptPositionWindow | null>, revision: number) =>
      positionReader.isCurrent(read) &&
      !suspended.current &&
      latest.current.visible &&
      latest.current.historyRevision === revision,
    [positionReader],
  );
  const finishRead = useCallback((accepted: boolean) => {
    setLoading(false);
    if (accepted) setError(null);
  }, []);
  const failRead = useCallback((cause: unknown) => {
    setError(cause instanceof Error ? cause.message : "Transcript position read failed.");
    setLoading(false);
  }, []);

  const readWindow = useCallback(
    async (target: TranscriptPositionTarget, fraction: number) => {
      const { historyRevision: revision, visible, notice, transcriptRemoval } = latest.current;
      if (suspended.current || !visible || revision === null) return;

      clearSeekTimer();
      setLoading(true);
      pendingSeek.current = false;
      const generation = seekGeneration.current;
      const read = positionReader.read(target, notice);
      activeRead.current = read;
      try {
        const next = await read;
        if (next === null || !canPublish(read, revision)) return;
        // Never move the viewport back to an obsolete target while the reader is scrolling.
        const moved = generation !== seekGeneration.current;
        if (moved && !windowCoversFraction(next, desiredFraction.current, 0)) {
          pendingSeek.current = true;
          return;
        }
        setWindow(next, fraction, !initialized.current, finishRead, notice, transcriptRemoval);
        if (moved)
          pendingSeek.current = !windowCoversFraction(
            next,
            desiredFraction.current,
            (root?.clientHeight ?? 0) / layoutProfile.pixelsPerWeight,
          );
        initialized.current = true;
      } catch (cause) {
        if (canPublish(read, revision)) {
          onReadFailed?.(revision);
          failRead(cause);
        }
      } finally {
        if (activeRead.current === read) activeRead.current = null;
        if (canPublish(read, revision) && pendingSeek.current) {
          pendingSeek.current = false;
          setLoading(false);
          scheduleSeek();
        } else if (
          canPublish(read, revision) &&
          positionReader.shouldRefresh(revision, latest.current.notice)
        )
          setReadEpoch((epoch) => epoch + 1);
      }
    },
    [
      canPublish,
      clearSeekTimer,
      failRead,
      finishRead,
      onReadFailed,
      positionReader,
      root,
      scheduleSeek,
      setWindow,
    ],
  );
  const loadWindow = useCallback(
    async (fraction: number, anchor?: TranscriptEntryRef | null) => {
      const revision = latest.current.historyRevision;
      if (revision === null) return;
      desiredFraction.current = fraction;
      const target: TranscriptPositionTarget =
        anchor?.historyRevision === revision
          ? { kind: "persisted-entry", entry: anchor }
          : { kind: "fraction", historyRevision: revision, fraction };
      await readWindow(target, fraction);
    },
    [readWindow],
  );
  loadWindowRef.current = loadWindow;

  useLayoutEffect(
    () => () => {
      cancelRead();
      clearSeekTimer();
    },
    [cancelRead, clearSeekTimer, historyRevision, root, visible],
  );

  // Start the first read as soon as the scrollport can resolve its saved position.
  useLayoutEffect(() => {
    if (
      initialized.current ||
      suspended.current ||
      documentInactive ||
      !root ||
      !visible ||
      historyRevision === null ||
      !positionReader.shouldRefresh(historyRevision, latest.current.notice)
    )
      return;
    const width = root.clientWidth;
    if (width <= 0) return;
    const stored = store.load(width).value.state;
    const restore =
      stored && stored.historyRevision === historyRevision && !stored.followsLatest && stored.anchor
        ? stored.anchor
        : null;
    const target = restore
      ? { kind: "persisted-entry" as const, entry: restore.entry }
      : { kind: "fraction" as const, historyRevision, fraction: 1 };
    void readWindow(target, 1);
  }, [
    documentInactive,
    historyRevision,
    positionReader,
    readEpoch,
    readWindow,
    root,
    store,
    visible,
  ]);

  useEffect(() => {
    if (
      !hasWindow ||
      !root ||
      !visible ||
      documentInactive ||
      historyRevision === null ||
      !positionReader.shouldRefresh(historyRevision, notice)
    )
      return;
    const fraction = getReadFraction();
    if (fraction !== null) void loadWindow(fraction, getRefreshAnchor());
  }, [
    documentInactive,
    getReadFraction,
    getRefreshAnchor,
    hasWindow,
    historyRevision,
    loadWindow,
    notice,
    positionReader,
    readEpoch,
    root,
    visible,
  ]);

  function updateSeek(fraction: number, covered: boolean) {
    desiredFraction.current = fraction;
    seekGeneration.current++;
    if (activeRead.current) {
      pendingSeek.current = true;
      return;
    }
    if (covered) {
      clearSeekTimer();
      return;
    }
    // Start immediately, then throttle from read start rather than scroll events.
    scheduleSeek();
  }

  return {
    loading,
    error,
    retry: () => void loadWindow(desiredFraction.current, getRefreshAnchor()),
    loadWindow,
    updateSeek,
    suspend,
    resume,
    isSuspended,
    isInitialized,
    clearSeekTimer,
    cancelRead,
  };
}

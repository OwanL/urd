import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import type {
  TranscriptEntryDescriptor,
  TranscriptPositionWindow,
  TranscriptTailExtent,
} from "../../../sessions/transcript/Messages.ts";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { TranscriptMeasurement } from "./TranscriptViewport.ts";
import { TranscriptViewport as TranscriptViewportModel } from "./TranscriptViewport.ts";
import { transcriptViewportGeometry } from "./TranscriptGeometry.ts";
import type { TranscriptNavigationState } from "../navigation/TranscriptNavigationStorage.ts";
import { useTranscriptNavigation } from "../navigation/useTranscriptNavigation.ts";
import { usePositionWindow } from "../reading/usePositionWindow.ts";
import { entryKey, windowCoversFraction } from "./TranscriptRows.ts";
import {
  alignTranscriptScrollport,
  bottomPadding,
  captureTranscriptDraftAnchor,
  layoutProfile,
  pinTranscriptLatest,
  recordTranscriptUserScroll,
  restoreTranscriptDraftAnchor,
  topPadding,
  transcriptScrollFraction,
  type TranscriptDraftAnchor,
} from "./TranscriptScrollLayout.ts";
import {
  applyTranscriptWindow,
  evictMeasurementsOutsideWindow,
} from "./TranscriptWindowApplication.ts";
import {
  readViewportNavigation,
  restoreInitialWindowAnchor,
} from "./TranscriptViewportNavigation.ts";
import { useTranscriptRows, useTranscriptSelectionEvents } from "./useTranscriptRows.ts";
import { useTranscriptSourceAnchors } from "./useTranscriptSourceAnchors.ts";
import { extendTranscriptTail } from "./TranscriptTail.ts";
import { expandedWork, setExpandedWork, toggleExpandedWork } from "../ExpandedWork.ts";
import {
  applyWorkProjection,
  engagedWorkAtSettlement,
  pinnedWork,
  type WorkTriggerAnchor,
} from "./TranscriptWorkProjection.ts";

interface TranscriptViewportOptions {
  client: SessionClient;
  sessionId: string;
  historyRevision: number | null;
  notice: string | null;
  transcriptRemoval: { readonly boot: string; readonly version: number } | null;
  tailExtent: TranscriptTailExtent | null;
  visible: boolean;
  navigation: TranscriptNavigationState | undefined;
  onNavigationChange: (state: TranscriptNavigationState) => void;
}

// Coordinates row geometry and source anchors with the mounted scrollport.
export function useTranscriptViewport({
  client,
  sessionId,
  historyRevision,
  notice,
  transcriptRemoval,
  tailExtent,
  visible,
  navigation,
  onNavigationChange,
}: TranscriptViewportOptions) {
  const scroll = useRef<HTMLDivElement>(null);
  const messages = useRef<HTMLDivElement>(null);
  const tailHeight = useRef(0);
  const [root, setRoot] = useState<HTMLDivElement | null>(null);
  const [positionWindow, setPositionWindow] = useState<TranscriptPositionWindow | null>(null);
  const [structuralVersion, setStructuralVersion] = useState(0);
  const hasWindow = positionWindow !== null;
  const positionWindowRef = useRef<TranscriptPositionWindow | null>(null);
  const appliedWork = useRef<readonly string[] | null>(null);
  const triggerAnchor = useRef<WorkTriggerAnchor | null>(null);
  const focusTrigger = useRef<string | null>(null);
  const appliedNotice = useRef<string | null>(null);
  const appliedRemoval = useRef<{ readonly boot: string; readonly version: number } | null>(null);
  const [resync, setResync] = useState<{ notice: string; historyRevision: number | null } | null>(
    null,
  );
  const resyncRequested = resync?.notice === notice && resync?.historyRevision === historyRevision;
  const positionNotice = resyncRequested ? `${notice}:resync` : notice;
  const viewport = useRef<TranscriptViewportModel | null>(null);
  const [modelVersion, setModelVersion] = useState(0);
  const measurementEpoch = useRef(0);
  const discardMissingAnchor = useCallback((key: string) => {
    const model = viewport.current;
    const anchor = model?.snapshot().anchor;
    if (anchor && entryKey(anchor.entry) === key) model?.recordAnchor(null);
  }, []);
  const [, setScrollVersion] = useState(0);
  const [documentInactive, setDocumentInactive] = useState(() => document.hidden);
  const {
    lookupRow,
    getRetainedRows,
    rebaseRetainedRows,
    lastScrollport,
    updateSelection,
    prepareMountedRows,
    coversScrollTop,
  } = useTranscriptRows(
    scroll,
    historyRevision,
    positionWindow,
    structuralVersion,
    client,
    sessionId,
    discardMissingAnchor,
  );
  const renderedActive = useRef(visible && !documentInactive);
  const resumingVisibility = visible && !documentInactive && !renderedActive.current;
  renderedActive.current = visible && !documentInactive;
  const flushNavigationRef = useRef<() => void>(() => {});
  const scrollAdjustment = useRef<number | null>(null);
  const programmaticScroll = useRef<number | null>(null);
  const draftAnchor = useRef<TranscriptDraftAnchor[] | null>(null);

  // Scrolling already recorded the reading position, so suspension only persists it.
  const onReadsSuspended = useCallback(() => flushNavigationRef.current(), []);
  // Install page lifecycle listeners before the effects that start position reads.
  const readLifecycle = useRef<Pick<
    ReturnType<typeof usePositionWindow>,
    "suspend" | "resume" | "isSuspended" | "loadWindow"
  > | null>(null);
  const store = useTranscriptNavigation(
    sessionId,
    navigation,
    onNavigationChange,
    () => readLifecycle.current?.suspend(),
    () => readLifecycle.current?.resume(),
  );
  flushNavigationRef.current = store.flush;

  const queueScrollAdjustment = useCallback((adjustment: number) => {
    if (adjustment !== 0) scrollAdjustment.current = (scrollAdjustment.current ?? 0) + adjustment;
  }, []);

  const saveCurrentState = useCallback(() => {
    const model = viewport.current;
    const node = scroll.current;
    if (model && node) store.save(readViewportNavigation(model, node.clientWidth));
  }, [store]);
  const isSuspended = useCallback(() => readLifecycle.current?.isSuspended() ?? false, []);
  const requestLayout = useCallback(() => setModelVersion((value) => value + 1), []);
  const onProgrammaticScroll = useCallback((top: number) => {
    programmaticScroll.current = top;
  }, []);
  const keepDraftAnchorInPlace = useCallback(
    (node: HTMLElement) => {
      const anchor = draftAnchor.current;
      if (!anchor) return;
      if (!anchor.some(({ row }) => node.contains(row))) {
        draftAnchor.current = null;
        return;
      }
      const target = restoreTranscriptDraftAnchor(node, anchor);
      if (target !== null) onProgrammaticScroll(target);
    },
    [onProgrammaticScroll],
  );
  const onAnchorRecorded = useCallback(() => {
    scrollAdjustment.current = null;
    saveCurrentState();
  }, [saveCurrentState]);
  const {
    windowRestore,
    clearRestore,
    hasPendingRestore,
    resizeViewport,
    applyWidthRestore,
    rowSources,
    abortCapture,
    interruptForUserScroll,
    captureVisibleAnchor,
    scheduleSourceCapture,
    cancelCaptureFrame,
    savedPositionForRow,
  } = useTranscriptSourceAnchors({
    scroll,
    viewport,
    resumingVisibility,
    lookupRow,
    isSuspended,
    requestLayout,
    onProgrammaticScroll,
    onAnchorRecorded,
  });

  const setWindow = useCallback(
    (
      next: TranscriptPositionWindow,
      seekFraction: number,
      initial: boolean,
      finishRead: (accepted: boolean) => void,
      readNotice: string | null,
      readRemoval: { readonly boot: string; readonly version: number } | null,
    ) => {
      const removed =
        readRemoval !== null &&
        appliedRemoval.current !== null &&
        readRemoval.boot === appliedRemoval.current.boot &&
        readRemoval.version > appliedRemoval.current.version;
      const previous = positionWindowRef.current;
      const choices = expandedWork(sessionId, next.state.historyRevision);
      const reproject =
        previous !== null &&
        previous.state.historyRevision === next.state.historyRevision &&
        (appliedWork.current !== choices ||
          previous.workVersion !== next.workVersion ||
          triggerAnchor.current !== null);
      updateSelection();
      if (reproject && previous.workVersion !== next.workVersion && !triggerAnchor.current) {
        const engaged = engagedWorkAtSettlement(next, getRetainedRows(), choices);
        if (engaged) {
          toggleExpandedWork(sessionId, next.state.historyRevision, engaged.executionId);
          void readLifecycle.current?.loadWindow(seekFraction, engaged);
          return;
        }
      }
      const geometry = transcriptViewportGeometry(sessionId, next, layoutProfile);
      let model = viewport.current;
      let adjustment = 0;
      let resetAdjustment = false;
      if (!model) {
        model = new TranscriptViewportModel(geometry);
        viewport.current = model;
        const width = scroll.current?.clientWidth;
        if (width && width > 0) model.setWidth(width);
        if (initial)
          restoreInitialWindowAnchor(
            model,
            next,
            width ?? 1,
            store.load,
            windowRestore.restoreAnchor,
          );
      } else if (reproject && next.state.positionVersion >= model.snapshot().positionVersion) {
        const trigger = triggerAnchor.current;
        abortCapture();
        clearRestore();
        adjustment = applyWorkProjection(model, geometry, next, scroll.current, trigger, choices);
        const anchor = model.snapshot().anchor;
        if (anchor?.sourceCursor) windowRestore.restoreAnchor(anchor);
        if (trigger) focusTrigger.current = trigger.entry.executionId;
        resetAdjustment = true;
        measurementEpoch.current++;
      } else {
        const applied = applyTranscriptWindow(
          model,
          geometry,
          next,
          seekFraction,
          scroll.current,
          windowRestore,
          removed,
        );
        if (!applied) {
          finishRead(false);
          return;
        }
        ({ adjustment, resetAdjustment } = applied);
      }
      if (reproject) rebaseRetainedRows(next);
      appliedWork.current = choices;
      triggerAnchor.current = null;
      appliedNotice.current = readNotice;
      appliedRemoval.current = readRemoval;
      if (previous && (next.state.historyRevision !== previous.state.historyRevision || removed))
        setStructuralVersion((version) => version + 1);
      positionWindowRef.current = next;
      setPositionWindow(next);
      if (resetAdjustment) scrollAdjustment.current = null;
      queueScrollAdjustment(adjustment);
      setModelVersion((value) => value + 1);
      finishRead(true);
      queueScrollAdjustment(evictMeasurementsOutsideWindow(model, next, getRetainedRows()));
      saveCurrentState();
    },
    [
      abortCapture,
      clearRestore,
      getRetainedRows,
      rebaseRetainedRows,
      queueScrollAdjustment,
      saveCurrentState,
      sessionId,
      store,
      updateSelection,
      windowRestore,
    ],
  );

  const getReadFraction = useCallback((fallbackWithoutScrollport?: number) => {
    const model = viewport.current;
    const node = scroll.current;
    if (!model || (!node && fallbackWithoutScrollport === undefined)) return null;
    if (node) return transcriptScrollFraction(node, model);
    return model.snapshot().followsLatest ? 1 : (fallbackWithoutScrollport ?? null);
  }, []);

  useEffect(() => {
    const node = scroll.current;
    if (!node) return;
    const observer = new ResizeObserver(() => {
      setScrollVersion((value) => value + 1);
      const width = node.clientWidth;
      const model = viewport.current;
      if (!model || !visible || documentInactive || node.clientHeight === 0) return;
      // ResizeObserver runs before paint; a height-only resize does not necessarily
      // resize the content or trigger the model layout effect.
      const target = pinTranscriptLatest(node, model);
      if (target !== null) onProgrammaticScroll(target);
      if (width <= 0 || model.snapshot().width === width) return;
      const adjustment = resizeViewport(model, width);
      // Width invalidates measured heights even for rows that do not rewrap.
      measurementEpoch.current++;
      scrollAdjustment.current = adjustment === 0 ? null : adjustment;
      setModelVersion((value) => value + 1);
      saveCurrentState();
    });
    observer.observe(node);
    return () => observer.disconnect();
  }, [documentInactive, onProgrammaticScroll, resizeViewport, root, saveCurrentState, visible]);

  const mountedRowsCoverScroll = useCallback(
    (node: HTMLElement) => {
      const model = viewport.current;
      if (!model) return false;
      const snapshot = model.snapshot();
      const maximum = Math.max(
        0,
        snapshot.correctedTotalHeight +
          topPadding +
          bottomPadding +
          tailHeight.current -
          node.clientHeight,
      );
      const top = snapshot.followsLatest
        ? maximum
        : Math.max(0, Math.min(maximum, node.scrollTop + (scrollAdjustment.current ?? 0)));
      return coversScrollTop(node, top);
    },
    [coversScrollTop],
  );

  useLayoutEffect(() => {
    const content = messages.current;
    if (!root || !content || !visible || documentInactive) return;
    const observer = new ResizeObserver(() => {
      if (root.clientHeight === 0) return;
      const prefix = Number.parseFloat(content.style.paddingTop);
      tailHeight.current = Math.max(0, Math.round(content.offsetHeight - prefix - bottomPadding));
      // Drafts are in flow, so their current animated height is already in scrollHeight.
      // Pin in the observer, before paint, rather than waiting for another render.
      const model = viewport.current;
      const target = model ? pinTranscriptLatest(root, model) : null;
      if (target !== null) onProgrammaticScroll(target);
      else keepDraftAnchorInPlace(root);
      if (!mountedRowsCoverScroll(root)) setScrollVersion((value) => value + 1);
    });
    observer.observe(content, { box: "border-box" });
    return () => observer.disconnect();
  }, [
    documentInactive,
    keepDraftAnchorInPlace,
    mountedRowsCoverScroll,
    onProgrammaticScroll,
    root,
    visible,
  ]);

  const getRefreshAnchor = useCallback(
    () => triggerAnchor.current?.entry ?? viewport.current?.snapshot().anchor?.entry ?? null,
    [],
  );
  const restoreWorkAfterReadFailure = useCallback(
    (revision: number) => {
      if (positionWindowRef.current?.state.historyRevision !== revision || !appliedWork.current)
        return;
      // Only the live read may fail publicly. Keep the choice aligned with the rows still shown.
      setExpandedWork(sessionId, revision, appliedWork.current);
      triggerAnchor.current = null;
    },
    [sessionId],
  );
  const reading = usePositionWindow({
    client,
    sessionId,
    historyRevision,
    notice: positionNotice,
    transcriptRemoval,
    visible,
    documentInactive,
    root,
    hasWindow,
    store,
    getReadFraction,
    getRefreshAnchor,
    setWindow,
    onSuspended: onReadsSuspended,
    onReadFailed: restoreWorkAfterReadFailure,
  });
  readLifecycle.current = reading;
  const { isInitialized, suspend, resume, clearSeekTimer, cancelRead, loadWindow } = reading;
  const toggleWork = useCallback(
    (executionId: string, button: HTMLButtonElement) => {
      const window = positionWindowRef.current;
      const model = viewport.current;
      const node = scroll.current;
      const work = window?.entries.find((row) => row.work?.executionId === executionId)?.work;
      if (!work || !node || !model || !window || window.state.historyRevision !== historyRevision)
        return;
      const inline = button.closest<HTMLElement>("[data-transcript-entry]");
      const offset =
        (inline ?? button).getBoundingClientRect().top - node.getBoundingClientRect().top;
      const entry = work.firstEntry;
      const row = window.entries.find(
        ({ descriptor }) => entryKey(descriptor.entry) === entryKey(entry),
      );
      abortCapture();
      clearRestore();
      draftAnchor.current = null;
      scrollAdjustment.current = null;
      model.recordUserScroll(
        row ? { entry, rank: row.position.rank, viewportOffset: offset, sourceCursor: null } : null,
        false,
      );
      triggerAnchor.current = { entry, viewportOffset: offset };
      toggleExpandedWork(sessionId, historyRevision, executionId);
      requestLayout();
      void loadWindow(transcriptScrollFraction(node, model), entry);
    },
    [abortCapture, clearRestore, historyRevision, loadWindow, requestLayout, sessionId],
  );

  useLayoutEffect(() => {
    const current = positionWindowRef.current;
    const model = viewport.current;
    if (
      !current ||
      !model ||
      !tailExtent ||
      !visible ||
      documentInactive ||
      isSuspended() ||
      reading.loading ||
      notice === null ||
      appliedNotice.current !== positionNotice ||
      current.state.historyRevision !== historyRevision
    )
      return;
    // Never let a streamed extent supersede a seek or an unreconciled structural change.
    const next = extendTranscriptTail(current, tailExtent);
    if (next === current) return;
    if (!next) {
      if (!resyncRequested) setResync({ notice, historyRevision });
      return;
    }
    const geometry = transcriptViewportGeometry(sessionId, next, layoutProfile);
    queueScrollAdjustment(model.updateGeometry(geometry).scrollAdjustment);
    positionWindowRef.current = next;
    setPositionWindow(next);
  }, [
    documentInactive,
    historyRevision,
    isSuspended,
    notice,
    positionNotice,
    positionWindow,
    queueScrollAdjustment,
    reading.loading,
    resyncRequested,
    sessionId,
    tailExtent,
    visible,
  ]);

  useLayoutEffect(() => {
    const node = scroll.current;
    if (!node || !isInitialized() || !visible || documentInactive || node.clientHeight === 0)
      return;
    const model = viewport.current;
    if (!model) return;
    const adjustment = scrollAdjustment.current;
    scrollAdjustment.current = null;
    const target = alignTranscriptScrollport(
      node,
      model,
      adjustment,
      resumingVisibility ? lastScrollport() : null,
      hasPendingRestore,
    );
    if (target !== null) programmaticScroll.current = target;
    applyWidthRestore(node, onProgrammaticScroll);
    keepDraftAnchorInPlace(node);
    if (focusTrigger.current !== null) {
      const button = node.querySelector<HTMLButtonElement>(
        `[data-transcript-entry] [data-work-trigger="${CSS.escape(focusTrigger.current)}"]`,
      );
      if (button) {
        if (
          !document.activeElement ||
          document.activeElement === document.body ||
          (document.activeElement instanceof HTMLElement &&
            document.activeElement.dataset.workTrigger === focusTrigger.current)
        )
          button.focus({ preventScroll: true });
        focusTrigger.current = null;
        if (!model.snapshot().followsLatest && node.scrollHeight <= node.clientHeight + 1) {
          model.jumpToLatest();
          saveCurrentState();
          requestLayout();
        }
      }
    }
  }, [
    applyWidthRestore,
    documentInactive,
    hasPendingRestore,
    isInitialized,
    keepDraftAnchorInPlace,
    lastScrollport,
    modelVersion,
    onProgrammaticScroll,
    positionWindow,
    requestLayout,
    resumingVisibility,
    root,
    saveCurrentState,
    visible,
  ]);

  const onMeasure = useCallback(
    (descriptor: TranscriptEntryDescriptor, rank: number, height: number) => {
      const model = viewport.current;
      const row = positionWindowRef.current?.entries.find(({ position }) => position.rank === rank);
      if (
        !model ||
        !row ||
        row.descriptor !== descriptor ||
        !Number.isFinite(height) ||
        height <= 0
      )
        return;
      const measurement: TranscriptMeasurement = {
        entry: descriptor.entry,
        rank,
        afterSourceCursor: null,
        estimatedHeight: row.position.weight * layoutProfile.pixelsPerWeight,
        measuredHeight: height,
        generation: model.snapshot().generation,
      };
      const result = model.recordMeasurement(measurement);
      if (!result.accepted) return;
      queueScrollAdjustment(result.scrollAdjustment);
      setModelVersion((value) => value + 1);
      scheduleSourceCapture();
    },
    [queueScrollAdjustment, scheduleSourceCapture],
  );

  const positioned = prepareMountedRows({
    window: positionWindow,
    model: viewport.current,
    scrollport: scroll.current,
    suspended: !visible || documentInactive || resumingVisibility,
    scrollAdjustment: scrollAdjustment.current ?? 0,
    tailHeight: tailHeight.current,
  });
  const estimatedHeight = viewport.current?.snapshot().correctedTotalHeight ?? 0;
  const scrollRef = useCallback((node: HTMLDivElement | null) => {
    scroll.current = node;
    setRoot(node);
  }, []);

  function rememberScroll() {
    const node = scroll.current;
    const model = viewport.current;
    if (
      !node ||
      !model ||
      !positionWindowRef.current ||
      !visible ||
      documentInactive ||
      node.clientHeight === 0
    )
      return;
    const priorTarget = programmaticScroll.current;
    const actualUserScroll = priorTarget === null || priorTarget !== node.scrollTop;
    programmaticScroll.current = null;
    if (!actualUserScroll) {
      if (!mountedRowsCoverScroll(node)) setScrollVersion((value) => value + 1);
      // A user scroll can coalesce with a layout correction before its scroll event.
      // Reconcile uncovered positions even when the resulting event looks programmatic.
      const fraction = transcriptScrollFraction(node, model);
      if (!windowCoversFraction(positionWindowRef.current, fraction, 0))
        reading.updateSeek(fraction, false);
      return;
    }
    setScrollVersion((value) => value + 1);
    interruptForUserScroll();
    triggerAnchor.current = null;
    focusTrigger.current = null;
    if (recordTranscriptUserScroll(node, model, lookupRow)) scrollAdjustment.current = null;
    const snapshot = model.snapshot();
    draftAnchor.current =
      !snapshot.followsLatest && !snapshot.anchor ? captureTranscriptDraftAnchor(node) : null;
    saveCurrentState();
    void captureVisibleAnchor();
    const fraction = transcriptScrollFraction(node, model);
    reading.updateSeek(
      fraction,
      windowCoversFraction(
        positionWindowRef.current,
        fraction,
        node.clientHeight / layoutProfile.pixelsPerWeight,
      ),
    );
  }

  function jumpLatest() {
    const model = viewport.current;
    if (!model) return;
    abortCapture();
    model.jumpToLatest();
    triggerAnchor.current = null;
    focusTrigger.current = null;
    draftAnchor.current = null;
    clearRestore();
    scrollAdjustment.current = null;
    saveCurrentState();
    const node = scroll.current;
    if (node) {
      node.scrollTop = node.scrollHeight;
      programmaticScroll.current = node.scrollTop;
    }
    void reading.loadWindow(1);
    setModelVersion((value) => value + 1);
  }

  useTranscriptSelectionEvents(updateSelection);
  useEffect(() => {
    if (!visible || documentInactive) suspend();
    else resume();
  }, [documentInactive, resume, suspend, visible]);
  useEffect(() => {
    const update = () => setDocumentInactive(document.hidden);
    document.addEventListener("visibilitychange", update);
    return () => document.removeEventListener("visibilitychange", update);
  }, []);
  useEffect(
    () => () => {
      clearSeekTimer();
      cancelCaptureFrame();
      cancelRead();
      abortCapture();
      store.flush();
    },
    [abortCapture, cancelCaptureFrame, cancelRead, clearSeekTimer, store],
  );

  const windowEntries = useMemo(
    () =>
      positionWindow?.state.sessionId === sessionId
        ? positionWindow.entries.map(({ descriptor }) => descriptor)
        : null,
    [positionWindow, sessionId],
  );
  const settlements = positionWindow?.settlements;
  const settledExecutions = useMemo(
    () => new Set(settlements?.map(({ executionId }) => executionId)),
    [settlements],
  );
  const rows = positioned.map((row) => {
    const key = entryKey(row.descriptor.entry);
    const saved = savedPositionForRow(row);
    const top = topPadding + (viewport.current?.estimatedPrefixHeight(row.rank) ?? 0);
    return { ...row, key, top, saved };
  });
  // Keep the visible rows and sticky control intact while a toggle reads its new
  // rank space. Only the chevron acknowledges the intent ahead of that window.
  const openWork = appliedWork.current ?? [];
  const requestedWork =
    reading.loading && historyRevision !== null
      ? expandedWork(sessionId, historyRevision)
      : openWork;
  const pinned = pinnedWork(positioned, viewport.current, scroll.current, openWork);
  return {
    root,
    openWork,
    requestedWork,
    pinned,
    toggleWork,
    scrollRef,
    rememberScroll,
    rows,
    paused: !visible || documentInactive,
    measurementEpoch: measurementEpoch.current,
    onMeasure,
    ...rowSources,
    tailTop: topPadding + estimatedHeight,
    messagesRef: messages,
    followsLatest: viewport.current?.snapshot().followsLatest ?? false,
    windowRevision: positionWindow?.state.historyRevision ?? null,
    liveWindowStart: positionWindow?.entries[0]?.position.rank ?? 0,
    hasWindow,
    windowEntries,
    settledExecutions,
    liveWindowEntries: positionWindow && !positionWindow.hasAfter ? windowEntries : null,
    loading: reading.loading,
    error: reading.error,
    retry: reading.retry,
    showJumpLatest: viewport.current !== null && !viewport.current.snapshot().followsLatest,
    jumpLatest,
  };
}

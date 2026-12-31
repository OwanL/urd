import type { ComponentChildren, RefObject, TargetedMouseEvent } from "preact";
import {
  useCallback,
  useContext,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from "preact/hooks";
import { Icon } from "../../../controls/Icon.tsx";
import "../../../controls/icon-button.css";
import { prefersReducedMotion } from "../../../preferences/MotionPreference.ts";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { QuietPhase } from "../../activity/RunActivity.ts";
import { RunActivityLine } from "../../activity/RunActivityLine.tsx";
import {
  adjacentCoverage,
  readAheadCoverage,
  type AdjacentCoverage,
  type TranscriptUnderfill,
} from "../../../sessions/transcript/TranscriptCoverage.ts";
import type { ToolDraft } from "../../../sessions/SessionEvents.ts";
import type { TranscriptEntryRef } from "../../../sessions/transcript/Messages.ts";
import {
  markTranscript,
  markTranscriptPaint,
  measureTranscriptTiming,
} from "../../../sessions/transcript/TranscriptTiming.ts";
import { followLatest } from "../../../sessions/transcript/TranscriptPosition.ts";
import { samePosition } from "../../../sessions/transcript/TranscriptBoardCoverage.ts";
import type {
  TranscriptAnchor,
  TranscriptPosition,
  TranscriptTarget,
  TranscriptWindow,
} from "../../../sessions/transcript/TranscriptProtocol.ts";
import { UserQuestions, type UserQuestionsProps } from "../../ask-user/UserQuestions.tsx";
import { MessageEditingContext } from "../../message-editing/EditableMessage.tsx";
import type { ResponseStatusContext } from "../../prepass/PrepassRows.tsx";
import type { RenderPrepass } from "./RenderPrepass.ts";
import { ToolRowInteractionsProvider } from "../tool-calls/ToolRowInteractions.tsx";
import { WorkDisclosure } from "../WorkDisclosure.tsx";
import {
  anchorIndex,
  destinationFor,
  growBlocks,
  transcriptItems,
  reusableBlockRange,
  sameTarget,
  shareUnchangedBlocks,
  stageSliceMs,
  viewportCoverage,
  viewportSlice,
  viewportWork,
  type BlockRange,
  type Destination,
  type Direction,
  type TranscriptItem,
} from "./TranscriptLayout.ts";
import { visibleTranscriptArea } from "./TranscriptVisibleArea.ts";
import { anchorPoint, captureReadingPoint } from "./SourceGeometry.ts";
import { MeasuredTranscript } from "./MeasuredTranscript.ts";
import { TranscriptRows } from "../TranscriptRows.tsx";
import { LiveExecutionContext, ViewportActivity } from "./ViewportActivity.ts";
import { TailSection, TranscriptTail } from "../streaming/TranscriptTail.tsx";
import { samePendingDrafts, tailDrafts } from "../streaming/TranscriptTailDrafts.ts";
import { useLiveTranscriptMotion } from "./useLiveTranscriptMotion.ts";
import { ToolHandoffBoundary } from "../tool-calls/ToolHandoffBoundary.tsx";
import "../transcript.css";

interface TranscriptViewportProps {
  client: SessionClient;
  sessionId: string;
  window: TranscriptWindow | null;
  target: TranscriptTarget | null;
  position: TranscriptPosition | undefined;
  readPosition?: () => TranscriptPosition;
  placement?: TranscriptPosition | undefined;
  // A prepared pane must be laid out at its final width even while inactive.
  active: boolean;
  liveExecutionId?: string | null | undefined;
  activity?: QuietPhase | null;
  seekingLatest?: boolean | undefined;
  loadingAdjacent?: Direction | null;
  extendedReadAhead?: boolean;
  historyUnavailable?: boolean;
  beforeNavigate?: (() => boolean) | undefined;
  onPositionChange: (position: TranscriptPosition) => void;
  onSeek: (target: TranscriptTarget) => void;
  onLoadAdjacent?: (
    window: TranscriptWindow,
    anchor: TranscriptAnchor,
    coverage: AdjacentCoverage,
  ) => void;
  onApplied: (window: TranscriptWindow) => void;
  appliedWindow?: TranscriptWindow | null | undefined;
  streamingEpoch?: string | undefined;
  validateViewport: (window: TranscriptWindow) => boolean;
  onIncomplete: (window: TranscriptWindow, underfill?: TranscriptUnderfill) => void;
  emptyState?: ComponentChildren;
  // Seek/read failures must remain visible while reading away from the durable tail.
  notice?: ComponentChildren;
  composerInput?: RefObject<HTMLTextAreaElement | null>;
  questions?: UserQuestionsProps;
  children?: ComponentChildren;
  renderPrepass?: RenderPrepass | undefined;
  responseStatusContext?: ResponseStatusContext | undefined;
  onToggleFold?:
    | ((entry: TranscriptEntryRef, viewportOffset: number, reading?: TranscriptPosition) => void)
    | undefined;
  drafts?: readonly ToolDraft[] | undefined;
  stagedDrafts?: readonly ToolDraft[] | undefined;
}

interface Segment {
  readonly window: TranscriptWindow;
  readonly items: readonly TranscriptItem[];
}

interface Surface {
  readonly key: number;
  readonly viewport: ViewportActivity;
  readonly segment: Segment;
  readonly target: TranscriptTarget | null;
  readonly destination: Destination;
  readonly preferCanonical: boolean;
  readonly range: BlockRange;
  readonly continueAt?: Direction;
}

const initialWorkBudget = 96;
const mountedWorkBudget = 1050;
const edgeMargin = 320;
const gestureGapMs = 160;
// scrollTop can be fractional while the scroll extent is rounded.
const scrollRoundingTolerance = 1;
const latest: TranscriptTarget = { kind: "tail" };

export function TranscriptViewport(props: TranscriptViewportProps) {
  const {
    window,
    target,
    position,
    readPosition,
    loadingAdjacent,
    placement,
    active,
    client,
    sessionId,
    onPositionChange,
    onSeek,
    onLoadAdjacent,
    onApplied,
    appliedWindow,
    validateViewport,
    onIncomplete,
    drafts,
    stagedDrafts,
  } = props;
  const [measuredHistory] = useState(() => new MeasuredTranscript());
  const [spacerSeek, setSpacerSeek] = useState<{
    position: TranscriptPosition;
    edge: Direction;
  } | null>(null);
  const spacerPosition = spacerSeek?.position;
  const inSpacer = spacerSeek !== null;
  const requestedSpacer = useRef<TranscriptAnchor | null>(null);
  const editing = useContext(MessageEditingContext);
  const pausedEditing = useMemo(
    () => (editing?.active ? { ...editing, active: false } : editing),
    [editing],
  );
  const segment = useMemo<Segment | null>(
    () => window && { window, items: transcriptItems(window) },
    [window],
  );
  const edgeFades = useRef<HTMLDivElement>(null);
  const followRange = useRef<HTMLDivElement>(null);
  const reading = useRef<TranscriptPosition>(position ?? followLatest);
  const incomingPosition = useRef<TranscriptPosition | undefined | null>(null);
  if (incomingPosition.current !== position) {
    incomingPosition.current = position;
    reading.current = readPosition?.() ?? position ?? followLatest;
  }
  const id = useRef(0);
  const [surface, setSurface] = useState<Surface | null>(null);
  const appliedSurface = useRef<Surface | null>(null);
  const sliceStart = useRef(0);
  const stageBudget = useRef(initialWorkBudget);
  const sample = useRef<{
    key: number;
    direction: Direction;
    height: number;
    count: number;
  } | null>(null);
  const [staging, setStaging] = useState<Surface | null>(() => {
    // A newly mounted destination already has its complete offer.
    if (active || !segment || validateViewport(segment.window) !== true) return null;
    const preferCanonical = !placement && target?.kind === "fraction";
    const destination = destinationFor(
      segment.items,
      segment.window,
      target,
      reading.current,
      preferCanonical,
      placement,
    );
    sliceStart.current = performance.now();
    markTranscript("stage-start");
    return newSurface(++id.current, segment, target, destination, preferCanonical);
  });
  const [visible, setVisible] = useState(() => typeof document === "undefined" || !document.hidden);
  const [layoutVersion, resize] = useState(0);
  const [readingChanged, setReadingChanged] = useState(0);
  const [pinnedWork, setPinnedWork] = useState<TranscriptItem | null>(null);
  const pinnedHeading = useRef<HTMLDivElement>(null);
  const workFocus = useRef<string | null>(null);
  const programmatic = useRef<number | null>(null);
  const lastTop = useRef(0);
  const portOrigin = useRef<{ key: number; top: number } | null>(null);
  const frame = useRef<number | null>(null);
  const heading = useRef<Direction | null>(null);
  const gesture = useRef<{ direction: Direction; until: number } | null>(null);
  const blockedByInteraction = useRef(false);
  const selectionDrag = useRef<{ y: number } | null>(null);
  const [draggingSelection, setDraggingSelection] = useState(false);
  const [interactionVersion, setInteractionVersion] = useState(0);
  const edgePlaceholder = useRef<HTMLDivElement>(null);
  const spacerPlaceholder = useRef<HTMLDivElement>(null);
  const [loadingExtent, setLoadingExtent] = useState(0);
  const loadingOrigin = useRef<number | null>(null);
  const markedStage = useRef(0);
  const restoreFocus = useRef<FocusPoint | null>(null);
  const measuredFallback = useRef<Surface | null>(null);
  // A seek can supersede a measured candidate before its promotion renders.
  const committed =
    surface &&
    appliedWindow !== surface.segment.window &&
    appliedSurface.current?.segment.window !== surface.segment.window &&
    validateViewport(surface.segment.window) === false
      ? appliedSurface.current
      : surface;
  // A promoted draft is no longer part of the appended tail in the new window.
  // Keep the live host when possible so that keyed rows can animate the handoff.
  const tailDraftsChanged =
    stagedDrafts !== undefined &&
    stagedDrafts !== drafts &&
    Boolean(stagedDrafts.length || drafts?.length) &&
    (!segment || !samePendingDrafts(drafts ?? [], stagedDrafts, segment.window.rows));
  const [scroll, setScroll] = useState<HTMLDivElement | null>(null);
  const [atBottom, setAtBottom] = useState(true);
  const interactive = active && visible;
  // Reserve native scroll space only beyond a window we're actually extending.
  // Never count it as measured history or as a target for a scrollbar seek.
  const pendingEdge =
    committed &&
    loadingAdjacent &&
    !props.historyUnavailable &&
    !inSpacer &&
    (loadingAdjacent === "before"
      ? committed.range.start === 0 && committed.segment.window.hasBefore
      : committed.range.end === committed.segment.items.length && committed.segment.window.hasAfter)
      ? loadingAdjacent
      : null;
  const seekingFrom =
    props.seekingLatest &&
    !props.historyUnavailable &&
    committed &&
    committed.segment.window === appliedSurface.current?.segment.window
      ? committed
      : null;
  // The tail request replaces either kind of read. Keep its visible gap, but
  // don't turn an already measured spacer into extra scrollable history.
  const lastGap = useRef({ edge: pendingEdge, spacer: spacerSeek?.edge });
  const loadingEdge = pendingEdge ?? (seekingFrom ? lastGap.current.edge : null);
  const measuredEdge = spacerSeek?.edge ?? (seekingFrom ? lastGap.current.spacer : undefined);
  useLayoutEffect(() => {
    lastGap.current = { edge: loadingEdge, spacer: measuredEdge };
  }, [loadingEdge, measuredEdge]);
  // A previously visited page already occupies a measured spacer. Only the
  // part of the placeholder beyond that spacer adds to the scroll range.
  const extraSpace = useCallback(
    (edge: Direction) => {
      const placeholder = edgePlaceholder.current;
      if (placeholder?.dataset.edge !== edge) return 0;
      return Math.max(0, placeholder.offsetHeight - measuredHistory[edge]);
    },
    [measuredHistory],
  );
  const questionTray = useRef<HTMLDivElement>(null);
  const [hasQuestion, setHasQuestion] = useState(false);
  const [questionVisible, setQuestionVisible] = useState(false);
  const onQuestionAvailability = props.questions?.onQuestionAvailability;
  const updateQuestionAvailability = useCallback(
    (available: boolean) => {
      setHasQuestion(available);
      onQuestionAvailability?.(available);
    },
    [onQuestionAvailability],
  );

  useLayoutEffect(() => {
    const tray = questionTray.current;
    if (!scroll || !tray || !interactive || !hasQuestion) return;
    const observer = new IntersectionObserver(
      ([entry]) => setQuestionVisible(!!entry?.isIntersecting),
      { root: scroll, rootMargin: "0px 0px -12px" },
    );
    observer.observe(tray);
    return () => observer.disconnect();
  }, [scroll, interactive, hasQuestion]);

  useEffect(() => {
    const update = () => setVisible(!document.hidden);
    document.addEventListener("visibilitychange", update);
    return () => {
      document.removeEventListener("visibilitychange", update);
    };
  }, []);

  useEffect(() => {
    if (!interactive || !scroll) return;
    const doc = scroll.ownerDocument;
    const resume = () => {
      if (!blockedByInteraction.current) return;
      blockedByInteraction.current = false;
      setInteractionVersion((version) => version + 1);
    };
    doc.addEventListener("selectionchange", resume);
    scroll.addEventListener("focusout", resume);
    return () => {
      doc.removeEventListener("selectionchange", resume);
      scroll.removeEventListener("focusout", resume);
    };
  }, [interactive, scroll]);

  const leaveSpacer = useCallback(
    (fallback: TranscriptPosition) => {
      const pending = requestedSpacer.current;
      requestedSpacer.current = null;
      setSpacerSeek(null);
      if (pending) onSeek(fallback.target ?? latest);
    },
    [onSeek],
  );

  useLayoutEffect(() => {
    if (!props.seekingLatest) return;
    requestedSpacer.current = null;
    setSpacerSeek(null);
  }, [props.seekingLatest]);

  useEffect(() => {
    const anchor = spacerPosition?.target;
    if (!interactive || !anchor || sameTarget(requestedSpacer.current, anchor)) return;
    // A native drag may cross many measured chunks before the pointer settles.
    const timer = setTimeout(() => {
      requestedSpacer.current = anchor;
      onSeek(anchor);
    }, 60);
    return () => clearTimeout(timer);
  }, [interactive, onSeek, spacerPosition]);

  useLayoutEffect(() => {
    if (!segment || segment === committed?.segment) {
      if (staging && staging.key !== measuredFallback.current?.key) setStaging(null);
      return;
    }
    if (
      (segment === staging?.segment &&
        !(selectionDrag.current && selectedRange(committed?.viewport.node ?? null))) ||
      !visible ||
      validateViewport(segment.window) === false ||
      (spacerPosition && !props.seekingLatest && !sameTarget(target, spacerPosition.target))
    )
      return;
    const jumpPlacement =
      spacerPosition && sameTarget(target, spacerPosition.target) ? spacerPosition : undefined;
    const preferCanonical =
      !placement && target?.kind === "fraction" && !sameTarget(committed?.target ?? null, target);
    const destination = destinationFor(
      segment.items,
      segment.window,
      target,
      props.seekingLatest ? followLatest : reading.current,
      preferCanonical,
      jumpPlacement ?? placement,
    );
    if (
      committed &&
      !preferCanonical &&
      (sameTarget(committed.target, target) ||
        (!props.seekingLatest &&
          selectionDrag.current &&
          selectedRange(committed.viewport.node))) &&
      committed.segment.window.state.historyRevision === segment.window.state.historyRevision
    ) {
      const range = reusableBlockRange(committed.segment.items, committed.range, segment.items);
      if (
        range &&
        ((destination.index < 0 && !destination.anchor && !segment.items.length) ||
          (range.start <= destination.index && destination.index < range.end))
      ) {
        const reused = { ...committed, segment, range, target, destination };
        const atTail = coversTail(reused);
        if (atTail === coversTail(committed) && (!atTail || !tailDraftsChanged)) {
          setSurface(reused);
          if (staging) setStaging(null);
          return;
        }
      }
    }
    // A replacement surface destroys a native drag's Range. Wait for release if
    // the authoritative page cannot reuse every mounted block.
    if (committed && selectionDrag.current && selectedRange(committed.viewport.node)) {
      blockedByInteraction.current = true;
      return;
    }
    markTranscript("stage-enqueued");
    const start = () => {
      stageBudget.current = initialWorkBudget;
      sliceStart.current = performance.now();
      markTranscript("stage-start");
      setStaging(newSurface(++id.current, segment, target, destination, preferCanonical));
    };
    if (!committed) start();
    else return nextViewportSlice(start);
  }, [
    committed,
    segment,
    staging,
    target,
    placement,
    visible,
    validateViewport,
    tailDraftsChanged,
    props.seekingLatest,
    spacerPosition,
    loadingAdjacent,
    interactionVersion,
  ]);

  useLayoutEffect(() => {
    if (
      !staging ||
      measuredFallback.current?.key === staging.key ||
      staging.segment !== segment ||
      !visible ||
      validateViewport(staging.segment.window) === false
    )
      return;
    const node = staging.viewport.node;
    if (!node || !scroll) return;
    if (markedStage.current !== staging.key) {
      markedStage.current = staging.key;
      markTranscript("first-stage");
    }
    const viewport = visibleTranscriptArea(scroll);
    const viewportHeight = viewport.clientHeight;
    if (!viewportHeight || !scroll.clientWidth) {
      // Committed rows have their own resize observer. A candidate only needs
      // another render for size if it cannot be measured yet.
      const observer = new ResizeObserver(([entry]) => {
        if (entry?.contentRect.height && entry.contentRect.width) resize((version) => version + 1);
      });
      observer.observe(viewport);
      return () => observer.disconnect();
    }
    const body = node.firstElementChild;
    if (!body) return;
    // The real content width and row layout discover fonts used by this viewport.
    const bounds = body.getBoundingClientRect();
    if (document.fonts.status === "loading") {
      let canceled = false;
      void document.fonts.ready.then(() => {
        if (!canceled) resize((version) => version + 1);
      });
      return () => {
        canceled = true;
      };
    }
    const { range, segment: proposed } = staging;
    // The committed viewport is still interactive while a replacement is being measured.
    const destination = destinationFor(
      proposed.items,
      proposed.window,
      staging.target,
      props.seekingLatest ? followLatest : reading.current,
      staging.preferCanonical,
      (spacerPosition && sameTarget(staging.target, spacerPosition.target)
        ? spacerPosition
        : undefined) ?? placement,
    );
    if (
      destination.index >= 0 &&
      (destination.index < range.start || destination.index >= range.end)
    ) {
      markTranscript("stage-grow-enqueued");
      return nextViewportSlice(() => {
        sliceStart.current = performance.now();
        sample.current = null;
        stageBudget.current = initialWorkBudget;
        markTranscript("stage-grow-start");
        setStaging({ ...staging, destination, range: initialRange(proposed, destination) });
      });
    }
    const row = findRow(node, destination.index);
    if (!row && (destination.anchor || destination.index >= 0 || proposed.items.length)) {
      onIncomplete(proposed.window);
      setStaging(null);
      return;
    }
    const cold = !committed;
    const measured = { ...staging, destination };
    const contentHeight = bounds.height;
    const { need, adjacent, deficit, point, height } = measureCoverage(
      measured,
      body,
      bounds,
      row,
      viewportHeight,
    );
    if (measureTranscriptTiming)
      markTranscript("stage-measure", {
        ...range,
        count: proposed.items.length,
        contentHeight,
        viewportHeight,
        point,
        need,
        adjacent,
      });
    const elapsed = performance.now() - sliceStart.current;
    if (need) {
      const count = range.end - range.start;
      const previous = sample.current?.key === staging.key ? sample.current : null;
      const sameEdge = previous?.direction === need ? previous : null;
      // Initial elapsed time can include mounting the destination pane or waiting for fonts.
      // Pace subsequent growth from a real growth slice instead.
      const next = viewportSlice(
        stageBudget.current,
        cold && !previous ? null : elapsed,
        deficit,
        height - (sameEdge?.height ?? 0),
        count - (sameEdge?.count ?? 0),
      );
      markTranscript("stage-grow-enqueued");
      return nextViewportSlice(() => {
        sample.current = { key: staging.key, direction: need, height, count };
        stageBudget.current = next.work;
        sliceStart.current = performance.now();
        markTranscript("stage-grow-start");
        const more = growBlocks(proposed.items, range, need, next.work, next.blocks);
        setStaging({ ...staging, range: more });
      });
    }
    // A reader can pass an entire incoming window. Move the anchor to its
    // far edge instead of asking for an ever larger window around the old one.
    const advance =
      adjacent &&
      adjacent === pendingEdge &&
      onLoadAdjacent &&
      active &&
      deficit >= viewportHeight &&
      (adjacent === "before" ? destination.index > range.start : destination.index < range.end - 1);
    if (adjacent && !advance) {
      onIncomplete(
        proposed.window,
        measuredUnderfill(adjacent, destination, range, deficit, height),
      );
      setStaging(null);
      return;
    }
    // An already active tab has no outgoing surface to show while we yield.
    // Commit its first measured rows before the browser paints a blank frame.
    const yieldForHandoff = elapsed >= stageSliceMs && (!active || !cold);
    const promote = () => {
      if (validateViewport(proposed.window) === false || document.hidden) return;
      if (spacerPosition && !sameTarget(staging.target, spacerPosition.target)) return;
      // An adjacent page is background work; don't replace DOM the reader is using.
      if (
        (loadingAdjacent && protectedFromReplacement(committed?.viewport.node)) ||
        (selectionDrag.current && selectedRange(committed?.viewport.node ?? null))
      ) {
        if (!blockedByInteraction.current && selectionDrag.current)
          setInteractionVersion((version) => version + 1);
        blockedByInteraction.current = true;
        return;
      }
      if (yieldForHandoff) {
        const current = body.getBoundingClientRect();
        if (
          viewport.clientHeight !== viewportHeight ||
          current.width !== bounds.width ||
          current.height !== contentHeight ||
          document.fonts.status === "loading"
        ) {
          resize((value) => value + 1);
          return;
        }
      }
      markTranscript("stage-promote");
      restoreFocus.current = focusPoint(scroll);
      // Commit the measured range into the live host when possible. Its keyed rows
      // keep their decoded images even as paging shifts their indices.
      const keepHost =
        active &&
        committed &&
        !spacerPosition &&
        !measured.preferCanonical &&
        !editing?.draft &&
        !pinnedWork &&
        !tailDraftsChanged &&
        !selectedRange(committed.viewport.node) &&
        compatibleHistory(committed, measured) &&
        ((!loadingAdjacent && !props.seekingLatest && continuesMountedTail(committed, measured)) ||
          shareUnchangedBlocks(mountedItems(committed), mountedItems(measured)));
      rememberRange(proposed.window, destination, range);
      // Retained state can lay out shorter than the stage. For clipped history,
      // keep the measured DOM until the live rows cover the reading position.
      const checkLiveCoverage =
        keepHost &&
        !advance &&
        (range.start > 0 || proposed.window.hasBefore || !coversTail(measured));
      const page = advance && adjacent ? { ...measured, continueAt: adjacent } : measured;
      measuredFallback.current = checkLiveCoverage ? page : null;
      setSurface(keepHost ? { ...page, key: committed.key, viewport: committed.viewport } : page);
      if (!checkLiveCoverage) setStaging(null);
      if (cold && !active) {
        // Commit the held switch with the same measured host, not a newly rendered list.
        onApplied(proposed.window);
      }
    };
    // Workspace handoff gets its own task when mounting and measuring used the slice.
    if (yieldForHandoff) return nextViewportSlice(promote);
    promote();
  }, [
    staging,
    segment,
    visible,
    scroll,
    layoutVersion,
    readingChanged,
    position,
    placement,
    validateViewport,
    onIncomplete,
    onApplied,
    pendingEdge,
    onLoadAdjacent,
    committed,
    active,
    stagedDrafts,
    loadingAdjacent,
    editing?.draft,
    pinnedWork,
    tailDraftsChanged,
    interactionVersion,
    props.seekingLatest,
    spacerPosition,
  ]);

  const followsLatest = reading.current.followsLatest;
  const streamingSurface =
    interactive && followsLatest && !props.seekingLatest && committed && coversTail(committed)
      ? committed
      : null;
  const releaseQuestionPreview = useLiveTranscriptMotion(
    streamingSurface,
    scroll,
    appliedWindow,
    props.streamingEpoch,
    drafts,
    editing?.draft?.target.entryId,
    props.renderPrepass,
    questionTray,
  );
  const hasCandidate = staging !== null;
  const report = useCallback(
    (next: TranscriptPosition) => {
      const previous = reading.current;
      const followChanged = previous.followsLatest !== next.followsLatest;
      reading.current = next;
      onPositionChange(next);
      // A candidate may need a new measurement; the live surface already scrolled.
      if (followChanged || (hasCandidate && !samePosition(previous, next)))
        setReadingChanged((value) => value + 1);
    },
    [onPositionChange, hasCandidate],
  );

  const positionLoadingRows = useCallback((node: HTMLElement, movement = 0) => {
    const placeholder = edgePlaceholder.current ?? spacerPlaceholder.current;
    const turn = placeholder?.firstElementChild;
    if (!placeholder || !turn) return;
    const before = placeholder.dataset.edge === "before";
    const bounds = node.getBoundingClientRect();
    const gap = placeholder.getBoundingClientRect();
    const travel = before ? gap.bottom - bounds.top : bounds.bottom - gap.top;
    // Refill before the next fling can hit the native scroll boundary.
    const reserve = Math.max(bounds.height * 4, movement * 2);
    if (edgePlaceholder.current && gap.height - travel < reserve)
      setLoadingExtent(Math.ceil(travel + reserve * 2));
    // Four turns span at least one viewport. Keep a group on either side
    // so recycling never changes a visible shape, even when reversing.
    const group = turn.getBoundingClientRect().height * 4;
    if (!group) return;
    // Keep the pattern anchored to the opposite end of the scrollport.
    // An intermediate page moves the gap, not the reader or the visible rows.
    const distance = before
      ? node.scrollHeight - node.clientHeight - node.scrollTop
      : node.scrollTop;
    const edge = Math.round(distance - travel);
    if (loadingOrigin.current === null || travel <= 0) loadingOrigin.current = edge;
    const phase = (edge - loadingOrigin.current) % group;
    const skip = Math.max(0, Math.floor((travel + phase) / group) - 1) * group - phase;
    const shift = `${before ? -skip : skip}px`;
    if (placeholder.style.getPropertyValue("--loading-shift") !== shift)
      placeholder.style.setProperty("--loading-shift", shift);
  }, []);

  const programScroll = useCallback(
    (node: HTMLElement, top: number) => {
      const before = node.scrollTop;
      if (Math.abs(before - top) > 0.25) node.scrollTop = top;
      lastTop.current = node.scrollTop;
      if (node.scrollTop !== before) programmatic.current = node.scrollTop;
      positionLoadingRows(node);
    },
    [positionLoadingRows],
  );

  // Only the button starts this short scroll, not a send or a reconnect. The
  // arriving window takes over immediately, even partway through the motion.
  const jumpRequested = useRef(false);
  useLayoutEffect(() => {
    if (!jumpRequested.current || !seekingFrom || !scroll || !interactive) return;
    jumpRequested.current = false;
    if (prefersReducedMotion()) return;
    const start = scroll.scrollTop;
    // Never scroll into an unpainted part of the measured history.
    const gap = edgePlaceholder.current ?? spacerPlaceholder.current;
    const end = gap?.dataset.edge === "after" ? gap : seekingFrom.viewport.node?.firstElementChild;
    if (!end) return;
    const remaining = end.getBoundingClientRect().bottom - scroll.getBoundingClientRect().bottom;
    const distance = Math.min(remaining, scroll.clientHeight / 3, 220);
    if (distance <= 0) return;
    const started = performance.now();
    let expected = start;
    let frame = requestAnimationFrame(advance);
    function advance() {
      if (!scroll || scroll.scrollTop !== expected || prefersReducedMotion()) return;
      const progress = Math.min(1, (performance.now() - started) / 210);
      programScroll(scroll, start + distance * (1 - (1 - progress) ** 3));
      expected = scroll.scrollTop;
      if (progress < 1) frame = requestAnimationFrame(advance);
    }
    return () => cancelAnimationFrame(frame);
  }, [interactive, programScroll, scroll, seekingFrom]);

  const measureBottom = useCallback((node: HTMLElement) => {
    setAtBottom(node.scrollHeight - node.clientHeight - node.scrollTop <= scrollRoundingTolerance);
  }, []);

  function remember(node: HTMLElement, surface: Surface): TranscriptPosition | null {
    const top = node.getBoundingClientRect().top;
    const bottom = visibleTranscriptArea(node).getBoundingClientRect().bottom;
    const rows = rowsIn(surface.viewport.node);
    const first = rows.find((element) => {
      const bounds = element.getBoundingClientRect();
      return bounds.bottom > top && bounds.top < bottom;
    });
    // A placeholder can fill the port. Keep the signed distance to the nearest
    // real row so the arriving window can restore travel beyond that row.
    // A long question similarly uses the last durable row above the tray.
    const edge = edgePlaceholder.current?.dataset.edge;
    let row = first;
    if (!row && edge === "before" && rows[0] && rows[0].getBoundingClientRect().top >= bottom)
      row = rows[0];
    if (!row && (edge === "after" || (questionTray.current && !questionTray.current.hidden)))
      row = rows.at(-1);
    const item = row && surface.segment.items[Number(row.dataset.transcriptIndex)];
    return row && item ? captureReadingPoint(row, item, top) : null;
  }

  // DOM mutations, not scroll input, can require compensation. The native port
  // moves the rows; keep the exact reading point still when their layout changes.
  const align = useCallback(
    (node: HTMLElement, surface: Surface, destination?: Destination) => {
      const { items } = surface.segment;
      const following =
        coversTail(surface) &&
        (destination ? destination.tail : reading.current.followsLatest && !props.seekingLatest);
      const top = node.getBoundingClientRect().top;
      const previous = portOrigin.current;
      portOrigin.current = { key: surface.key, top };
      const range = followRange.current!;
      if (following) {
        // A transiently shorter row or taller viewport can clamp scrollTop before
        // scroll fires. Keep the followed range on the wrapper so the presentation
        // inside still measures at its natural height, even after a lasting collapse.
        programScroll(node, range.firstElementChild!.scrollHeight - node.clientHeight);
        range.style.minHeight =
          node.scrollTop > 0 ? `calc(100cqh + ${Math.ceil(node.scrollTop)}px)` : "";
        return;
      }
      range.style.minHeight = "";
      const anchor = destination ? destination.anchor : reading.current.target;
      const keptReading = sameTarget(anchor, reading.current.target);
      const shift =
        previous && (previous.key === surface.key || (active && keptReading))
          ? previous.top - top
          : 0;
      const index = destination?.index ?? (anchor ? anchorIndex(items, anchor) : -1);
      const row = findRow(surface.viewport.node, index);
      if (!row) return;
      const offset =
        (keptReading ? reading.current.viewportOffset : (destination?.offset ?? 0)) + shift;
      let next = node.scrollTop + anchorPoint(row, anchor) - top - offset;
      if (props.historyUnavailable) {
        // A measured spacer can still extend beyond the failed page. Leave the
        // reader on real rows, not in the empty space behind the placeholder.
        const last = node.scrollHeight - node.clientHeight - measuredHistory.after;
        next = Math.max(measuredHistory.before, Math.min(next, last));
      }
      programScroll(node, next);
      if (active && shift && keptReading) report({ ...reading.current, viewportOffset: offset });
    },
    [active, measuredHistory, programScroll, props.historyUnavailable, props.seekingLatest, report],
  );

  const measureHistory = useCallback(
    (surface: Surface) => {
      const host = surface.viewport.node;
      const body = host?.firstElementChild;
      if (!host || !(body instanceof HTMLElement)) return;
      const { range, segment } = surface;
      measuredHistory.measure(
        body,
        segment.window,
        segment.items,
        range.start === 0 && !segment.window.hasBefore,
        coversTail(surface),
      );
      host.style.paddingTop = `max(${measuredHistory.before}px, var(--loading-before, 0px))`;
      host.style.paddingBottom = `max(${measuredHistory.after}px, var(--loading-after, 0px))`;
    },
    [measuredHistory],
  );

  useLayoutEffect(() => {
    if (!loadingEdge) {
      loadingOrigin.current = null;
      if (loadingExtent) setLoadingExtent(0);
    }
    if (!committed || !scroll || !visible) return;
    const fallback = measuredFallback.current;
    if (fallback && surface?.segment === fallback.segment) {
      measuredFallback.current = null;
      setStaging(null);
      if (fallback.segment === committed.segment && !coversReadingPosition(committed, scroll)) {
        setSurface(fallback);
        return;
      }
    }
    const pending = appliedSurface.current?.segment.window !== committed.segment.window;
    const accepted = appliedWindow === committed.segment.window;
    if (pending && !accepted && validateViewport(committed.segment.window) === false) {
      setSurface(appliedSurface.current);
      return;
    }
    if (appliedSurface.current !== committed) measureHistory(committed);
    appliedSurface.current = committed;
    if (pending || !spacerPosition)
      align(scroll, committed, pending ? committed.destination : undefined);
    else positionLoadingRows(scroll);
    measureBottom(scroll);
    if (!pending) return;
    if (spacerPosition && sameTarget(committed.target, spacerPosition.target)) {
      requestedSpacer.current = null;
      setSpacerSeek(null);
    }
    const focus = restoreFocus.current;
    restoreFocus.current = null;
    if (focus && active) restoreSurfaceFocus(scroll, committed.viewport.node, focus);
    // Publish the measured window before reporting new reading intent.
    if (!accepted) onApplied(committed.segment.window);
    if (committed.destination.tail && coversTail(committed)) {
      if (active && !reading.current.followsLatest) report(followLatest);
    } else if (active) {
      const saved = remember(scroll, committed);
      if (saved) report(saved);
      if (saved?.target && committed.continueAt)
        onLoadAdjacent?.(
          committed.segment.window,
          saved.target,
          readAheadCoverage(committed.continueAt),
        );
    }
    markTranscript("viewport-commit");
    if (active) markTranscriptPaint();
  }, [
    committed,
    surface,
    scroll,
    visible,
    active,
    onApplied,
    appliedWindow,
    validateViewport,
    report,
    position,
    followsLatest,
    align,
    props.children,
    props.drafts,
    measureBottom,
    measureHistory,
    positionLoadingRows,
    pendingEdge,
    loadingEdge,
    loadingExtent,
    onLoadAdjacent,
    spacerPosition,
  ]);

  const liveViewport = committed?.viewport;
  useLayoutEffect(() => {
    if (!liveViewport || !scroll || !interactive) return;
    liveViewport.setRoot(scroll);
    return () => liveViewport.setRoot(null);
  }, [liveViewport, scroll, interactive]);

  useLayoutEffect(() => {
    if (!scroll || !interactive || !committed) return;
    const body = committed.viewport.node?.firstElementChild;
    if (!body) return;
    const viewport = visibleTranscriptArea(scroll);
    let height = viewport.clientHeight;
    let width = viewport.clientWidth;
    const invalidate = () => {
      measuredHistory.clear();
      leaveSpacer(reading.current);
      measureHistory(committed);
      align(scroll, committed);
      measureBottom(scroll);
    };
    const observer = new ResizeObserver(() => {
      const gutter = `${scroll.offsetWidth - scroll.clientWidth}px`;
      const next = viewport.clientHeight;
      if (width !== viewport.clientWidth) invalidate();
      else {
        measureHistory(committed);
        if (!inSpacer) align(scroll, committed);
        measureBottom(scroll);
      }
      if (next > height) resize((version) => version + 1);
      height = next;
      width = viewport.clientWidth;
      // Keep the native scrollbar clear without invalidating inherited styles on every row.
      const fades = edgeFades.current;
      if (fades && fades.style.right !== gutter) fades.style.right = gutter;
    });
    observer.observe(body);
    observer.observe(viewport);
    // Measuring a shorter draft can clamp scrollTop before its animated margin
    // restores the viewport's old height. The field still resized on that frame.
    if (props.composerInput?.current) observer.observe(props.composerInput.current);
    if (questionTray.current) observer.observe(questionTray.current);
    document.fonts.addEventListener("loadingdone", invalidate);
    return () => {
      observer.disconnect();
      document.fonts.removeEventListener("loadingdone", invalidate);
    };
  }, [
    align,
    committed,
    inSpacer,
    interactive,
    leaveSpacer,
    measureBottom,
    measureHistory,
    measuredHistory,
    props.composerInput,
    scroll,
  ]);

  const extend = useCallback(
    (node: HTMLDivElement, surface: Surface) => {
      const {
        range,
        segment: { items, window },
      } = surface;
      if (inSpacer) return;
      const top = node.scrollTop - measuredHistory.before - extraSpace("before");
      const bottom =
        node.scrollHeight -
        node.clientHeight -
        node.scrollTop -
        measuredHistory.after -
        extraSpace("after");
      // Start network reads earlier without mounting extra DOM or changing selection growth.
      const lead = selectionDrag.current
        ? edgeMargin
        : props.extendedReadAhead
          ? Math.max(2000, 3 * node.clientHeight)
          : Math.max(edgeMargin, node.clientHeight);
      const before = range.start > 0 ? top < edgeMargin : window.hasBefore && top < lead;
      const after =
        range.end < items.length ? bottom < edgeMargin : window.hasAfter && bottom < lead;
      const direction =
        before && after
          ? (heading.current ?? (bottom < top ? "after" : "before"))
          : before
            ? "before"
            : after
              ? "after"
              : null;
      if (!direction) return;
      const next = growBlocks(items, range, direction, initialWorkBudget);
      if (next.start === range.start && next.end === range.end) {
        const dragging = selectionDrag.current && selectedRange(surface.viewport.node);
        const upgradingAdjacent = dragging && loadingAdjacent === direction;
        const reversingAtEdge =
          loadingAdjacent &&
          loadingAdjacent !== direction &&
          (direction === "before" ? top : bottom) <= 1;
        if (
          ((staging || loadingAdjacent) && !reversingAtEdge && !upgradingAdjacent) ||
          props.seekingLatest ||
          (window !== appliedWindow &&
            !(upgradingAdjacent && appliedSurface.current?.segment.window === window)) ||
          !onLoadAdjacent ||
          heading.current !== direction
        )
          return;
        if (
          protectedFromReplacement(surface.viewport.node) &&
          (!dragging || focusedForReplacement(surface.viewport.node))
        ) {
          blockedByInteraction.current = true;
          return;
        }
        const coverage = adjacentCoverage(range.end - range.start, direction, Boolean(dragging));
        if (!coverage) return;
        const edgeIndex = range.start;
        const edgeRow = dragging && findRow(surface.viewport.node, edgeIndex);
        const edgeItem = items[edgeIndex];
        const anchor =
          edgeRow && edgeItem
            ? captureReadingPoint(edgeRow, edgeItem, edgeRow.getBoundingClientRect().top).target
            : remember(node, surface)?.target;
        if (anchor) onLoadAdjacent(window, anchor, coverage);
        return;
      }
      const trim = trimRange(node, surface.viewport.node, items, next, direction);
      if (trim.start === range.start && trim.end === range.end) return;
      // Do not let a focused or selected row turn repeated growth into unbounded mounting.
      if (
        viewportWork(items, trim) > mountedWorkBudget &&
        (direction === "before" ? trim.end === range.end : trim.start === range.start) &&
        protectedRows(surface.viewport.node)
      ) {
        blockedByInteraction.current = true;
        return;
      }
      if (!reading.current.followsLatest)
        reading.current = remember(node, surface) ?? reading.current;
      setSurface((shown) => (shown === surface ? { ...surface, range: trim } : shown));
    },
    [
      appliedWindow,
      extraSpace,
      inSpacer,
      loadingAdjacent,
      measuredHistory,
      onLoadAdjacent,
      props.extendedReadAhead,
      props.seekingLatest,
      staging,
    ],
  );

  const scheduleGrowth = useCallback(
    (node: HTMLDivElement, surface: Surface) => {
      if (frame.current !== null) return;
      frame.current = requestAnimationFrame(() => {
        frame.current = null;
        extend(node, surface);
      });
    },
    [extend],
  );

  useLayoutEffect(() => {
    if (!scroll || !committed || !interactive) return;
    scheduleGrowth(scroll, committed);
    return () => {
      if (frame.current !== null) cancelAnimationFrame(frame.current);
      frame.current = null;
    };
  }, [committed, interactive, interactionVersion, layoutVersion, scheduleGrowth, scroll]);

  const updatePinnedWork = useCallback(
    (node: HTMLElement, surface: Surface) => {
      const pinned = workAtTop(node, surface, pinnedHeading.current);
      if (pinned === pinnedWork) return;
      const focused = node.ownerDocument.activeElement;
      const execution = focused instanceof HTMLElement && focused.dataset.workTrigger;
      if (
        execution &&
        node.contains(focused) &&
        (execution === pinnedWork?.row.entry.entry.executionId ||
          execution === pinned?.row.entry.entry.executionId)
      )
        workFocus.current = execution;
      setPinnedWork(pinned);
    },
    [pinnedWork],
  );

  useLayoutEffect(() => {
    if (scroll && committed && interactive) updatePinnedWork(scroll, committed);
    else setPinnedWork(null);
  }, [scroll, committed, interactive, layoutVersion, updatePinnedWork]);

  useLayoutEffect(() => {
    const execution = workFocus.current;
    if (!execution || !scroll) return;
    // Wait for the actual handoff, not the window commit that schedules it.
    workFocus.current = null;
    const host = pinnedHeading.current ?? appliedSurface.current?.viewport.node;
    const trigger = host?.querySelector<HTMLButtonElement>(
      `[data-work-trigger="${CSS.escape(execution)}"]`,
    );
    const inView =
      trigger && trigger.getBoundingClientRect().bottom > scroll.getBoundingClientRect().top;
    (inView ? trigger : scroll).focus({ preventScroll: true });
  }, [pinnedWork, scroll]);

  function onScroll(node: HTMLDivElement, surface: Surface) {
    if (!interactive || appliedSurface.current?.segment.window !== surface.segment.window) return;
    let top = node.scrollTop;
    const maximumTop = node.scrollHeight - node.clientHeight;
    setAtBottom(maximumTop - top <= scrollRoundingTolerance);
    const previous = lastTop.current;
    lastTop.current = top;
    const program = programmatic.current;
    programmatic.current = null;
    if ((program !== null && Math.abs(top - program) < 1) || top === previous) return;
    if (props.seekingLatest) return;
    // A growing port or shrinking tail can clamp native scrollTop before resize
    // alignment runs. Only movement away from that bound is a reading gesture.
    if (previous > maximumTop && Math.abs(top - maximumTop) < 1) return;
    const direction = top < previous ? "before" : "after";
    heading.current = direction;
    // A touch fling keeps scrolling long after the last touchmove. Don't
    // mistake its momentum over measured history for a scrollbar jump.
    const input = gesture.current;
    const now = performance.now();
    const continuing = input?.direction === direction && input.until > now;
    if (continuing) input.until = now + gestureGapMs;
    const before = extraSpace("before");
    const after = extraSpace("after");
    const first = before + measuredHistory.before;
    const last = maximumTop - after - measuredHistory.after;
    // On reversal, real text can reappear above a measured gap. Anchor the
    // seek to that text unless we already have the next rows to mount locally.
    const partialGap =
      inSpacer &&
      top > last + scrollRoundingTolerance &&
      surface.range.end === surface.segment.items.length;
    const wanted =
      top < before
        ? null
        : (measuredHistory.positionAt(top - before, node.scrollHeight - before - after) ??
          (partialGap ? remember(node, surface) : null));
    if (
      props.historyUnavailable ||
      (selectionDrag.current && selectedRange(surface.viewport.node))
    ) {
      // Neither a failed read nor an active selection can fill a gap. If a
      // selection started with placeholders in view, keep its rows still.
      const limit = direction === "before" ? Math.min(previous, first) : Math.max(previous, last);
      if (direction === "before" ? top < limit : top > limit) {
        programScroll(node, limit);
        top = node.scrollTop;
        if (props.historyUnavailable && top === previous) return;
      }
    } else if (wanted) {
      const placeholder = edgePlaceholder.current;
      const withinPage =
        placeholder &&
        (placeholder.dataset.edge === "before"
          ? first - top > 0 && first - top <= placeholder.offsetHeight + 1
          : top - last > 0 && top - last <= placeholder.offsetHeight + 1);
      const overlaps = top + node.clientHeight > first && top < last + node.clientHeight;
      if (inSpacer || !continuing || (!overlaps && !withinPage)) {
        if (protectedFromReplacement(surface.viewport.node) || props.beforeNavigate?.() === false) {
          align(node, surface);
          return;
        }
        // A reversal can still be inside the same gap. Use the measured
        // position, not the direction of the last scroll, to place its rows.
        setSpacerSeek({ position: wanted, edge: top < first ? "before" : "after" });
        return;
      }
    }
    positionLoadingRows(node, Math.abs(top - previous));
    const saved = remember(node, surface);
    // Cancel a far seek if the reader returns to the mounted rows before it applies.
    if (spacerPosition) leaveSpacer(saved ?? reading.current);
    updatePinnedWork(node, surface);
    const nearLatest = coversTail(surface) && maximumTop - top <= 24;
    if (nearLatest && direction === "after" && !selectionDrag.current) report(followLatest);
    else if (saved) report(saved);
    scheduleGrowth(node, surface);
  }

  const atLoadedEdge = useCallback(
    (node: HTMLDivElement, direction: Direction, explicit = false) => {
      if (!interactive || !committed) return;
      const dragging = selectionDrag.current && selectedRange(committed.viewport.node);
      const limit = extraSpace(direction) + (dragging ? measuredHistory[direction] : 0);
      const distance =
        direction === "before"
          ? node.scrollTop
          : node.scrollHeight - node.clientHeight - node.scrollTop;
      const clamped = distance <= limit + 1;
      // Native scrolling emits no scroll event when the port is already clamped.
      if (!clamped) return;
      if (
        explicit &&
        direction === "after" &&
        !selectionDrag.current &&
        !props.seekingLatest &&
        !inSpacer &&
        appliedSurface.current === committed &&
        coversTail(committed) &&
        node.scrollHeight - node.clientHeight - node.scrollTop <= scrollRoundingTolerance &&
        !reading.current.followsLatest
      )
        report(followLatest);
      heading.current = direction;
      if (
        direction === "before" &&
        reading.current.followsLatest &&
        (committed.range.start > 0 || committed.segment.window.hasBefore)
      ) {
        const saved = remember(node, committed);
        if (saved) report(saved);
      }
      scheduleGrowth(node, committed);
    },
    [
      committed,
      extraSpace,
      inSpacer,
      interactive,
      measuredHistory,
      props.seekingLatest,
      report,
      scheduleGrowth,
    ],
  );

  useEffect(() => {
    if (!scroll || !interactive) return;
    const doc = scroll.ownerDocument;
    const down = (event: MouseEvent) => {
      gesture.current = null;
      const target = event.target;
      if (
        event.button === 0 &&
        target instanceof Element &&
        !target.closest("button, a, input, textarea, select, [contenteditable]") &&
        appliedSurface.current?.viewport.node?.contains(target)
      ) {
        selectionDrag.current = { y: event.clientY };
        setDraggingSelection(true);
      }
    };
    const move = (event: MouseEvent) => {
      if (!selectionDrag.current) return;
      if (!(event.buttons & 1)) finish();
      else selectionDrag.current.y = event.clientY;
    };
    const finish = () => {
      if (!selectionDrag.current) return;
      selectionDrag.current = null;
      setDraggingSelection(false);
      if (blockedByInteraction.current) {
        blockedByInteraction.current = false;
        setInteractionVersion((version) => version + 1);
      }
    };
    scroll.addEventListener("mousedown", down);
    doc.addEventListener("mousemove", move);
    doc.addEventListener("mouseup", finish);
    doc.addEventListener("pointercancel", finish);
    doc.addEventListener("dragstart", finish);
    doc.defaultView?.addEventListener("blur", finish);
    return () => {
      scroll.removeEventListener("mousedown", down);
      doc.removeEventListener("mousemove", move);
      doc.removeEventListener("mouseup", finish);
      doc.removeEventListener("pointercancel", finish);
      doc.removeEventListener("dragstart", finish);
      doc.defaultView?.removeEventListener("blur", finish);
      selectionDrag.current = null;
      setDraggingSelection(false);
    };
  }, [interactive, scroll]);

  useEffect(() => {
    if (!scroll || !interactive || !draggingSelection) return;
    const timer = setInterval(() => {
      const drag = selectionDrag.current;
      if (!drag || !selectedRange(appliedSurface.current?.viewport.node ?? null)) return;
      const bounds = scroll.getBoundingClientRect();
      if (drag.y < bounds.top) atLoadedEdge(scroll, "before");
      else if (drag.y > bounds.bottom) atLoadedEdge(scroll, "after");
    }, 80);
    return () => clearInterval(timer);
  }, [atLoadedEdge, draggingSelection, interactive, scroll]);

  useEffect(() => {
    if (!scroll || !interactive) return;
    const scrollGesture = (event: Event, direction: Direction) => {
      if (event.defaultPrevented) return;
      // Only treat the gesture as transcript input when no inner scroll container
      // can consume it or stop it from chaining to the transcript.
      for (const target of event.composedPath()) {
        if (target === scroll) break;
        if (!(target instanceof HTMLElement)) continue;
        const style = getComputedStyle(target);
        if (!/^(auto|scroll|hidden|overlay)$/.test(style.overflowY)) continue;
        const maximum = target.scrollHeight - target.clientHeight;
        if (
          (style.overflowY !== "hidden" &&
            (direction === "after"
              ? target.scrollTop < maximum - scrollRoundingTolerance
              : target.scrollTop > scrollRoundingTolerance)) ||
          style.overscrollBehaviorY !== "auto"
        )
          return;
      }
      gesture.current = { direction, until: performance.now() + gestureGapMs };
      atLoadedEdge(scroll, direction, true);
    };
    const wheel = (event: WheelEvent) => {
      if (event.deltaY && !event.ctrlKey && !event.shiftKey)
        scrollGesture(event, event.deltaY < 0 ? "before" : "after");
    };
    let touchY: number | undefined;
    const touch = (event: TouchEvent) => {
      const y = event.touches.length === 1 ? event.touches[0]?.clientY : undefined;
      if (
        event.type === "touchmove" &&
        y !== undefined &&
        touchY !== undefined &&
        Math.abs(y - touchY) > 4
      )
        scrollGesture(event, y > touchY ? "before" : "after");
      touchY = y;
    };
    scroll.addEventListener("wheel", wheel, { passive: true });
    scroll.addEventListener("touchstart", touch, { passive: true });
    scroll.addEventListener("touchmove", touch, { passive: true });
    return () => {
      scroll.removeEventListener("wheel", wheel);
      scroll.removeEventListener("touchstart", touch);
      scroll.removeEventListener("touchmove", touch);
    };
  }, [atLoadedEdge, interactive, scroll]);

  function seekLatest(event: TargetedMouseEvent<HTMLButtonElement>) {
    if (props.beforeNavigate?.() === false) return;
    if (scroll && event.currentTarget === scroll.ownerDocument.activeElement)
      scroll.focus({ preventScroll: true });
    heading.current = null;
    requestedSpacer.current = null;
    setSpacerSeek(null);
    jumpRequested.current = !!committed && !coversTail(committed) && !props.seekingLatest;
    onSeek(latest);
    report(followLatest);
    if (scroll && committed && coversTail(committed)) {
      programScroll(scroll, scroll.scrollHeight - scroll.clientHeight);
      measureBottom(scroll);
    }
  }

  const attachJumpButton = useCallback(
    (button: HTMLButtonElement | null) => {
      if (!button || !scroll) return;
      return () => {
        if (scroll.isConnected && !scroll.inert && button === button.ownerDocument.activeElement)
          scroll.focus({ preventScroll: true });
      };
    },
    [scroll],
  );
  const shown = committed?.segment.window;
  // Alignment will settle temporary gaps for followers; a detached reader can
  // already be at the true tail without resuming follow (for example, after resize).
  const jump =
    interactive && committed && (!coversTail(committed) || (!followsLatest && !atBottom));

  const showQuestionBadge = hasQuestion && !questionVisible;

  function renderSurface(surface: Surface, pending: boolean) {
    const { segment: content, range } = surface;
    const startsHistory = !content.window.hasBefore && range.start === 0;
    const endsHistory = coversTail(surface);
    const rowActive = interactive && !pending;
    // Paint only within the outgoing window's measured padding. The replacement
    // must be measured and aligned without borrowing that scroll extent.
    const spacerEdge =
      rowActive && !props.historyUnavailable && surface === appliedSurface.current
        ? measuredEdge
        : undefined;
    const surfaceDrafts = pending ? (stagedDrafts ?? drafts) : drafts;
    const tail =
      endsHistory && surfaceDrafts?.length
        ? tailDrafts(
            surfaceDrafts,
            content.window.rows.map(({ entry }) => entry),
          )
        : null;
    return (
      <div
        key={surface.key}
        class={pending ? "transcript-surface transcript-stage" : "transcript-surface"}
        ref={surface.viewport.attach}
        data-transcript-staging={pending ? "" : undefined}
        data-loading-edge={pending ? undefined : (loadingEdge ?? undefined)}
        style={{ "--loading-extent": loadingExtent ? `${loadingExtent}px` : undefined }}
        aria-hidden={pending || !active || undefined}
        inert={pending || !active}
      >
        <div
          class="transcript-messages"
          style={{
            paddingTop: startsHistory ? undefined : 0,
            paddingBottom: endsHistory ? undefined : 0,
          }}
        >
          <ToolHandoffBoundary
            viewport={surface.viewport}
            drafts={tail?.pending.map(({ draft }) => draft.entryId) ?? []}
            items={content.items}
          >
            <MessageEditingContext.Provider value={rowActive ? editing : pausedEditing}>
              <LiveExecutionContext.Provider value={props.liveExecutionId ?? null}>
                <TranscriptRows
                  window={content.window}
                  drafts={endsHistory ? surfaceDrafts : undefined}
                  items={content.items}
                  range={range}
                  editTarget={
                    editing?.draft?.status === "loading" ? undefined : editing?.draft?.target
                  }
                  client={client}
                  sessionId={sessionId}
                  viewport={surface.viewport}
                  onToggleFold={props.onToggleFold && toggleInlineWork}
                  pinnedWork={!pending ? pinnedWork?.row.entry.entry.executionId : undefined}
                  batchContinuesFrom={tail?.continuesFrom}
                  responseStatusContext={props.responseStatusContext}
                />
              </LiveExecutionContext.Provider>
            </MessageEditingContext.Provider>
            {endsHistory && (
              <TranscriptTail
                window={content.window}
                pendingDrafts={tail?.pending}
                renderPrepass={props.renderPrepass}
                emptyState={props.emptyState}
                viewport={surface.viewport}
              />
            )}
            {endsHistory && rowActive && (
              <RunActivityLine
                phase={tail?.pending.length ? null : (props.activity ?? null)}
                executionId={props.liveExecutionId}
                items={content.items}
                start={range.start}
              />
            )}
            {endsHistory && props.children && (
              <TailSection name="status">{props.children}</TailSection>
            )}
          </ToolHandoffBoundary>
          {!pending && loadingEdge && (
            <TranscriptSkeleton edge={loadingEdge} host={edgePlaceholder} />
          )}
          {spacerEdge && (
            <TranscriptSkeleton
              edge={spacerEdge}
              host={spacerPlaceholder}
              measuredHeight={measuredHistory[spacerEdge]}
            />
          )}
        </div>
      </div>
    );
  }

  function toggleInlineWork(entry: TranscriptEntryRef, offset: number) {
    if (props.beforeNavigate?.() === false) return;
    requestedSpacer.current = null;
    setSpacerSeek(null);
    // Seek from the top of the visible conversation, not from a disclosure below it.
    // The new window spends its bounded lookahead after the seek anchor.
    const position = offset > 0 && scroll && committed ? remember(scroll, committed) : null;
    props.onToggleFold?.(entry, offset, position ?? undefined);
  }

  return (
    <>
      <div class="transcript-area transcript-viewport">
        {active && props.notice}
        <div
          class={`transcript transcript-scrollport${shown?.state.entryCount === 0 && !props.renderPrepass ? " transcript-empty" : ""}`}
          ref={setScroll}
          data-transcript={committed ? "" : undefined}
          data-transcript-position-version={committed?.segment.window.state.positionVersion}
          role={committed ? "region" : undefined}
          aria-label={committed ? "Conversation" : undefined}
          aria-hidden={!active || undefined}
          inert={!active}
          tabIndex={active && committed ? 0 : -1}
          onScroll={(event) => {
            if (committed) onScroll(event.currentTarget, committed);
          }}
          onKeyDown={(event) => {
            const port = event.currentTarget;
            if (event.altKey || event.ctrlKey || event.metaKey) return;
            if (event.key === "Tab" && pinnedHeading.current?.contains(event.target as Node)) {
              // Start native Tab navigation at the disclosure's place in reading order,
              // not at the beginning of the scrollport where the sticky copy lives.
              committed?.viewport.node
                ?.querySelector("[data-work-placeholder]")
                ?.parentElement?.focus({ preventScroll: true });
            }
            if (event.target !== port) return;
            if (event.key === "Home" || event.key === "End") {
              gesture.current = null;
              const before = event.key === "Home";
              // Resolve the current native bound in one step. A smooth keyboard
              // animation cannot be retargeted when an adjacent page changes it.
              event.preventDefault();
              atLoadedEdge(port, before ? "before" : "after", true);
              port.scrollTo({
                top: before
                  ? extraSpace("before")
                  : port.scrollHeight - port.clientHeight - extraSpace("after"),
                behavior: "instant",
              });
            } else if (
              ["PageUp", "ArrowUp"].includes(event.key) ||
              (event.key === " " && event.shiftKey)
            ) {
              atLoadedEdge(port, "before");
            } else if (["PageDown", "ArrowDown", " "].includes(event.key)) {
              atLoadedEdge(port, "after", true);
            }
          }}
        >
          {interactive && pinnedWork?.row.fold && props.onToggleFold && (
            <div class="transcript-pinned-work">
              <div class="transcript-work-heading" ref={pinnedHeading}>
                <WorkDisclosure
                  executionId={pinnedWork.row.entry.entry.executionId}
                  workingMs={pinnedWork.row.fold.workingMs}
                  open
                  onToggle={() => toggleInlineWork(pinnedWork.row.entry.entry, 0)}
                />
              </div>
            </div>
          )}
          <ToolRowInteractionsProvider
            key={sessionId}
            client={client}
            sessionId={sessionId}
            historyRevision={shown?.state.historyRevision ?? null}
            root={scroll}
            enabled={interactive}
          >
            <div ref={followRange}>
              <div class="transcript-presentation">
                {interactive && !committed && !props.historyUnavailable && <TranscriptSkeleton />}
                {[
                  committed && renderSurface(committed, false),
                  staging && renderSurface(staging, true),
                ]}
                {/* Keep one live question editor across staged swaps and trips through history. */}
                {active && props.questions && (
                  <UserQuestions
                    key={props.questions.sessionId}
                    {...props.questions}
                    viewport={committed?.viewport}
                    trayRef={questionTray}
                    followPort={streamingSurface ? scroll : null}
                    releasePreview={releaseQuestionPreview}
                    onQuestionAvailability={updateQuestionAvailability}
                    hidden={!!committed && !coversTail(committed)}
                  />
                )}
              </div>
            </div>
          </ToolRowInteractionsProvider>
        </div>
        <div class="transcript-edge-fades" ref={edgeFades} aria-hidden="true" />
        {!committed && !staging && props.children}
        {jump && (
          <button
            type="button"
            class="icon-button jump-latest"
            aria-label="Jump to latest"
            aria-description={showQuestionBadge ? "Answer needed" : undefined}
            ref={attachJumpButton}
            onClick={seekLatest}
          >
            <Icon name="arrow-down" />
            {showQuestionBadge && (
              <span class="jump-question-badge" aria-hidden="true">
                ?
              </span>
            )}
          </button>
        )}
      </div>
    </>
  );
}

function TranscriptSkeleton({
  edge,
  host,
  measuredHeight,
}: {
  edge?: Direction;
  host?: RefObject<HTMLDivElement | null>;
  measuredHeight?: number;
}) {
  const label =
    edge === "before"
      ? "Loading older messages"
      : edge === "after"
        ? "Loading newer messages"
        : "Loading history";
  return (
    <div
      class="transcript-skeleton"
      ref={host ?? null}
      data-edge={edge}
      style={measuredHeight === undefined ? undefined : { height: `${measuredHeight}px` }}
      role="status"
      aria-label={label}
    >
      {Array.from({ length: edge ? 12 : 6 }, (_, turn) => (
        <div key={turn} aria-hidden="true">
          <div class="transcript-skeleton-user" />
          <span />
          <span />
          <span />
          <span />
          {turn % 2 === 1 && <span />}
        </div>
      ))}
    </div>
  );
}

function coversReadingPosition(surface: Surface, scroll: HTMLElement) {
  const body = surface.viewport.node?.firstElementChild;
  if (!body) return false;
  const bounds = body.getBoundingClientRect();
  const height = visibleTranscriptArea(scroll).clientHeight;
  if (surface.destination.tail) return bounds.height >= height;
  const row = findRow(surface.viewport.node, surface.destination.index);
  if (!row) return false;
  const { need, adjacent } = measureCoverage(surface, body, bounds, row, height);
  return !need && !adjacent;
}

function measureCoverage(
  { segment, range, destination }: Surface,
  body: Element,
  bounds: DOMRect,
  row: HTMLElement | null,
  viewportHeight: number,
) {
  const point =
    row && !destination.tail
      ? anchorPoint(row, destination.anchor) - bounds.top - destination.offset
      : 0;
  const contentHeight = bounds.height;
  const padding = getComputedStyle(body);
  const paddingTop = parseFloat(padding?.paddingTop ?? "0");
  const paddingBottom = parseFloat(padding?.paddingBottom ?? "0");
  const coverage = viewportCoverage({
    range,
    count: segment.items.length,
    point,
    contentHeight,
    viewportHeight,
    tail: destination.tail,
    hasBefore: segment.window.hasBefore,
    hasAfter: segment.window.hasAfter,
    paddingTop,
    paddingBottom,
  });
  return { ...coverage, point, height: contentHeight - paddingTop - paddingBottom };
}

function measuredUnderfill(
  direction: Direction,
  destination: Destination,
  range: BlockRange,
  deficit: number,
  contentHeight: number,
): TranscriptUnderfill {
  return {
    direction,
    placement: {
      target: destination.anchor,
      viewportOffset: destination.offset,
      followsLatest: destination.tail,
    },
    extraBlocks: Math.ceil((deficit * (range.end - range.start)) / Math.max(1, contentHeight)),
    beforeBlocks: Math.max(0, destination.index - range.start),
  };
}

const viewportTasks = new Map<number, () => void>();
let viewportChannel: MessageChannel | undefined;
let taskId = 0;

// Yield between hidden layout tasks without paying a frame or nested timer delay.
function nextViewportSlice(work: () => void): () => void {
  if (!viewportChannel) {
    viewportChannel = new MessageChannel();
    viewportChannel.port1.onmessage = ({ data }: MessageEvent<number>) => {
      const work = viewportTasks.get(data);
      viewportTasks.delete(data);
      work?.();
    };
  }
  const task = ++taskId;
  viewportTasks.set(task, work);
  viewportChannel.port2.postMessage(task);
  return () => viewportTasks.delete(task);
}

function newSurface(
  key: number,
  segment: Segment,
  target: TranscriptTarget | null,
  destination: Destination,
  preferCanonical: boolean,
): Surface {
  return {
    key,
    viewport: new ViewportActivity(),
    segment,
    target,
    destination,
    preferCanonical,
    range: recentRange(segment.window, destination) || initialRange(segment, destination),
  };
}

function initialRange(segment: Segment, destination: Destination): BlockRange {
  if (!segment.items.length) return { start: 0, end: 0 };
  const index = Math.max(0, destination.index);
  const edge = destination.tail ? index + 1 : index;
  return growBlocks(
    segment.items,
    { start: edge, end: edge },
    destination.tail ? "before" : "after",
    initialWorkBudget,
  );
}

// A seed is only a mounting hint; even the same board and position remeasure at
// the candidate's real width and height before the workspace can reveal it.
const recentRanges = new WeakMap<
  TranscriptWindow,
  { destination: Destination; range: BlockRange; viewport: string }
>();

function browserGeometry(): string {
  return `${globalThis.innerWidth}:${globalThis.innerHeight}:${globalThis.devicePixelRatio}`;
}

function rememberRange(window: TranscriptWindow, destination: Destination, range: BlockRange) {
  recentRanges.set(window, { destination, range, viewport: browserGeometry() });
}

function recentRange(window: TranscriptWindow, destination: Destination): BlockRange | null {
  const seed = recentRanges.get(window);
  return seed &&
    seed.viewport === browserGeometry() &&
    seed.destination.index === destination.index &&
    seed.destination.tail === destination.tail &&
    seed.destination.offset === destination.offset &&
    sameTarget(seed.destination.anchor, destination.anchor)
    ? seed.range
    : null;
}

function workAtTop(node: HTMLElement, surface: Surface, heading: HTMLElement | null) {
  const { items, window } = surface.segment;
  if (!window.openWork?.size) return null;
  const top = node.getBoundingClientRect().top;
  const rows = rowsIn(surface.viewport.node);
  const first = rows.find((row) => row.getBoundingClientRect().bottom > top);
  if (!first || first.getBoundingClientRect().top > top) return null;
  const order = items[Number(first.dataset.transcriptIndex)]!.row.entryOrder;
  // A steering message inside the interval has no fold of its own. Prefer the
  // opener, or the first available work row when the window starts mid-run.
  const work = items.find(
    ({ row }) =>
      row.fold &&
      row.fold.firstOrder <= order &&
      order < row.fold.answerOrder &&
      row.entryOrder < row.fold.answerOrder,
  );
  const fold = work?.row.fold;
  if (!work || !fold || !window.openWork.has(work.row.entry.entry.executionId)) return null;

  // Slide out under the top edge without changing any measured row heights.
  if (heading) {
    const answer = rows.find(
      (row) => items[Number(row.dataset.transcriptIndex)]!.row.entryOrder >= fold.answerOrder,
    );
    const offset = answer
      ? Math.min(0, answer.getBoundingClientRect().top - top - heading.offsetHeight)
      : 0;
    heading.style.translate = offset ? `0 ${offset}px` : "";
  }
  return work;
}

function rowsIn(node: HTMLElement | null): HTMLElement[] {
  return node ? [...node.querySelectorAll<HTMLElement>("[data-transcript-index]")] : [];
}

function findRow(node: HTMLElement | null, index: number): HTMLElement | null {
  return node && index >= 0
    ? node.querySelector<HTMLElement>(`[data-transcript-index="${index}"]`)
    : null;
}

function coversTail({ range, segment }: Surface): boolean {
  return !segment.window.hasAfter && range.end === segment.items.length;
}

function mountedItems({ segment, range }: Surface) {
  return segment.items.slice(range.start, range.end);
}

function compatibleHistory(previous: Surface, next: Surface): boolean {
  const before = previous.segment.window;
  const after = next.segment.window;
  return (
    before.state.sessionId === after.state.sessionId &&
    before.state.historyRevision === after.state.historyRevision &&
    before.formatterVersion === after.formatterVersion &&
    before.openWork === after.openWork
  );
}

function continuesMountedTail(previous: Surface, next: Surface): boolean {
  if (
    !previous.destination.tail ||
    !next.destination.tail ||
    !coversTail(previous) ||
    !coversTail(next) ||
    !sameTarget(previous.target, next.target)
  )
    return false;
  const tail = previous.segment.items[previous.range.end - 1]?.block;
  if (!tail) return false;
  for (let index = next.range.start; index < next.range.end; index++) {
    const candidate = next.segment.items[index]!.block;
    if (candidate.id === tail.id) return candidate.kind === tail.kind;
  }
  return false;
}

function selectedRange(node: HTMLElement | null): Range | null {
  const selection = node?.ownerDocument.getSelection();
  if (!node || !selection || selection.isCollapsed || !selection.rangeCount) return null;
  const range = selection.getRangeAt(0);
  return range.intersectsNode(node) ? range : null;
}

function protectedRows(body: HTMLElement | null | undefined): boolean {
  return Boolean(body && (body.contains(body.ownerDocument.activeElement) || selectedRange(body)));
}

function focusedForReplacement(body: HTMLElement | null | undefined): boolean {
  const focused = body?.ownerDocument.activeElement;
  return Boolean(body && body.contains(focused ?? null) && focused?.matches(":focus-visible"));
}

function protectedFromReplacement(body: HTMLElement | null | undefined): boolean {
  return Boolean(selectedRange(body ?? null) || focusedForReplacement(body));
}

function trimRange(
  node: HTMLElement,
  body: HTMLElement | null,
  items: readonly TranscriptItem[],
  range: BlockRange,
  grow: Direction,
): BlockRange {
  if (viewportWork(items, range) <= mountedWorkBudget) return range;
  const viewport = visibleTranscriptArea(node).getBoundingClientRect();
  const focused = node.ownerDocument.activeElement;
  const selected = selectedRange(body);
  let { start, end } = range;
  const rows = rowsIn(body);
  if (grow === "before") rows.reverse();
  for (const row of rows) {
    const rect = row.getBoundingClientRect();
    if (
      row.contains(focused) ||
      selected?.intersectsNode(row) ||
      (grow === "before"
        ? rect.top < viewport.bottom + edgeMargin
        : rect.bottom > viewport.top - edgeMargin)
    )
      break;
    const index = Number(row.dataset.transcriptIndex);
    if (grow === "before") end = index;
    else start = index + 1;
    if (viewportWork(items, { start, end }) <= mountedWorkBudget) break;
  }
  return { start, end };
}

interface FocusPoint {
  readonly element: Element;
  readonly block: string;
  readonly control: number;
}

const focusControls = "button, a[href], input, textarea, [tabindex]";

function focusPoint(scroll: HTMLElement): FocusPoint | null {
  const focused = scroll.ownerDocument.activeElement;
  // The port survives a surface swap; only a replaced row needs focus restored.
  if (!focused || focused === scroll || !scroll.contains(focused)) return null;
  const row = focused.closest<HTMLElement>("[data-transcript-block]");
  const block = row?.dataset.transcriptBlock;
  const control = row ? [...row.querySelectorAll(focusControls)].indexOf(focused) : -1;
  return block && control >= 0 ? { element: focused, block, control } : null;
}

function restoreSurfaceFocus(scroll: HTMLElement, body: HTMLElement | null, point: FocusPoint) {
  if (scroll.ownerDocument.activeElement === point.element) return;
  const row = rowsIn(body).find((element) => element.dataset.transcriptBlock === point.block);
  const control = row ? row.querySelectorAll<HTMLElement>(focusControls)[point.control] : null;
  (control ?? scroll).focus({ preventScroll: true });
}

import type { ComponentChildren, RefObject } from "preact";
import {
  useCallback,
  useContext,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from "preact/hooks";
import { IconButton } from "../../controls/IconButton.tsx";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptUnderfill } from "../../sessions/transcript/TranscriptSync.ts";
import type { ToolDraft } from "../../sessions/SessionEvents.ts";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";
import {
  markTranscript,
  markTranscriptPaint,
  measureTranscriptTiming,
} from "../../sessions/transcript/TranscriptTiming.ts";
import { followLatest } from "../../sessions/transcript/TranscriptPosition.ts";
import { samePosition } from "../../sessions/transcript/TranscriptBoardCoverage.ts";
import type {
  TranscriptAnchor,
  TranscriptPosition,
  TranscriptTarget,
  TranscriptWindow,
} from "../../sessions/transcript/TranscriptProtocol.ts";
import { MessageEditingContext } from "../message-editing/EditableMessage.tsx";
import type { ResponseStatusContext } from "../prepass/PrepassRows.tsx";
import type { RenderPrepass } from "./RenderPrepass.ts";
import { ToolRowInteractionsProvider } from "./tool-calls/ToolRowInteractions.tsx";
import { WorkDisclosure } from "./WorkDisclosure.tsx";
import {
  anchorIndex,
  destinationFor,
  growBlocks,
  transcriptItems,
  reusableBlockRange,
  sameTarget,
  stageSliceMs,
  viewportCoverage,
  viewportSlice,
  viewportWork,
  type BlockRange,
  type Destination,
  type Direction,
  type TranscriptItem,
} from "./TranscriptLayout.ts";
import {
  placeScrollContent,
  scrollContentTop,
  scrollEstimate,
  scrollFraction,
  visibleTranscriptArea,
  type ScrollGeometry,
} from "./TranscriptScrollGeometry.ts";
import { anchorPoint, captureReadingPoint } from "./SourceGeometry.ts";
import { TranscriptRows } from "./TranscriptRows.tsx";
import { ViewportActivity } from "./ViewportActivity.ts";
import { TranscriptTail } from "./TranscriptTail.tsx";
import "./transcript.css";

export interface TranscriptViewportProps {
  client: SessionClient;
  sessionId: string;
  window: TranscriptWindow | null;
  target: TranscriptTarget | null;
  position: TranscriptPosition | undefined;
  readPosition?: () => TranscriptPosition;
  placement?: TranscriptPosition | undefined;
  // A prepared pane must be laid out at its final width even while inactive.
  active: boolean;
  seekingLatest?: boolean | undefined;
  readPendingSeek?: () => TranscriptTarget | null;
  beforeNavigate?: (() => boolean) | undefined;
  onPositionChange: (position: TranscriptPosition) => void;
  onSeek: (target: TranscriptTarget) => void;
  onLoadAdjacent?: (
    window: TranscriptWindow,
    anchor: TranscriptAnchor,
    mountedBlocks: number,
  ) => void;
  onApplied: (window: TranscriptWindow) => void;
  appliedWindow?: TranscriptWindow | null | undefined;
  validateViewport: (window: TranscriptWindow) => boolean;
  onIncomplete: (window: TranscriptWindow, underfill?: TranscriptUnderfill) => void;
  emptyState?: ComponentChildren;
  // Seek/read failures must remain visible while reading away from the durable tail.
  notice?: ComponentChildren;
  bottomDock?: RefObject<HTMLDivElement | null>;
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
}

const initialWorkBudget = 96;
const mountedWorkBudget = 1050;
const edgeMargin = 160;
const latest: TranscriptTarget = { kind: "tail" };

export function TranscriptViewport(props: TranscriptViewportProps) {
  const {
    window,
    target,
    position,
    readPosition,
    readPendingSeek,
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
  const editing = useContext(MessageEditingContext);
  const pausedEditing = useMemo(
    () => (editing?.active ? { ...editing, active: false } : editing),
    [editing],
  );
  const tailDraftsChanged =
    stagedDrafts !== undefined &&
    stagedDrafts !== drafts &&
    Boolean(stagedDrafts.length || drafts?.length);
  const segment = useMemo<Segment | null>(
    () => window && { window, items: transcriptItems(window) },
    [window],
  );
  const area = useRef<HTMLDivElement>(null);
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
  const canvas = useRef<HTMLDivElement>(null);
  const geometry = useRef<ScrollGeometry | null>(null);
  const estimatedSurface = useRef(0);
  const alignAfterMotion = useRef(false);
  const placed = useRef<Surface | null>(null);
  const [pinnedWork, setPinnedWork] = useState<TranscriptItem | null>(null);
  const workFocus = useRef<string | null>(null);
  const programmatic = useRef<number | null>(null);
  const lastTop = useRef(0);
  const portOrigin = useRef<{ key: number; top: number } | null>(null);
  const motion = useRef({ direction: null as Direction | null, through: 0 });
  const scrollbarPointer = useRef<number | null>(null);
  const frame = useRef(0);
  const cancelOverscan = useRef<(() => void) | null>(null);
  const markedStage = useRef(0);
  const nativeSeek = useRef<{ target: TranscriptTarget; top: number } | null>(null);
  const nativeSeekTop = useCallback(() => {
    const request = nativeSeek.current;
    if (request && sameTarget(readPendingSeek?.() ?? null, request.target)) return request.top;
    nativeSeek.current = null;
    return null;
  }, [readPendingSeek]);
  const restoreFocus = useRef<FocusPoint | null>(null);
  // A seek can supersede a measured candidate before its promotion renders.
  const committed =
    surface &&
    appliedWindow !== surface.segment.window &&
    appliedSurface.current?.segment.window !== surface.segment.window &&
    validateViewport(surface.segment.window) === false
      ? appliedSurface.current
      : surface;
  const [scroll, setScroll] = useState<HTMLDivElement | null>(null);
  const interactive = active && visible;
  const { bottomDock } = props;

  useLayoutEffect(() => {
    const host = area.current;
    const tray = bottomDock?.current;
    if (!active || !scroll || !host || !tray) return;
    return extendPortToDock(scroll, host, tray);
  }, [active, bottomDock, scroll]);

  useEffect(() => {
    const update = () => setVisible(!document.hidden);
    document.addEventListener("visibilitychange", update);
    return () => {
      document.removeEventListener("visibilitychange", update);
    };
  }, []);

  const seekNative = useCallback(
    (top: number, limit: number) => {
      const next =
        top >= limit - 1 ? latest : ({ kind: "fraction", fraction: top / limit } as const);
      nativeSeek.current = { target: next, top };
      onSeek(next);
    },
    [onSeek],
  );

  useLayoutEffect(() => {
    if (!segment || segment === committed?.segment) {
      if (staging) setStaging(null);
      return;
    }
    if (segment === staging?.segment || !visible || validateViewport(segment.window) === false)
      return;
    const preferCanonical =
      !placement &&
      target?.kind === "fraction" &&
      (!sameTarget(committed?.target ?? null, target) ||
        sameTarget(readPendingSeek?.() ?? null, target));
    const destination = destinationFor(
      segment.items,
      segment.window,
      target,
      reading.current,
      preferCanonical,
      placement,
    );
    if (
      committed &&
      !preferCanonical &&
      sameTarget(committed.target, target) &&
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
          return;
        }
      }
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
    readPendingSeek,
    visible,
    validateViewport,
    tailDraftsChanged,
  ]);

  useLayoutEffect(() => {
    if (
      !staging ||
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
      reading.current,
      staging.preferCanonical,
      placement,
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
    const point =
      row && !destination.tail
        ? anchorPoint(row, destination.anchor) - bounds.top - destination.offset
        : 0;
    const contentHeight = bounds.height;
    const cold = !committed;
    const padding = getComputedStyle(body);
    const paddingTop = parseFloat(padding?.paddingTop ?? "0");
    const paddingBottom = parseFloat(padding?.paddingBottom ?? "0");
    const { need, adjacent, deficit } = viewportCoverage({
      range,
      count: proposed.items.length,
      point,
      contentHeight,
      viewportHeight,
      tail: destination.tail,
      hasBefore: proposed.window.hasBefore,
      hasAfter: proposed.window.hasAfter,
      paddingTop,
      paddingBottom,
    });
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
      const height = contentHeight - paddingTop - paddingBottom;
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
    if (adjacent) {
      onIncomplete(
        proposed.window,
        measuredUnderfill(
          adjacent,
          destination,
          range,
          deficit,
          contentHeight - paddingTop - paddingBottom,
        ),
      );
      setStaging(null);
      return;
    }
    const yieldForHandoff = elapsed >= stageSliceMs;
    const promote = () => {
      if (validateViewport(proposed.window) === false || document.hidden) return;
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
      const requested = nativeSeekTop();
      if (requested !== null && sameTarget(readPendingSeek?.() ?? null, staging.target)) {
        const top = scroll.scrollTop;
        const limit = scroll.scrollHeight - scroll.clientHeight;
        if (limit > 0 && Math.abs(top - requested) > viewportHeight) {
          seekNative(top, limit);
          setStaging(null);
          return;
        }
      }
      markTranscript("stage-promote");
      restoreFocus.current = focusPoint(scroll);
      // Keep the exact measured rows through reveal: trimming can expose padding at a
      // clipped edge and forces a second row diff during the held workspace switch.
      const measured = { ...staging, destination };
      rememberRange(proposed.window, destination, range);
      setSurface(measured);
      setStaging(null);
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
    committed,
    active,
    stagedDrafts,
    seekNative,
    nativeSeekTop,
    readPendingSeek,
  ]);

  const followsLatest = reading.current.followsLatest;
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

  const programScroll = useCallback((node: HTMLElement, top: number) => {
    const before = node.scrollTop;
    if (Math.abs(before - top) > 0.25) node.scrollTop = top;
    lastTop.current = node.scrollTop;
    if (node.scrollTop !== before) programmatic.current = node.scrollTop;
  }, []);

  function remember(node: HTMLElement, surface: Surface): TranscriptPosition | null {
    const top = node.getBoundingClientRect().top;
    const first = rowsIn(surface.viewport.node).find(
      (element) => element.getBoundingClientRect().bottom > top,
    );
    const item = first && surface.segment.items[Number(first.dataset.transcriptIndex)];
    return first && item ? captureReadingPoint(first, item, top) : null;
  }

  const align = useCallback(
    (node: HTMLElement, surface: Surface, fallback?: Destination) => {
      const body = surface.viewport.node;
      if (!body || !canvas.current) return;
      const { window, items } = surface.segment;
      const { range } = surface;
      const before = window.hasBefore || range.start > 0;
      const after = window.hasAfter || range.end < items.length;
      const viewport = visibleTranscriptArea(node).clientHeight;
      const width = body.clientWidth;
      const content = body.offsetHeight;
      const total = window.state.totalWeight;
      const prior = geometry.current;
      const dragging = scrollbarPointer.current !== null;
      const pendingSeek = readPendingSeek?.() ?? null;
      const nativeTop = nativeSeekTop();
      const jumpingToTail = fallback?.tail && props.seekingLatest && nativeTop === null;
      const moving = dragging || (!jumpingToTail && performance.now() <= motion.current.through);
      if (!moving) alignAfterMotion.current = false;
      const sameScale = prior && prior.width === width && prior.totalWeight === total;
      let height = prior?.height ?? 0;
      if (
        !prior ||
        (!moving && (!sameScale || estimatedSurface.current !== surface.key || (!before && !after)))
      ) {
        const estimate = scrollEstimate(window, items, range, content, viewport);
        // Refine once per measured board, not for each mounted-range change or scroll event.
        height =
          sameScale && (before || after)
            ? Math.max(
                Math.min(estimate, content + viewport),
                Math.round((prior.height * 3 + estimate) / 4),
              )
            : estimate;
        estimatedSurface.current = surface.key;
      }
      const limit = Math.max(0, height - viewport);
      const localLimit = Math.max(0, content - viewport);
      const following =
        reading.current.followsLatest &&
        !after &&
        (fallback ? fallback.tail : !props.seekingLatest);
      const anchor = fallback ? fallback.anchor : reading.current.target;
      const keptReading =
        anchor &&
        (!fallback || !surface.preferCanonical) &&
        sameTarget(anchor, reading.current.target);
      const portTop = node.getBoundingClientRect().top;
      const previousPort = portOrigin.current;
      const shift =
        !following &&
        previousPort &&
        (previousPort.key === surface.key || (active && keptReading && !pendingSeek))
          ? previousPort.top - portTop
          : 0;
      if (
        !fallback &&
        !shift &&
        placed.current === surface &&
        prior &&
        prior.height === height &&
        prior.content === content &&
        prior.viewport === viewport &&
        prior.width === width &&
        (!following || node.scrollTop >= limit - 1)
      )
        return;
      // Settle only layout work deferred during scrolling; ordinary scroll needs no alignment.
      alignAfterMotion.current = moving;
      placed.current = surface;
      portOrigin.current = { key: surface.key, top: portTop };
      const index = fallback?.index ?? (anchor ? anchorIndex(items, anchor) : -1);
      const row = findRow(body, index);
      // A notice can appear or disappear between measuring a candidate and committing it.
      // Use the live offset when the measured destination still names the reading point.
      const offset = following
        ? 0
        : (keptReading ? reading.current.viewportOffset : (fallback?.offset ?? 0)) + shift;
      const contentTop = following
        ? localLimit
        : row
          ? anchorPoint(row, anchor) - body.getBoundingClientRect().top - offset
          : prior
            ? scrollContentTop(prior, node.scrollTop)
            : 0;
      const fraction =
        surface.target?.kind === "fraction" && fallback
          ? surface.target.fraction
          : scrollFraction(window, items[index], anchor);
      const oldTop = node.scrollTop;
      const sought = fallback && sameTarget(pendingSeek, surface.target);
      const requestedCoordinate = sought ? nativeTop : null;
      const native = following
        ? limit
        : requestedCoordinate !== null
          ? requestedCoordinate
          : !prior || sought
            ? fraction * limit
            : !before && !after && !moving
              ? contentTop
              : prior.height === height || moving
                ? oldTop
                : (oldTop * limit) / Math.max(1, prior.height - prior.viewport);
      canvas.current.style.setProperty("--transcript-height", `${height}px`);
      if (!moving || !prior) programScroll(node, native);
      else if (node.scrollTop !== oldTop) programScroll(node, node.scrollTop);
      // Use the rounded native position so repeated reflows don't accumulate subpixel drift.
      const actual = node.scrollTop;
      const coordinate =
        moving && prior ? (requestedCoordinate ?? (following ? limit : actual)) : actual;
      geometry.current = placeScrollContent(
        height,
        viewport,
        content,
        width,
        total,
        coordinate,
        contentTop,
        before,
        after,
      );
      paintScroll(node, body, geometry.current);
      // A banner can move the port itself. Keep the reading point still on screen.
      if (active && shift) report({ ...reading.current, viewportOffset: offset });
    },
    [active, nativeSeekTop, programScroll, props.seekingLatest, readPendingSeek, report],
  );

  useLayoutEffect(() => {
    if (!committed || !scroll || !visible) return;
    const pending = appliedSurface.current?.segment.window !== committed.segment.window;
    const accepted = appliedWindow === committed.segment.window;
    if (pending && !accepted && validateViewport(committed.segment.window) === false) {
      setSurface(appliedSurface.current);
      return;
    }
    appliedSurface.current = committed;
    align(scroll, committed, pending ? committed.destination : undefined);
    if (!pending) return;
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
    }
    markTranscript("viewport-commit");
    if (active) markTranscriptPaint();
  }, [
    committed,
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
    const observer = new ResizeObserver(() => {
      const next = viewport.clientHeight;
      align(scroll, committed);
      if (next > height) resize((version) => version + 1);
      height = next;
    });
    observer.observe(body);
    observer.observe(viewport);
    return () => observer.disconnect();
  }, [align, committed, interactive, scroll]);

  useEffect(() => {
    if (!scroll || !committed || !interactive) return;
    const settle = () => {
      if (scrollbarPointer.current !== null || readPendingSeek?.()) return;
      motion.current = { direction: null, through: 0 };
      if (alignAfterMotion.current) align(scroll, committed);
    };
    scroll.addEventListener("scrollend", settle);
    return () => scroll.removeEventListener("scrollend", settle);
  }, [scroll, committed, interactive, align, readPendingSeek]);

  const requestNeighbor = useCallback(
    (surface: Surface, direction: Direction, node: HTMLDivElement) => {
      const {
        range,
        segment: { window },
      } = surface;
      if (!onLoadAdjacent || !(direction === "before" ? window.hasBefore : window.hasAfter)) return;
      const anchor = remember(node, surface)?.target;
      if (anchor) onLoadAdjacent(window, anchor, range.end - range.start);
    },
    [onLoadAdjacent],
  );

  // Grow around the real edge in a frame slice and trim only out-of-view rows.
  // Keep measured content on screen until a distant native scroll position is ready.
  const extend = useCallback(
    (node: HTMLDivElement, surface: Surface, intended: Direction | null) => {
      const { range, segment: current } = surface;
      const placement = geometry.current;
      if (!placement) return;
      const top = node.scrollTop;
      const limit = Math.max(0, placement.height - placement.viewport);
      const hasBefore = current.window.hasBefore || range.start > 0;
      const hasAfter = current.window.hasAfter || range.end < current.items.length;
      const seeking = Boolean(readPendingSeek?.());
      if (intended && !staging && !seeking && limit > 0) {
        const before =
          intended === "before" &&
          hasBefore &&
          (top < 1 || top < placement.nativeStart - placement.viewport);
        const after =
          intended === "after" &&
          hasAfter &&
          (top >= limit - 1 || top > placement.nativeEnd + placement.viewport);
        if (before || after) {
          seekNative(top, limit);
          return;
        }
      }
      const local = scrollContentTop(placement, top);
      const before = local < edgeMargin;
      const after = placement.content - local - placement.viewport < edgeMargin;
      const underfilled = placement.content + 1 < placement.viewport;
      const coverageDirection =
        !intended && underfilled && (hasBefore || hasAfter)
          ? hasBefore && (reading.current.followsLatest || !hasAfter)
            ? "before"
            : "after"
          : null;
      const direction =
        coverageDirection ??
        (intended === "after" && after
          ? "after"
          : intended === "before" && before
            ? "before"
            : before && range.start > 0
              ? "before"
              : after && range.end < current.items.length
                ? "after"
                : null);
      if (!direction) return;
      const next = growBlocks(current.items, range, direction, initialWorkBudget);
      if (next.start === range.start && next.end === range.end) {
        if (!staging && !seeking) {
          if (intended) requestNeighbor(surface, direction, node);
          else if (coverageDirection && current.window === appliedWindow) {
            const destination = destinationFor(
              current.items,
              current.window,
              surface.target,
              reading.current,
              false,
            );
            onIncomplete(
              current.window,
              measuredUnderfill(
                coverageDirection,
                destination,
                range,
                placement.viewport - placement.content,
                placement.content,
              ),
            );
          }
        }
        return;
      }
      const trim = trimRange(node, surface.viewport.node, current.items, next, direction);
      const selection = node.ownerDocument.getSelection();
      if (
        selection &&
        !selection.isCollapsed &&
        selection.rangeCount &&
        node.contains(selection.anchorNode) &&
        node.contains(selection.focusNode) &&
        viewportWork(current.items, trim) > mountedWorkBudget
      )
        return;
      if (trim.start === range.start && trim.end === range.end) return;
      if (!reading.current.followsLatest)
        reading.current = remember(node, surface) ?? reading.current;
      setSurface((shown) => (shown === surface ? { ...surface, range: trim } : shown));
    },
    [appliedWindow, onIncomplete, readPendingSeek, seekNative, requestNeighbor, staging],
  );

  const scheduleGrowth = useCallback(
    (node: HTMLDivElement, surface: Surface, direction: Direction | null) => {
      cancelOverscan.current?.();
      cancelAnimationFrame(frame.current);
      frame.current = requestAnimationFrame(() => extend(node, surface, direction));
    },
    [extend],
  );

  useEffect(() => {
    if (!scroll || !committed || !interactive) return;
    cancelOverscan.current = whenIdle(() => {
      const { direction, through } = motion.current;
      extend(
        scroll,
        committed,
        scrollbarPointer.current !== null || performance.now() <= through ? direction : null,
      );
    });
    return () => {
      cancelOverscan.current?.();
      cancelOverscan.current = null;
      cancelAnimationFrame(frame.current);
    };
  }, [committed, extend, interactive, layoutVersion, scroll]);

  function intent(direction: Direction | null) {
    if (!interactive || !committed || !scroll) return;
    motion.current = { direction, through: performance.now() + 450 };
    if (
      direction === "before" &&
      reading.current.followsLatest &&
      (scroll.scrollTop > 0 || committed.range.start > 0 || committed.segment.window.hasBefore)
    ) {
      const saved = remember(scroll, committed);
      if (saved) report(saved);
    }
    if (direction) scheduleGrowth(scroll, committed, direction);
  }

  const updatePinnedWork = useCallback(
    (node: HTMLElement, surface: Surface) => {
      const top = node.getBoundingClientRect().top;
      const first = rowsIn(surface.viewport.node).find(
        (element) => element.getBoundingClientRect().bottom > top,
      );
      const index = first ? Number(first.dataset.transcriptIndex) : -1;
      const item = surface.segment.items[index];
      const fold = item?.row.fold;
      const execution = item?.row.entry.entry.executionId;
      const opener =
        fold &&
        surface.segment.items.find(
          (candidate) =>
            candidate.row.entryOrder === fold.firstOrder && candidate.block.kind === "workedFor",
        );
      const openerNode =
        opener &&
        surface.viewport.node?.querySelector<HTMLElement>(
          `[data-transcript-block="${CSS.escape(opener.block.id)}"]`,
        );
      const pinned =
        item &&
        fold &&
        item.row.entryOrder < fold.answerOrder &&
        execution &&
        surface.segment.window.openWork?.has(execution) &&
        (!openerNode || openerNode.getBoundingClientRect().bottom <= top)
          ? (opener ?? item)
          : null;
      if (pinnedWork?.row.entry.entry.executionId !== pinned?.row.entry.entry.executionId) {
        const focused = document.activeElement as HTMLElement | null;
        workFocus.current = focused?.dataset.workTrigger ?? null;
      }
      setPinnedWork((previous) => (previous === pinned ? previous : pinned));
    },
    [pinnedWork],
  );

  useLayoutEffect(() => {
    if (scroll && committed && interactive) updatePinnedWork(scroll, committed);
    else setPinnedWork(null);
  }, [scroll, committed, interactive, layoutVersion, updatePinnedWork]);

  useLayoutEffect(() => {
    const execution = workFocus.current;
    if (!execution) return;
    const trigger = area.current?.querySelector<HTMLButtonElement>(
      `[data-work-trigger="${CSS.escape(execution)}"]`,
    );
    if (trigger) {
      workFocus.current = null;
      trigger.focus({ preventScroll: true });
    }
  }, [pinnedWork, committed]);

  useEffect(() => {
    const release = (event: PointerEvent) => {
      if (event.pointerId === scrollbarPointer.current) scrollbarPointer.current = null;
    };
    globalThis.addEventListener("pointerup", release);
    globalThis.addEventListener("pointercancel", release);
    return () => {
      globalThis.removeEventListener("pointerup", release);
      globalThis.removeEventListener("pointercancel", release);
    };
  }, []);

  function onScroll(node: HTMLDivElement, surface: Surface) {
    if (!interactive || appliedSurface.current?.segment.window !== surface.segment.window) return;
    paintScroll(node, surface.viewport.node, geometry.current);
    updatePinnedWork(node, surface);
    const top = node.scrollTop;
    if (programmatic.current !== null && Math.abs(top - programmatic.current) < 1) return;
    programmatic.current = null;
    if (top === lastTop.current) return;
    const direction = top < lastTop.current ? "before" : "after";
    lastTop.current = top;
    motion.current = { direction, through: performance.now() + 450 };
    const placement = geometry.current;
    // Native scrollbars do not always deliver pointer events to content. Track
    // unowned scroll changes, but never save the stale view of a distant seek.
    if (
      !placement ||
      nativeSeekTop() === null ||
      (top >= placement.nativeStart && top <= placement.nativeEnd)
    ) {
      const nearLatest = coversTail(surface) && node.scrollHeight - top - node.clientHeight <= 24;
      if (nearLatest && direction === "after") report(followLatest);
      else {
        const saved = remember(node, surface);
        if (saved) report(saved);
      }
    }
    scheduleGrowth(node, surface, direction);
  }

  function seekLatest() {
    if (props.beforeNavigate?.() === false) return;
    motion.current = { direction: null, through: 0 };
    nativeSeek.current = null;
    onSeek(latest);
    report(followLatest);
  }

  function seekFraction(fraction: number) {
    if (fraction >= 1) return seekLatest();
    if (props.beforeNavigate?.() === false) return;
    const next = { kind: "fraction", fraction } as const;
    nativeSeek.current = null;
    motion.current = { direction: null, through: 0 };
    // Register the explicit seek before saving the old position: leaving follow mode
    // may otherwise start a redundant watch around the old tail.
    onSeek(next);
    if (scroll && committed) {
      const saved = remember(scroll, committed);
      if (saved) report(saved);
    }
  }

  const shown = committed?.segment.window;
  const seekingLatest = props.seekingLatest || readPendingSeek?.()?.kind === "tail";
  const jump = Boolean(interactive && shown && (seekingLatest || !followsLatest || shown.hasAfter));
  const touchTop = useRef<number | null>(null);

  function renderSurface(surface: Surface, pending: boolean) {
    const { segment: content, range } = surface;
    const startsHistory = !content.window.hasBefore && range.start === 0;
    const endsHistory = coversTail(surface);
    const rowActive = interactive && !pending;
    return (
      <div
        key={surface.key}
        class={pending ? "transcript-surface transcript-stage" : "transcript-surface"}
        ref={surface.viewport.attach}
        data-transcript-staging={pending ? "" : undefined}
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
          <ToolRowInteractionsProvider
            client={client}
            sessionId={sessionId}
            historyRevision={content.window.state.historyRevision}
            root={rowActive ? scroll : null}
          >
            <MessageEditingContext.Provider value={rowActive ? editing : pausedEditing}>
              <TranscriptRows
                window={content.window}
                items={content.items}
                range={range}
                editTarget={editing?.draft?.target}
                client={client}
                sessionId={sessionId}
                viewport={surface.viewport}
                onToggleFold={props.onToggleFold && toggleInlineWork}
                pinnedWork={!pending ? pinnedWork?.row.entry.entry.executionId : undefined}
                responseStatusContext={props.responseStatusContext}
              />
            </MessageEditingContext.Provider>
            {endsHistory && (
              <TranscriptTail
                window={content.window}
                drafts={pending ? (stagedDrafts ?? drafts) : drafts}
                renderPrepass={props.renderPrepass}
                emptyState={props.emptyState}
              >
                {props.children}
              </TranscriptTail>
            )}
          </ToolRowInteractionsProvider>
        </div>
      </div>
    );
  }

  function toggleInlineWork(entry: TranscriptEntryRef, offset: number) {
    if (props.beforeNavigate?.() === false) return;
    // Seek from the top of the visible conversation, not from a disclosure below it.
    // The new window spends its bounded lookahead after the seek anchor.
    const position = offset > 0 && scroll && committed ? remember(scroll, committed) : null;
    props.onToggleFold?.(entry, offset, position ?? undefined);
  }

  return (
    <>
      {active && props.notice}
      <div class="transcript-area transcript-viewport" ref={area}>
        <div
          class={`transcript transcript-scrollport${committed?.segment.window.state.entryCount === 0 ? " transcript-empty" : ""}`}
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
          onWheel={(event) => {
            if (interactive && !event.ctrlKey && event.deltaY)
              intent(event.deltaY < 0 ? "before" : "after");
          }}
          onTouchStart={(event) => {
            touchTop.current = event.touches[0]?.clientY ?? null;
          }}
          onTouchMove={(event) => {
            const top = event.touches[0]?.clientY;
            if (
              interactive &&
              top !== undefined &&
              touchTop.current !== null &&
              top !== touchTop.current
            )
              intent(top > touchTop.current ? "before" : "after");
            touchTop.current = top ?? null;
          }}
          onPointerDown={(event) => {
            const viewport = event.currentTarget;
            if (
              interactive &&
              event.target === viewport &&
              event.pointerType === "mouse" &&
              viewport.getBoundingClientRect().right - event.clientX <=
                viewport.offsetWidth - viewport.clientWidth
            ) {
              scrollbarPointer.current = event.pointerId;
              intent(null);
            }
          }}
          onKeyDown={(event) => {
            if (
              !interactive ||
              event.target !== event.currentTarget ||
              event.altKey ||
              event.ctrlKey ||
              event.metaKey
            )
              return;
            if (event.key === "Home" || event.key === "End") {
              event.preventDefault();
              if (event.key === "End") seekLatest();
              else seekFraction(0);
            } else if (
              event.key === "ArrowUp" ||
              event.key === "PageUp" ||
              (event.key === " " && event.shiftKey)
            )
              intent("before");
            else if (event.key === "ArrowDown" || event.key === "PageDown" || event.key === " ")
              intent("after");
          }}
        >
          <div class="transcript-canvas" ref={canvas}>
            <div class="transcript-presentation">
              {[
                committed && renderSurface(committed, false),
                staging && renderSurface(staging, true),
              ]}
            </div>
          </div>
        </div>
        {!committed && !staging && props.children}
        {interactive && pinnedWork?.row.fold && props.onToggleFold && (
          <div class="transcript-pinned-work">
            <WorkDisclosure
              work={{
                executionId: pinnedWork.row.entry.entry.executionId,
                firstEntry: pinnedWork.row.entry.entry,
                first: true,
                workingMs: pinnedWork.row.fold.workingMs,
              }}
              open
              onToggle={(_, trigger) => {
                if (props.beforeNavigate?.() === false) return;
                workFocus.current = pinnedWork.row.entry.entry.executionId;
                props.onToggleFold?.(
                  pinnedWork.row.entry.entry,
                  trigger.getBoundingClientRect().top - (scroll?.getBoundingClientRect().top ?? 0),
                );
              }}
            />
          </div>
        )}
        {jump && (
          <IconButton
            icon="arrow-down"
            label="Jump to latest"
            class="jump-latest"
            onClick={seekLatest}
          />
        )}
      </div>
    </>
  );
}

function extendPortToDock(port: HTMLElement, area: HTMLElement, dock: HTMLElement) {
  const parent = dock.parentElement;
  let lastInset = 0;
  let lastGutter = 0;
  function measure() {
    const bounds = dock.getBoundingClientRect();
    const { marginTop, marginBottom } = getComputedStyle(dock);
    const bottomMargin = parseFloat(marginBottom);
    const inset =
      bounds.height + parseFloat(marginTop) + bottomMargin > 0
        ? Math.max(0, bounds.bottom + bottomMargin - area.getBoundingClientRect().bottom)
        : 0;
    const gutter = inset > 0 ? port.offsetWidth - port.clientWidth : 0;
    if (inset !== lastInset) {
      area.style.setProperty("--transcript-dock-inset", `${inset}px`);
      lastInset = inset;
    }
    if (gutter !== lastGutter) {
      parent?.style.setProperty("--transcript-dock-gutter", `${gutter}px`);
      lastGutter = gutter;
    }
  }
  measure();
  const observer = new ResizeObserver(measure);
  observer.observe(area);
  observer.observe(dock);
  observer.observe(port);
  return () => {
    observer.disconnect();
    area.style.removeProperty("--transcript-dock-inset");
    parent?.style.removeProperty("--transcript-dock-gutter");
  };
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

function paintScroll(node: HTMLElement, body: HTMLElement | null, geometry: ScrollGeometry | null) {
  if (!body || !geometry) return;
  const offset = scrollContentTop(geometry, node.scrollTop);
  body.style.transform = offset > 0 ? `translateY(${-offset}px)` : "";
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

function whenIdle(work: () => void): () => void {
  if (typeof requestIdleCallback === "function") {
    const idle = requestIdleCallback(work);
    return () => cancelIdleCallback(idle);
  }
  const task = setTimeout(work, 32);
  return () => clearTimeout(task);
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
  const selection = node.ownerDocument.getSelection();
  const selected =
    selection &&
    !selection.isCollapsed &&
    selection.rangeCount &&
    node.contains(selection.anchorNode) &&
    node.contains(selection.focusNode)
      ? selection.getRangeAt(0)
      : null;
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
  readonly block: string | null;
  readonly control: number;
}

const focusControls = "button, a[href], input, textarea, [tabindex]";

function focusPoint(scroll: HTMLElement): FocusPoint | null {
  const focused = document.activeElement;
  if (focused === scroll) return { block: null, control: 0 };
  if (!focused || !scroll.contains(focused)) return null;
  const row = focused.closest<HTMLElement>("[data-transcript-block]");
  const block = row?.dataset.transcriptBlock;
  const control = row ? [...row.querySelectorAll(focusControls)].indexOf(focused) : -1;
  return block && control >= 0 ? { block, control } : null;
}

function restoreSurfaceFocus(scroll: HTMLElement, body: HTMLElement | null, point: FocusPoint) {
  const row =
    point.block !== null &&
    rowsIn(body).find((element) => element.dataset.transcriptBlock === point.block);
  const control = row ? row.querySelectorAll<HTMLElement>(focusControls)[point.control] : null;
  (control ?? scroll).focus({ preventScroll: true });
}

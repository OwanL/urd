import type { ComponentChildren } from "preact";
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
import type { ToolDraft } from "../../sessions/SessionEvents.ts";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";
import {
  markTranscript,
  markTranscriptPaint,
  measureProjectedTranscript,
} from "../../sessions/transcript/ProjectedTranscriptTiming.ts";
import { followLatest } from "../../sessions/transcript/ProjectedTranscriptPosition.ts";
import type {
  ProjectedTranscriptPosition,
  ProjectedTranscriptTarget,
  ProjectedTranscriptWindow,
} from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";
import { MessageEditingContext } from "../message-editing/EditableMessage.tsx";
import type { ResponseStatusContext } from "../prepass/PrepassRows.tsx";
import type { RenderPrepass } from "../transcript/Transcript.tsx";
import { ToolRowInteractionsProvider } from "../transcript/tool-calls/ToolRowInteractions.tsx";
import { ProjectedBlockContent } from "./ProjectedBlockContent.tsx";
import {
  anchorIndex,
  destinationFor,
  growBlocks,
  incompleteViewport,
  mountedEditorOrder,
  projectedItems,
  reusableBlockRange,
  sameTarget,
  viewportWork,
  type BlockRange,
  type Destination,
  type Direction,
  type ProjectedItem,
} from "./ProjectedLayout.ts";
import { anchorPoint, captureReadingPoint } from "./ProjectedSourceGeometry.ts";
import { ProjectedTail } from "./ProjectedTail.tsx";
import "../transcript/transcript.css";
import "./projected-transcript.css";

export interface ProjectedTranscriptProps {
  client: SessionClient;
  sessionId: string;
  window: ProjectedTranscriptWindow | null;
  target: ProjectedTranscriptTarget | null;
  position: ProjectedTranscriptPosition | undefined;
  // A prepared pane must be laid out at its final width even while inactive.
  active: boolean;
  seekingLatest?: boolean | undefined;
  onPositionChange: (position: ProjectedTranscriptPosition) => void;
  onSeek: (target: ProjectedTranscriptTarget) => void;
  onApplied: (window: ProjectedTranscriptWindow) => void;
  validateViewport?: ((window: ProjectedTranscriptWindow) => boolean) | undefined;
  onIncomplete?: ((window: ProjectedTranscriptWindow) => void) | undefined;
  emptyState?: ComponentChildren;
  // Seek/read failures must remain visible while reading away from the durable tail.
  notice?: ComponentChildren;
  children?: ComponentChildren;
  renderPrepass?: RenderPrepass | undefined;
  responseStatusContext?: ResponseStatusContext | undefined;
  onToggleFold?: ((entry: TranscriptEntryRef, viewportOffset: number) => void) | undefined;
  drafts?: readonly ToolDraft[] | undefined;
}

interface Segment {
  readonly window: ProjectedTranscriptWindow;
  readonly items: readonly ProjectedItem[];
}

interface Surface {
  readonly key: number;
  readonly segment: Segment;
  readonly target: ProjectedTranscriptTarget | null;
  readonly destination: Destination;
  readonly preferCanonical: boolean;
  readonly range: BlockRange;
}

const initialWorkBudget = 96;
const stageSliceMs = 8;
const mountedWorkBudget = 1050;
const edgeMargin = 160;
const latest: ProjectedTranscriptTarget = { kind: "tail" };

export function ProjectedTranscript(props: ProjectedTranscriptProps) {
  const {
    window,
    target,
    position,
    active,
    client,
    sessionId,
    onPositionChange,
    onSeek,
    onApplied,
    validateViewport,
    onIncomplete,
  } = props;
  const editing = useContext(MessageEditingContext);
  const pausedEditing = useMemo(
    () => (editing?.active ? { ...editing, active: false } : editing),
    [editing],
  );
  const area = useRef<HTMLDivElement>(null);
  const id = useRef(0);
  const [surface, setSurface] = useState<Surface | null>(null);
  const appliedSurface = useRef<Surface | null>(null);
  const [staging, setStaging] = useState<Surface | null>(null);
  const [readyToMeasure, setReadyToMeasure] = useState(false);
  const [visible, setVisible] = useState(() => typeof document === "undefined" || !document.hidden);
  const [layoutVersion, resize] = useState(0);
  const [positionChanged, setPositionChanged] = useState(0);
  const [slider, setSlider] = useState<number | null>(null);
  const [seekingTail, setSeekingTail] = useState(false);
  const reading = useRef(position ?? followLatest);
  const incomingPosition = useRef(position);
  const programmatic = useRef<number | null>(null);
  const lastTop = useRef(0);
  const motion = useRef({ direction: null as Direction | null, through: 0 });
  const adjacent = useRef<{ window: ProjectedTranscriptWindow; direction: Direction } | null>(null);
  const frame = useRef(0);
  const markedStage = useRef(0);
  const sliceStart = useRef(0);
  const stageBudget = useRef(initialWorkBudget);
  const seekIntent = useRef<ProjectedTranscriptTarget | null>(null);
  const restoreFocus = useRef<FocusPoint | null>(null);
  const surfaceNodes = useRef(new Map<number, HTMLDivElement>());
  // A seek can supersede a measured candidate before its promotion renders.
  const committed =
    surface &&
    appliedSurface.current?.segment.window !== surface.segment.window &&
    validateViewport?.(surface.segment.window) === false
      ? appliedSurface.current
      : surface;
  const scroll = committed ? (surfaceNodes.current.get(committed.key) ?? null) : null;
  const interactive = active && visible;

  if (incomingPosition.current !== position) {
    incomingPosition.current = position;
    reading.current = position ?? followLatest;
  }

  const segment = useMemo<Segment | null>(
    () =>
      window && {
        window,
        items: projectedItems(window),
      },
    [window],
  );

  useEffect(() => {
    let mounted = true;
    const update = () => setVisible(!document.hidden);
    document.addEventListener("visibilitychange", update);
    void document.fonts.ready.then(() => {
      if (mounted) setReadyToMeasure(true);
    });
    return () => {
      mounted = false;
      document.removeEventListener("visibilitychange", update);
    };
  }, []);

  useLayoutEffect(() => {
    const element = area.current;
    if (!element || !visible) return;
    const observer = new ResizeObserver(() => resize((value) => value + 1));
    observer.observe(element);
    return () => observer.disconnect();
  }, [visible]);

  useLayoutEffect(() => {
    if (!segment || segment === committed?.segment) {
      if (staging) setStaging(null);
      return;
    }
    if (segment === staging?.segment || !visible || validateViewport?.(segment.window) === false)
      return;
    const preferCanonical =
      target?.kind === "fraction" &&
      (!sameTarget(committed?.target ?? null, target) || sameTarget(seekIntent.current, target));
    const destination = destinationFor(
      segment.items,
      segment.window,
      target,
      reading.current,
      preferCanonical,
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
        (destination.index < 0 ||
          (range.start <= destination.index && destination.index < range.end))
      ) {
        const reused = { ...committed, segment, range, target, destination };
        if (coversTail(reused) === coversTail(committed)) {
          setSurface(reused);
          return;
        }
      }
    }
    markTranscript("stage-enqueued");
    return nextViewportSlice(() => {
      stageBudget.current = initialWorkBudget;
      sliceStart.current = performance.now();
      markTranscript("stage-start");
      setStaging({
        key: ++id.current,
        segment,
        target,
        destination,
        preferCanonical,
        range: initialRange(segment, destination),
      });
    });
  }, [committed, segment, staging, target, visible, validateViewport]);

  useLayoutEffect(() => {
    if (
      !staging ||
      staging.segment !== segment ||
      !readyToMeasure ||
      !visible ||
      validateViewport?.(staging.segment.window) === false
    )
      return;
    const node = surfaceNodes.current.get(staging.key);
    if (!node) return;
    if (markedStage.current !== staging.key) {
      markedStage.current = staging.key;
      markTranscript("first-stage");
    }
    if (!node.clientHeight || !node.clientWidth) return;
    const { range, segment: proposed } = staging;
    // The committed viewport is still interactive while a replacement is being measured.
    const destination = destinationFor(
      proposed.items,
      proposed.window,
      staging.target,
      reading.current,
      staging.preferCanonical,
    );
    if (
      destination.index >= 0 &&
      (destination.index < range.start || destination.index >= range.end)
    ) {
      markTranscript("stage-grow-enqueued");
      return nextViewportSlice(() => {
        sliceStart.current = performance.now();
        markTranscript("stage-grow-start");
        setStaging({ ...staging, destination, range: initialRange(proposed, destination) });
      });
    }
    const body = node.firstElementChild;
    if (!body) return;
    const row = findRow(node, destination.index);
    const point = row
      ? anchorPoint(row, destination.anchor) - body.getBoundingClientRect().top - destination.offset
      : 0;
    const contentHeight = body.getBoundingClientRect().height;
    const viewportHeight = node.clientHeight;
    const need = incompleteViewport(
      range,
      proposed.items.length,
      point,
      contentHeight,
      viewportHeight,
      destination.tail,
    );
    if (measureProjectedTranscript)
      markTranscript("stage-measure", { ...range, contentHeight, viewportHeight, need });
    if (need) {
      const elapsed = performance.now() - sliceStart.current;
      // The estimate controls the next slice, not the current one. Keep both the
      // correction and the budget bounded, including for exceptionally dense blocks.
      stageBudget.current = Math.round(
        Math.min(
          192,
          Math.max(
            24,
            stageBudget.current * Math.max(0.5, Math.min(1.5, stageSliceMs / Math.max(1, elapsed))),
          ),
        ),
      );
      markTranscript("stage-grow-enqueued");
      return nextViewportSlice(() => {
        sliceStart.current = performance.now();
        markTranscript("stage-grow-start");
        const next = growBlocks(proposed.items, range, need, stageBudget.current);
        setStaging({ ...staging, range: next });
      });
    }
    if (
      onIncomplete &&
      ((destination.index >= 0 && !row) ||
        (proposed.window.hasBefore &&
          range.start === 0 &&
          (destination.tail ? contentHeight + 1 < viewportHeight : point < -1)) ||
        (!destination.tail &&
          proposed.window.hasAfter &&
          range.end === proposed.items.length &&
          contentHeight + 1 < Math.max(0, point) + viewportHeight))
    ) {
      onIncomplete(proposed.window);
      setStaging(null);
      return;
    }
    markTranscript("stage-promote");
    restoreFocus.current = scroll ? focusPoint(scroll) : null;
    setSurface({ ...staging, destination });
    setStaging(null);
  }, [
    staging,
    segment,
    readyToMeasure,
    visible,
    scroll,
    layoutVersion,
    positionChanged,
    position,
    validateViewport,
    onIncomplete,
  ]);

  const report = useCallback(
    (next: ProjectedTranscriptPosition) => {
      reading.current = next;
      onPositionChange(next);
      setPositionChanged((value) => value + 1);
    },
    [onPositionChange],
  );

  const programScroll = useCallback((node: HTMLElement, top: number) => {
    if (Math.abs(node.scrollTop - top) > 0.25) node.scrollTop = top;
    lastTop.current = node.scrollTop;
    programmatic.current = node.scrollTop;
  }, []);

  function remember(node: HTMLElement, surface: Surface): ProjectedTranscriptPosition | null {
    const top = node.getBoundingClientRect().top;
    const first = rowsIn(node).find((element) => element.getBoundingClientRect().bottom > top);
    const item = first && surface.segment.items[Number(first.dataset.projectedIndex)];
    return first && item ? captureReadingPoint(first, item, top) : null;
  }

  const align = useCallback(
    (node: HTMLElement, surface: Surface, fallback?: Destination) => {
      if (
        reading.current.followsLatest &&
        coversTail(surface) &&
        (fallback ? fallback.tail : !props.seekingLatest)
      ) {
        programScroll(node, node.scrollHeight);
        return;
      }
      const anchor = reading.current.target;
      const index = anchor ? anchorIndex(surface.segment.items, anchor) : -1;
      const local = findRow(node, index);
      const destination = fallback && findRow(node, fallback.index);
      if (local && anchor && !fallback) {
        programScroll(
          node,
          node.scrollTop +
            anchorPoint(local, anchor) -
            node.getBoundingClientRect().top -
            reading.current.viewportOffset,
        );
      } else if (destination && fallback) {
        programScroll(
          node,
          node.scrollTop +
            anchorPoint(destination, fallback.anchor) -
            node.getBoundingClientRect().top -
            fallback.offset,
        );
      }
    },
    [programScroll, props.seekingLatest],
  );

  useLayoutEffect(() => {
    if (!committed || !scroll || !visible) return;
    const pending = appliedSurface.current?.segment.window !== committed.segment.window;
    if (pending && validateViewport?.(committed.segment.window) === false) {
      setSurface(appliedSurface.current);
      return;
    }
    appliedSurface.current = committed;
    align(scroll, committed, pending ? committed.destination : undefined);
    if (!pending) return;
    if (sameTarget(seekIntent.current, committed.target)) seekIntent.current = null;
    const focus = restoreFocus.current;
    restoreFocus.current = null;
    if (focus && active) restoreSurfaceFocus(scroll, focus);
    // V4 publishes the measured window before reporting new reading intent.
    if (validateViewport) onApplied(committed.segment.window);
    if (committed.destination.tail && coversTail(committed)) {
      setSeekingTail(false);
      setSlider(null);
      if (active && !reading.current.followsLatest) report(followLatest);
    } else if (active) {
      const saved = remember(scroll, committed);
      if (saved) report(saved);
    }
    markTranscript("viewport-commit");
    if (active) markTranscriptPaint();
    if (!validateViewport) onApplied(committed.segment.window);
  }, [
    committed,
    scroll,
    visible,
    active,
    onApplied,
    validateViewport,
    report,
    position,
    positionChanged,
    align,
    props.children,
    props.drafts,
  ]);

  useLayoutEffect(() => {
    if (!scroll || !interactive || !committed) return;
    const body = scroll.firstElementChild;
    if (!body) return;
    const observer = new ResizeObserver(() => align(scroll, committed));
    observer.observe(body);
    observer.observe(scroll);
    return () => observer.disconnect();
  }, [align, committed, interactive, scroll]);

  const requestNeighbor = useCallback(
    (surface: Surface, direction: Direction, node: HTMLDivElement) => {
      const { segment: current } = surface;
      const source = remember(node, surface)?.target;
      if (!source || !current.window[direction === "before" ? "hasBefore" : "hasAfter"]) return;
      if (adjacent.current?.window === current.window && adjacent.current.direction === direction)
        return;
      const next = { ...source, before: direction === "before" };
      const cursor =
        direction === "before" ? current.window.beforeCursor : current.window.afterCursor;
      const target =
        sameTarget(next, surface.target) && cursor ? ({ kind: direction, cursor } as const) : next;
      if (sameTarget(target, surface.target)) return;
      adjacent.current = { window: current.window, direction };
      onSeek(target);
    },
    [onSeek],
  );

  // Grow around the real edge in a frame slice and trim only out-of-view rows.
  // No unloaded geometry can scroll into view; the index control handles distant seeks.
  const extend = useCallback(
    (node: HTMLDivElement, surface: Surface, intended: Direction | null) => {
      const { range, segment: current } = surface;
      const before = node.scrollTop < edgeMargin;
      const after = node.scrollHeight - node.scrollTop - node.clientHeight < edgeMargin;
      const direction =
        intended === "after" && after
          ? "after"
          : intended === "before" && before
            ? "before"
            : before && range.start > 0
              ? "before"
              : after && range.end < current.items.length
                ? "after"
                : null;
      if (!direction) return;
      const next = growBlocks(current.items, range, direction, initialWorkBudget);
      if (next.start === range.start && next.end === range.end) {
        if (intended && !staging) requestNeighbor(surface, direction, node);
        return;
      }
      const trim = trimRange(node, current.items, next, direction);
      if (trim.start === range.start && trim.end === range.end) return;
      if (!reading.current.followsLatest)
        reading.current = remember(node, surface) ?? reading.current;
      setSurface((shown) => (shown === surface ? { ...surface, range: trim } : shown));
    },
    [requestNeighbor, staging],
  );

  const scheduleGrowth = useCallback(
    (node: HTMLDivElement, surface: Surface, direction: Direction | null) => {
      cancelAnimationFrame(frame.current);
      frame.current = requestAnimationFrame(() => extend(node, surface, direction));
    },
    [extend],
  );

  useEffect(() => {
    if (scroll && committed && interactive) scheduleGrowth(scroll, committed, null);
    return () => cancelAnimationFrame(frame.current);
  }, [committed, interactive, scroll, scheduleGrowth]);

  function intent(direction: Direction | null) {
    if (!interactive || !committed || !scroll) return;
    motion.current = { direction, through: performance.now() + 450 };
    if (direction) scheduleGrowth(scroll, committed, direction);
  }

  function onScroll(node: HTMLDivElement, surface: Surface) {
    if (!interactive || appliedSurface.current?.segment.window !== surface.segment.window) return;
    const top = node.scrollTop;
    if (programmatic.current !== null && Math.abs(top - programmatic.current) < 1) return;
    programmatic.current = null;
    const direction = top < lastTop.current ? "before" : "after";
    lastTop.current = top;
    const user = performance.now() <= motion.current.through;
    if (user) {
      motion.current = { direction, through: performance.now() + 450 };
      const nearLatest = coversTail(surface) && node.scrollHeight - top - node.clientHeight <= 24;
      if (nearLatest && direction === "after") report(followLatest);
      else {
        const saved = remember(node, surface);
        if (saved) report(saved);
      }
    }
    scheduleGrowth(node, surface, user ? direction : null);
  }

  function seekLatest() {
    motion.current = { direction: null, through: 0 };
    setSeekingTail(true);
    seekIntent.current = latest;
    onSeek(latest);
    report(followLatest);
  }

  function seekFraction(fraction: number) {
    if (fraction >= 1) return seekLatest();
    const next = { kind: "fraction", fraction } as const;
    seekIntent.current = next;
    // Register the explicit seek before saving the old position: leaving follow mode
    // may otherwise start a redundant watch around the old tail.
    onSeek(next);
    if (scroll && committed) {
      const saved = remember(scroll, committed);
      if (saved) report(saved);
    }
  }

  const shown = committed?.segment.window;
  const bounded = Boolean(
    shown?.hasBefore ||
    shown?.hasAfter ||
    (committed &&
      (committed.range.start > 0 || committed.range.end < committed.segment.items.length)),
  );
  const jump = Boolean(
    interactive &&
    shown &&
    (props.seekingLatest || seekingTail || !reading.current.followsLatest || shown.hasAfter),
  );
  const relativePosition =
    target?.kind === "fraction" ? target.fraction : shown?.hasAfter ? 0.5 : 1;
  const touchTop = useRef<number | null>(null);

  function renderSurface(surface: Surface, pending: boolean) {
    const { segment: content, range } = surface;
    const rowActive = interactive && !pending;
    const items = content.items.slice(range.start, range.end);
    const editorOrder = mountedEditorOrder(items, editing?.draft?.target);
    return (
      <div
        key={surface.key}
        class={`transcript projected-scrollport${pending ? " projected-stage" : ""}${!pending && content.window.state.entryCount === 0 ? " transcript-empty" : ""}`}
        ref={(node) => {
          if (node) surfaceNodes.current.set(surface.key, node);
          else surfaceNodes.current.delete(surface.key);
        }}
        data-projected-transcript={pending ? undefined : ""}
        data-projected-position-version={pending ? undefined : content.window.state.positionVersion}
        data-projected-staging={pending ? "" : undefined}
        role={pending ? undefined : "region"}
        aria-label={pending ? undefined : "Conversation"}
        aria-hidden={pending || !active || undefined}
        inert={pending || !active}
        tabIndex={pending || !active ? -1 : 0}
        onScroll={(event) => {
          if (!pending) onScroll(event.currentTarget, surface);
        }}
        onWheel={(event) => {
          if (!pending && !event.ctrlKey && event.deltaY)
            intent(event.deltaY < 0 ? "before" : "after");
        }}
        onTouchStart={(event) => {
          touchTop.current = event.touches[0]?.clientY ?? null;
        }}
        onTouchMove={(event) => {
          const top = event.touches[0]?.clientY;
          if (
            !pending &&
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
            !pending &&
            event.target === viewport &&
            event.pointerType === "mouse" &&
            viewport.getBoundingClientRect().right - event.clientX <= 18
          )
            intent(null);
        }}
        onKeyDown={(event) => {
          if (
            pending ||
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
        <div class="projected-messages">
          <ToolRowInteractionsProvider
            client={client}
            sessionId={sessionId}
            historyRevision={content.window.state.historyRevision}
            root={rowActive ? scroll : null}
          >
            <MessageEditingContext.Provider value={rowActive ? editing : pausedEditing}>
              {items.map((item, relative) => {
                if (
                  !item.first &&
                  item.block.kind !== "workedFor" &&
                  item.row.entryOrder === editorOrder
                )
                  return null;
                return (
                  <div
                    class="projected-block"
                    key={item.block.id}
                    data-projected-block={item.block.id}
                    data-projected-index={range.start + relative}
                    data-projected-row={item.row.entry.entry.entryId}
                    data-projected-kind={item.block.kind}
                  >
                    <ProjectedBlockContent
                      {...item}
                      values={content.window.supportValues}
                      client={client}
                      sessionId={sessionId}
                      root={rowActive ? scroll : null}
                      active={rowActive}
                      openWork={content.window.openWork}
                      onToggleFold={props.onToggleFold}
                      responseStatusContext={props.responseStatusContext}
                    />
                  </div>
                );
              })}
            </MessageEditingContext.Provider>
            {(!pending || validateViewport) && coversTail(surface) && (
              <ProjectedTail
                window={content.window}
                drafts={props.drafts}
                renderPrepass={props.renderPrepass}
                emptyState={props.emptyState}
              >
                {props.children}
              </ProjectedTail>
            )}
          </ToolRowInteractionsProvider>
        </div>
      </div>
    );
  }

  return (
    <>
      {active && props.notice}
      <div class="transcript-area projected-transcript-area" ref={area}>
        {[committed && renderSurface(committed, false), staging && renderSurface(staging, true)]}
        {!committed && !staging && props.children}
        {bounded && interactive && (
          <input
            class="projected-history-index"
            type="range"
            min="0"
            max="100"
            aria-label="Transcript position"
            aria-valuetext={`Seek to ${Math.round((slider ?? relativePosition) * 100)}% through history`}
            value={Math.round((slider ?? relativePosition) * 100)}
            onInput={(event) => setSlider(event.currentTarget.valueAsNumber / 100)}
            onChange={(event) => seekFraction(event.currentTarget.valueAsNumber / 100)}
          />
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

// Hidden mounting has no paint dependency. Yield to input between measured slices,
// but don't spend an animation frame waiting to do work that cannot be seen yet.
function nextViewportSlice(work: () => void): () => void {
  const task = setTimeout(work, 0);
  return () => clearTimeout(task);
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

function rowsIn(node: HTMLElement): HTMLElement[] {
  return [...node.querySelectorAll<HTMLElement>("[data-projected-index]")];
}

function findRow(node: HTMLElement, index: number): HTMLElement | null {
  return index < 0 ? null : node.querySelector<HTMLElement>(`[data-projected-index="${index}"]`);
}

function coversTail({ range, segment }: Surface): boolean {
  return !segment.window.hasAfter && range.end === segment.items.length;
}

function trimRange(
  node: HTMLElement,
  items: readonly ProjectedItem[],
  range: BlockRange,
  grow: Direction,
): BlockRange {
  if (viewportWork(items, range) <= mountedWorkBudget) return range;
  const viewport = node.getBoundingClientRect();
  const focused = node.ownerDocument.activeElement;
  let { start, end } = range;
  const rows = rowsIn(node);
  if (grow === "before") rows.reverse();
  for (const row of rows) {
    const rect = row.getBoundingClientRect();
    if (
      row.contains(focused) ||
      (grow === "before"
        ? rect.top < viewport.bottom + edgeMargin
        : rect.bottom > viewport.top - edgeMargin)
    )
      break;
    const index = Number(row.dataset.projectedIndex);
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
  const row = focused.closest<HTMLElement>("[data-projected-block]");
  const block = row?.dataset.projectedBlock;
  const control = row ? [...row.querySelectorAll(focusControls)].indexOf(focused) : -1;
  return block && control >= 0 ? { block, control } : null;
}

function restoreSurfaceFocus(scroll: HTMLElement, point: FocusPoint) {
  const row =
    point.block !== null &&
    rowsIn(scroll).find((element) => element.dataset.projectedBlock === point.block);
  const control = row ? row.querySelectorAll<HTMLElement>(focusControls)[point.control] : null;
  (control ?? scroll).focus({ preventScroll: true });
}

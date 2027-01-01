import { errorMessage } from "../../http/ErrorMessages.ts";
import { RequestError } from "../../http/RequestError.ts";
import { requestEmpty } from "../../http/Requests.ts";
import { newUuid } from "../../Uuid.ts";
import { nextSnapshotOrder, type SessionSnapshot } from "../SessionSnapshot.ts";
import type { ToolDraft } from "../SessionEvents.ts";
import type { SessionMetricsValue } from "../SessionMetrics.ts";
import type { TranscriptEntryRef } from "./Messages.ts";
import {
  TranscriptFrames,
  retainedBytes,
  type TranscriptBatch,
  type TranscriptRecord,
} from "./TranscriptFrames.ts";
import {
  followLatest,
  forgetTranscriptPosition,
  readTranscriptPosition,
  saveTranscriptPosition,
} from "./TranscriptPosition.ts";
import { markTranscript, measureTranscriptTiming } from "./TranscriptTiming.ts";
import {
  growCoverage,
  readAheadCoverage,
  type AdjacentCoverage,
  type TranscriptUnderfill,
} from "./TranscriptCoverage.ts";
import { maximumReusedBlocks } from "./TranscriptProtocol.ts";
import type {
  TranscriptAnchor,
  TranscriptBlock,
  TranscriptCoverageRequest,
  TranscriptCursor,
  TranscriptEventName,
  TranscriptFrame,
  TranscriptPosition,
  TranscriptRebuild,
  TranscriptTarget,
  TranscriptWindow,
  TranscriptClear,
  TranscriptWatch,
} from "./TranscriptProtocol.ts";
import {
  coversAnchor,
  coversTarget,
  sameEpoch,
  samePosition,
  sameTarget,
} from "./TranscriptBoardCoverage.ts";
export interface TranscriptPublication {
  readonly cursor: TranscriptCursor;
  readonly window: TranscriptWindow;
  readonly snapshot: SessionSnapshot | null;
  readonly snapshotOrder: number;
  readonly drafts: readonly ToolDraft[];
  readonly metrics: SessionMetricsValue | null;
  readonly placedInputIds: readonly string[];
  readonly questionsNotice: string | null;
  readonly snapshotNotice: string;
  readonly promptQueueNotice: string | null;
  readonly target: TranscriptTarget;
  readonly placement?: TranscriptPosition;
  readonly bytes: number;
  readonly rowStamp?: string;
}

export interface TranscriptChatView {
  readonly ready: TranscriptPublication | null;
  readonly staging: TranscriptPublication | null;
  // Placement commands and follow mode are observable; scrolling is not.
  readonly position: TranscriptPosition;
  readonly openWork: ReadonlySet<string>;
  readonly foldGeneration: number;
  readonly current: boolean;
  // Only an applied publication can supply session facts. A cached board is not confirmation.
  readonly sessionFacts: "unconfirmed" | "confirmed" | "held";
  readonly seekingLatest: boolean;
  readonly loadingAdjacent: "before" | "after" | null;
  readonly error: string | null;
  readonly projection: TranscriptRebuild | null;
  readonly invalidation: number;
}

const byteBudget = 12 * 1024 * 1024;
const hiddenBudget = 4 * 1024 * 1024;
const recentChats = 20;
const reusedByWindow = new WeakMap<TranscriptWindow, readonly TranscriptRecord[]>();
const latest = { kind: "tail" } as const;
const inactiveBoard = {
  staging: null,
  current: false,
  loadingAdjacent: null,
  sessionFacts: "unconfirmed",
} as const;
const initialView: TranscriptChatView = {
  ...inactiveBoard,
  ready: null,
  position: followLatest,
  openWork: new Set(),
  foldGeneration: 0,
  seekingLatest: false,
  error: null,
  projection: null,
  invalidation: 0,
};

interface CachedChat {
  view: TranscriptChatView;
  reading: TranscriptPosition;
}

interface CoveragePlan {
  readonly size: TranscriptCoverageRequest;
  readonly direction?: "before" | "after";
  readonly preserveMounted?: boolean;
  readonly repair?: {
    readonly target: TranscriptTarget;
    readonly placement: TranscriptPosition;
  };
}

type Register = (
  stream: string,
  request: TranscriptWatch | TranscriptClear,
  signal: AbortSignal,
) => Promise<void>;

interface WatchOptions {
  readonly explicit?: boolean;
  readonly repairs?: number;
  readonly retry?: boolean;
  readonly coverage?: CoveragePlan | undefined;
}

interface Watch {
  readonly started: number;
  readonly request: TranscriptWatch;
  readonly explicit: boolean;
  readonly coverage: CoveragePlan | undefined;
  readonly frames: TranscriptFrames;
  pins: ReadonlyMap<string, TranscriptBlock> | null;
  rejectedLayout: boolean;
  receivedFrame: boolean;
  received: TranscriptPublication | null;
  replacement?: { target: TranscriptTarget; options: WatchOptions };
  watermark: string | null;
  repairs: number;
  timer: ReturnType<typeof setTimeout> | undefined;
}

// One watch owns the exact received splice base. Only measured offers update applied chat facts.
export class TranscriptSync {
  private readonly chats = new Map<string, CachedChat>();
  private readonly foldStates = new Map<
    string,
    Pick<TranscriptChatView, "openWork" | "foldGeneration"> & { root: string }
  >();
  private readonly listeners = new Map<string, Set<() => void>>();
  private session: string | null = null;
  private stream: string | null = null;
  private rowSpliceStream: string | null = null;
  private registered = false;
  private displayed: string | null = null;
  private root: string | undefined;
  private displayedRoot: string | undefined;
  private watch: Watch | null = null;
  private deferred: TranscriptTarget | null = null;
  private command = 0;
  private slowDelivery = false;
  private registration: AbortController | null = null;
  private pendingPosition: { session: string; position: TranscriptPosition } | null = null;
  private positionTimer: ReturnType<typeof setTimeout> | undefined;

  private readonly register: Register;
  private readonly measure: () => { width: number; height: number };
  private readonly loadPosition: typeof readTranscriptPosition;
  private readonly writePosition: typeof saveTranscriptPosition;
  private readonly makeId: () => string;

  constructor(
    register: Register,
    measure: () => { width: number; height: number },
    readPosition = readTranscriptPosition,
    writePosition = saveTranscriptPosition,
    makeId = newUuid,
  ) {
    this.register = register;
    this.measure = measure;
    this.loadPosition = readPosition;
    this.writePosition = writePosition;
    this.makeId = makeId;
  }

  // Older v4 hosts reject unknown watch properties. Support belongs to one connection.
  enableRowSplices(stream: string): void {
    this.rowSpliceStream = stream;
  }

  prepareInitialWatch(
    stream: string,
    open: readonly string[],
    signal: AbortSignal,
  ): TranscriptWatch | undefined {
    const session = this.session;
    if (
      !session ||
      this.root ||
      !open.includes(session) ||
      this.registered ||
      this.watch ||
      this.deferred ||
      (this.stream && this.stream !== stream)
    )
      return;
    // The stream handshake can precede the next layout effect. Match frames immediately,
    // but don't offer a board or enable commands until select sees the registration ack.
    this.stream = stream;
    const watch = this.startWatch(session, stream, this.readingTarget(session), {});
    signal.addEventListener(
      "abort",
      () => {
        if (this.watch === watch) this.stopWatch();
      },
      { once: true },
    );
    markWatchSent(watch.request);
    return watch.request;
  }

  get extendedReadAhead(): boolean {
    return this.slowDelivery;
  }

  read(session: string): TranscriptChatView {
    return this.chats.get(session)?.view ?? initialView;
  }

  readingPosition(session: string): TranscriptPosition {
    return this.chats.get(session)?.reading ?? followLatest;
  }

  listen(session: string, listener: () => void): () => void {
    const listeners = this.listeners.get(session) ?? new Set();
    listeners.add(listener);
    this.listeners.set(session, listeners);
    return () => {
      listeners.delete(listener);
      if (!listeners.size) this.listeners.delete(session);
    };
  }

  select({
    session,
    stream,
    displayed = null,
    paused = false,
    root,
    displayedRoot,
    registered = true,
  }: {
    session: string | null;
    stream: string | null;
    displayed?: string | null;
    paused?: boolean;
    root?: string | undefined;
    displayedRoot?: string | undefined;
    registered?: boolean;
  }): void {
    if (paused) stream = null;
    registered = Boolean(session && stream && registered);
    const priorStream = this.stream;
    const connectionContinues = stream !== null && stream === priorStream;
    const priorDisplayed = this.displayed;
    if (
      priorDisplayed &&
      this.read(priorDisplayed).sessionFacts === "held" &&
      (!connectionContinues || priorDisplayed !== displayed || priorDisplayed === session)
    )
      this.unconfirm(priorDisplayed);
    this.displayed = displayed;
    this.displayedRoot = displayedRoot;
    const switching = this.session !== session;
    const changed = switching || this.root !== root || priorStream !== stream;
    const initial = this.watch;
    if (!changed && !this.registered && registered && initial && !this.deferred) {
      this.registered = true;
      if (initial.replacement) this.open(initial.replacement.target, initial.replacement.options);
      else if (initial.received)
        this.offer(initial, this.read(initial.request.session), initial.received);
    } else if (changed || this.registered !== registered) {
      if (switching && session) markTranscript("open");
      this.deferred = switching ? null : this.pendingExplicitTarget();
      // Destination registration can lag; the displayed composer still owns its commands.
      const handoff =
        switching && session !== null && displayed === this.session && connectionContinues;
      const hadWatch = this.registered || this.watch !== null;
      this.stopWatch(handoff ? "held" : "unconfirmed");
      this.flushPosition();
      // Disconnect disposes the page; hiding it drops all subscriptions in one update.
      if (priorStream && connectionContinues && hadWatch && !registered)
        this.post(priorStream, { version: 4, command: ++this.command });
      this.session = session;
      this.root = root;
      this.stream = stream;
      this.registered = registered;
      if (session) {
        const remembered = this.chats.get(session);
        this.chats.delete(session);
        if (remembered) this.chats.set(session, remembered);
        else {
          const folds = this.foldStates.get(session);
          this.publish(session, {
            ...initialView,
            ...(folds && { openWork: folds.openWork, foldGeneration: folds.foldGeneration }),
            position: this.loadPosition(session),
          });
        }
      }
      if (session && registered) {
        const target = this.deferred;
        this.deferred = null;
        this.open(target ?? this.readingTarget(session), { explicit: target !== null });
      }
    }
    for (const id of this.chats.keys()) {
      if (this.chats.size <= recentChats) break;
      if (id !== session && id !== displayed) this.chats.delete(id);
    }
    this.trimReady(paused ? hiddenBudget : byteBudget, paused);
  }

  forget(session: string): void {
    if (this.session === session) this.select({ session: null, stream: this.stream });
    if (this.pendingPosition?.session === session) this.flushPosition();
    this.invalidate(session);
    this.chats.delete(session);
    this.forgetReadingState(session);
  }

  // Keep a displayed board intact during a remote close handoff, but do not reuse its folds.
  forgetReadingState(session: string): void {
    if (this.pendingPosition?.session === session) this.flushPosition();
    this.unconfirm(session);
    if (this.session && this.root === session) this.unconfirm(this.session);
    if (this.displayed && this.displayedRoot === session) this.unconfirm(this.displayed);
    for (const [id, folds] of this.foldStates) {
      if (id !== session && folds.root !== session) continue;
      this.foldStates.delete(id);
      const chat = this.chats.get(id);
      if (chat) chat.view = { ...chat.view, openWork: initialView.openWork, foldGeneration: 0 };
    }
    forgetTranscriptPosition(session);
  }

  seek(session: string, target: TranscriptTarget): void {
    if (session !== this.session) return;
    if (target.kind === "tail") this.setPosition(session, followLatest, false);
    const watch = this.watch;
    if (watch?.explicit && this.isPending(watch) && sameTarget(watch.request.target, target))
      return;
    if (this.registered) this.open(target, { explicit: true });
    else this.deferred = target;
  }

  seekTailForSend(session: string): void {
    const watch = this.watch;
    const view = this.read(session);
    // A confirmed tail watch already receives this submission and its reply.
    if (
      watch?.request.session === session &&
      watch.request.target.kind === "tail" &&
      !watch.rejectedLayout &&
      view.current &&
      view.sessionFacts === "confirmed" &&
      view.ready?.window.hasAfter === false &&
      this.readingPosition(session).followsLatest
    )
      return;
    this.seek(session, latest);
  }

  loadAdjacent(
    session: string,
    displayed: TranscriptWindow,
    anchor: TranscriptAnchor,
    coverage: AdjacentCoverage,
  ): void {
    const { direction, preserveMounted } = coverage;
    const watch = this.watch;
    const view = this.read(session);
    if (
      watch?.request.session !== session ||
      view.error !== null ||
      view.ready?.window !== displayed
    )
      return;
    const upgrade =
      preserveMounted &&
      !watch.explicit &&
      !!watch.coverage?.direction &&
      !watch.coverage.preserveMounted &&
      !watch.coverage.repair;
    if (
      this.isPending(watch) &&
      !upgrade &&
      (watch.explicit ||
        (watch.coverage && (!watch.coverage.direction || watch.coverage.direction === direction)))
    )
      return;
    if (
      watch.coverage &&
      !watch.coverage.repair &&
      !upgrade &&
      watch.coverage.direction === direction &&
      sameTarget(watch.request.target, anchor)
    )
      return;
    if (this.slowDelivery && !preserveMounted)
      coverage = readAheadCoverage(direction, coverage.size.maximumBlocks);
    this.open(anchor, { coverage });
  }

  toggleFold(
    session: string,
    entry: TranscriptEntryRef,
    viewportOffset: number,
    reading?: TranscriptPosition,
  ): void {
    if (session !== this.session) return;
    const view = this.read(session);
    // Supersede pending toggles, but after a failure toggle what is still visible.
    const openWork = new Set(view.error && view.ready ? view.ready.window.openWork : view.openWork);
    if (!openWork.delete(entry.executionId)) {
      if (openWork.size === 128) openWork.delete(openWork.values().next().value!);
      openWork.add(entry.executionId);
    }
    const target =
      reading?.target ?? ({ kind: "anchor", entry, utf8Offset: 0, before: true } as const);
    const folds = { openWork, foldGeneration: view.foldGeneration + 1 };
    if (openWork.size) this.foldStates.set(session, { ...folds, root: this.root ?? session });
    else this.foldStates.delete(session);
    this.publish(session, { ...view, ...folds });
    this.setPosition(
      session,
      {
        target,
        viewportOffset: reading?.target ? reading.viewportOffset : viewportOffset,
        followsLatest: false,
      },
      false,
    );
    if (this.registered) this.open(target, { explicit: true });
    else this.deferred = target;
  }

  retry(session: string): void {
    if (session !== this.session || this.read(session).projection?.retryable === false) return;
    this.open(this.watch?.request.target ?? this.readingTarget(session), {
      explicit: this.watch?.explicit ?? false,
      retry: true,
      coverage: this.watch?.coverage,
    });
  }

  refresh(session: string): void {
    if (session === this.session && !this.read(session).projection)
      this.open(this.readingTarget(session));
  }

  setPosition(session: string, position: TranscriptPosition, rewatch = true): void {
    this.updatePosition(session, position, rewatch, true);
  }

  recordPosition(session: string, position: TranscriptPosition): void {
    this.updatePosition(session, position, true, false);
  }

  private updatePosition(
    session: string,
    position: TranscriptPosition,
    rewatch: boolean,
    commanded: boolean,
  ): void {
    const prior = this.readingPosition(session);
    if (samePosition(prior, position)) return;
    const view = this.read(session);
    const chat = this.chats.get(session);
    if (chat) chat.reading = position;
    if (this.pendingPosition?.session !== session) this.flushPosition();
    this.pendingPosition = { session, position };
    this.positionTimer ??= setTimeout(() => this.flushPosition(), 250);
    const followChanged = prior.followsLatest !== position.followsLatest;
    if (commanded || followChanged || !chat) this.publish(session, { ...view, position });
    const watch = this.watch;
    if (!rewatch || !watch || view.error !== null || session !== this.session) return;
    const pending = this.isPending(watch);
    if (pending && watch.explicit) return;
    if (followChanged || (pending && view.ready && watch.coverage?.repair)) {
      const reading = this.readingTarget(session);
      if (!sameTarget(watch.request.target, reading)) this.open(reading);
    } else if (view.staging) {
      this.recenterReading(watch, view.staging.window);
    }
  }

  flushPosition(): void {
    clearTimeout(this.positionTimer);
    this.positionTimer = undefined;
    if (this.pendingPosition)
      this.writePosition(this.pendingPosition.session, this.pendingPosition.position);
    this.pendingPosition = null;
  }

  canApply(session: string, window: TranscriptWindow): boolean {
    if (session !== this.session) return false;
    const view = this.read(session);
    if (view.staging) return view.staging.window === window;
    const retained = view.ready;
    if (retained?.window !== window) return false;
    if (view.current) return true;
    if (
      this.watch?.explicit ||
      this.watch?.rejectedLayout ||
      this.deferred ||
      retained.window.openWork !== view.openWork
    )
      return false;
    const target = this.readingTarget(session);
    return target.kind === "tail" ? !window.hasAfter : coversAnchor(target, window);
  }

  apply(session: string, window: TranscriptWindow): void {
    const watch = this.watch;
    const view = this.read(session);
    if (!watch || session !== this.session || view.staging?.window !== window) return;
    const next = watch.received;
    // Include metadata received during layout, but measure a different window separately.
    const ready = next?.window === window ? next : view.staging;
    this.confirm(watch, view, ready);
    if (next && next !== ready && this.watch === watch && watch.received === next)
      this.stage(watch, this.read(session), next);
  }

  failLayout(session: string, window: TranscriptWindow, underfill?: TranscriptUnderfill): void {
    const watch = this.watch;
    if (!watch || watch.request.session !== session) return;
    const view = this.read(session);
    const offer = view.staging?.window === window ? view.staging : watch.received;
    if (offer?.window !== window) {
      if (view.ready?.window === window) watch.rejectedLayout = true;
      return;
    }
    if (!underfill) {
      this.fail(watch, "The requested transcript position was not reached.");
      return;
    }
    const { placement } = underfill;
    const target = placement.followsLatest ? latest : (placement.target ?? window.anchor);
    const size = growCoverage(window.blocks.length, underfill, watch.coverage?.size);
    if (!target || !size) {
      this.fail(watch, "The transcript exceeds the viewport coverage limit.");
      return;
    }
    this.open(target, {
      explicit: watch.explicit && !view.current,
      coverage: {
        size,
        ...(watch.coverage?.direction && { direction: watch.coverage.direction }),
        repair: { target: offer.target, placement },
      },
    });
  }

  receive(name: TranscriptEventName, frame: TranscriptFrame, characters: number): void {
    const watch = this.watch;
    if (
      !watch ||
      watch.replacement ||
      frame.requestId !== watch.request.requestId ||
      frame.session !== watch.request.session
    )
      return;
    watch.receivedFrame = true;
    if (name === "transcriptInvalidate") {
      for (const board of watch.request.retainedBoards ?? []) {
        if (!frame.invalidatedSessions?.includes(board.session)) continue;
        const ready = this.read(board.session).ready;
        const rows = ready?.window.rows;
        if (
          ready?.cursor.historyRevision === board.historyRevision &&
          rows?.length === board.ordinals.length &&
          rows.every((row, index) => row.entryOrder === board.ordinals[index])
        )
          this.invalidate(board.session);
      }
      // The publisher follows an active revision change with an ordered reset.
      return;
    }
    if (name === "transcriptReset" && frame.reason === "historyChanged")
      this.invalidate(frame.session);
    if (this.read(frame.session).error !== null) return;
    if (name === "transcriptReset") {
      this.unconfirm(frame.session);
      this.reset(watch, frame);
      return;
    }
    if (name === "transcriptProjection") {
      const projection = frame.projection;
      if (!projection) return;
      if (projection.error) {
        this.fail(watch, "The requested transcript could not be formatted.", projection);
        return;
      }
      clearTimeout(watch.timer);
      this.publish(frame.session, { ...this.read(frame.session), projection, current: false });
      return;
    }
    try {
      this.receiveBoard(watch, name, frame, characters);
    } catch (cause) {
      this.recover(watch, errorMessage(cause, "Invalid transcript update."));
    }
  }

  private receiveBoard(
    watch: Watch,
    name: "transcriptSnapshot" | "transcriptDelta" | "transcriptHeartbeat",
    frame: TranscriptFrame,
    characters: number,
  ): void {
    const prior = watch.received;
    const sameBoard =
      prior &&
      sameEpoch(frame, prior.cursor) &&
      frame.formatterVersion === prior.window.formatterVersion;
    if (
      typeof frame.watermark !== "string" ||
      !frame.watermark ||
      frame.watermark.length > 128 ||
      (frame.rowStamp !== undefined &&
        (!frame.window ||
          typeof frame.rowStamp !== "string" ||
          !/^[0-9A-F]{64}$/.test(frame.rowStamp)))
    )
      throw new Error("Invalid transcript watermark or row stamp.");
    if (name === "transcriptHeartbeat") {
      if (
        watch.frames.retainedBytes ||
        !sameBoard ||
        frame.sequence !== prior.cursor.sequence ||
        frame.watermark !== watch.watermark
      )
        throw new Error("The transcript stream missed an update.");
      return;
    }
    // Ignore duplicate parts of an already completed sequence, not a future splice with a stale base.
    if (sameBoard && frame.sequence <= prior.cursor.sequence) return;
    const snapshot = name === "transcriptSnapshot";
    if (
      snapshot
        ? prior !== null || frame.sequence !== 1 || frame.baseSequence !== undefined
        : !sameBoard ||
          frame.baseSequence !== prior.cursor.sequence ||
          frame.sequence !== prior.cursor.sequence + 1
    )
      throw new Error("The transcript stream missed an update.");
    const offered = watch.request.retainedBlocks;
    const pins =
      snapshot &&
      offered?.historyRevision === frame.historyRevision &&
      offered.formatterVersion === frame.formatterVersion
        ? watch.pins
        : null;
    this.admit(watch, watch.frames.retainedBytes + characters * 6);
    const batch = watch.frames.read(frame, characters, snapshot, prior?.window ?? null, pins);
    if (batch) {
      watch.pins = null;
      this.accept(watch, batch, frame.watermark);
    }
  }

  private accept(
    watch: Watch,
    { frame, window, bytes, reused }: TranscriptBatch,
    watermark: string,
  ): void {
    const prior = watch.received;
    const view = this.read(frame.session);
    const target = frame.target ?? (watch.coverage ? null : prior?.target) ?? watch.request.target;
    // A metadata-only delta inherits the last window; it cannot establish a board.
    const received = window ?? prior?.window;
    if (!received || (window && !coversTarget(watch.request.target, target, window)))
      throw new Error("The requested transcript position was not reached.");
    const before = view.ready;
    if (
      before &&
      (frame.historyRevision < before.cursor.historyRevision ||
        (window &&
          frame.historyRevision === before.cursor.historyRevision &&
          window.state.positionVersion < before.window.state.positionVersion))
    )
      throw new Error("A stale transcript viewport was returned.");
    if (
      frame.snapshot &&
      (frame.snapshot.sessionId !== frame.session ||
        frame.snapshot.historyRevision !== frame.historyRevision)
    )
      throw new Error("The chat state does not match the transcript.");
    if (before && frame.historyRevision > before.cursor.historyRevision)
      this.unconfirm(frame.session);
    const rowStamp = window ? frame.rowStamp : prior?.rowStamp;
    // The same blocks can cover a new reading position. Explicit seeks still need layout.
    const confirmed =
      !prior &&
      !watch.explicit &&
      !watch.rejectedLayout &&
      window &&
      before &&
      rowStamp &&
      before.rowStamp === rowStamp &&
      !before.drafts.length &&
      !frame.drafts?.length &&
      sameRetainedLayout(before.window, window) &&
      before.window.openWork === view.openWork
        ? before
        : null;
    const nextWindow =
      confirmed?.window ?? (window ? { ...window, openWork: view.openWork } : received);
    if (!confirmed && reused.length) {
      // Frame admission already charged the incoming JSON. Only reused records add bytes.
      reusedByWindow.set(nextWindow, reused);
      this.admit(watch, bytes, nextWindow);
    }
    // Time the complete first window, not the POST acknowledgement or later live updates.
    // Ignore deferred formatting and leave a gap between switching on and off.
    if (!prior && !view.projection)
      this.slowDelivery = performance.now() - watch.started > (this.slowDelivery ? 80 : 150);
    watch.watermark = watermark;
    const snapshot = frame.snapshot ?? prior?.snapshot ?? null;
    watch.received = {
      cursor: {
        epoch: frame.epoch,
        sequence: frame.sequence,
        historyRevision: frame.historyRevision,
      },
      window: nextWindow,
      ...(rowStamp ? { rowStamp } : {}),
      snapshot,
      snapshotOrder: frame.snapshot ? nextSnapshotOrder() : (prior?.snapshotOrder ?? 0),
      drafts: frame.drafts ?? prior?.drafts ?? [],
      metrics: frame.metrics === undefined ? (prior?.metrics ?? null) : frame.metrics,
      placedInputIds: frame.placedInputIds ?? prior?.placedInputIds ?? [],
      questionsNotice:
        frame.questionsVersion === undefined
          ? (prior?.questionsNotice ?? null)
          : `${this.stream}:${frame.questionsVersion}`,
      // Server change versions are scoped to the connection, not the viewport epoch.
      snapshotNotice:
        frame.snapshotVersion !== undefined
          ? `${this.stream}:${frame.historyRevision}:${frame.snapshotVersion}`
          : !frame.snapshot && prior
            ? prior.snapshotNotice
            : `${frame.epoch}:${frame.sequence}`,
      promptQueueNotice:
        snapshot?.promptQueueVersion === undefined
          ? null
          : `${this.stream}:${frame.historyRevision}:${snapshot.promptQueueVersion}`,
      target: watch.coverage?.repair?.target ?? target,
      ...(watch.coverage?.repair && watch.explicit && !view.current
        ? { placement: watch.coverage.repair.placement }
        : {}),
      bytes: window ? Math.max(confirmed?.bytes ?? 0, bytes) : (prior?.bytes ?? 0),
    };
    clearTimeout(watch.timer);
    // A complete batch supersedes earlier formatting notices. Layout alone never does.
    const active = this.read(frame.session);
    const updated = active.projection ? { ...active, projection: null } : active;
    if (!this.registered || active.staging) {
      if (active.projection) this.publish(frame.session, updated);
    } else this.offer(watch, updated, watch.received);
  }

  private offer(watch: Watch, view: TranscriptChatView, publication: TranscriptPublication): void {
    if (publication.window === view.ready?.window) this.confirm(watch, view, publication);
    else this.stage(watch, view, publication);
  }

  private stage(watch: Watch, view: TranscriptChatView, staging: TranscriptPublication): void {
    if (!this.recenterReading(watch, staging.window))
      this.publish(watch.request.session, { ...view, staging });
  }

  private confirm(watch: Watch, view: TranscriptChatView, ready: TranscriptPublication): void {
    watch.repairs = 0;
    this.publish(watch.request.session, {
      ...view,
      ready,
      staging: null,
      current: !view.projection,
      sessionFacts: "confirmed",
      seekingLatest: view.staging ? false : view.seekingLatest,
      loadingAdjacent: null,
    });
  }

  // The reader can outscroll the first watch away from latest as well as an adjacent page.
  private recenterReading(watch: Watch, window: TranscriptWindow): boolean {
    const { coverage, request } = watch;
    if (watch.explicit || coverage?.repair || request.target.kind !== "anchor") return false;
    const reading = this.readingTarget(request.session);
    if (
      reading.kind !== "anchor" ||
      reading.entry.historyRevision !== window.state.historyRevision ||
      sameTarget(request.target, reading) ||
      coversAnchor(reading, window)
    )
      return false;
    this.open(reading, { coverage });
    return true;
  }

  private admit(watch: Watch, extra: number, nextWindow: TranscriptWindow | null = null): void {
    const view = this.read(watch.request.session);
    const boards = new Map<TranscriptWindow, number>();
    for (const publication of [
      view.ready,
      view.staging,
      watch.received,
      this.displayed ? this.read(this.displayed).ready : null,
    ]) {
      if (publication) boards.set(publication.window, publication.bytes);
    }
    if (nextWindow) boards.set(nextWindow, extra);
    let bytes = nextWindow ? 0 : extra;
    const seen = new Set<TranscriptRecord>();
    for (const [window, size] of boards) {
      bytes += size;
      for (const record of reusedByWindow.get(window) ?? [])
        if (seen.has(record)) bytes -= retainedBytes(record);
      for (const block of window.blocks) seen.add(block);
      for (const row of window.rows) seen.add(row);
    }
    this.trimReady(byteBudget - bytes, false, true);
    if (bytes > byteBudget)
      throw new Error("The transcript update exceeds the client memory limit.");
  }

  // Budget optional boards after visible, received and staging data. Evict oldest first.
  private trimReady(budget: number, paused: boolean, optionalOnly = false): void {
    let bytes = 0;
    for (const [id, { view }] of this.chats)
      if (!optionalOnly || (id !== this.session && id !== this.displayed))
        bytes += view.ready?.bytes ?? 0;
    for (const [id, { view }] of this.chats) {
      if (bytes <= budget) break;
      if (!view.ready || (!paused && (id === this.session || id === this.displayed))) continue;
      bytes -= view.ready.bytes;
      this.publish(id, { ...view, ready: null, current: false, sessionFacts: "unconfirmed" });
    }
  }

  private pendingExplicitTarget(): TranscriptTarget | null {
    const watch = this.watch;
    return watch?.explicit && this.isPending(watch)
      ? (watch.coverage?.repair?.target ?? watch.request.target)
      : this.deferred;
  }

  private isPending(watch: Watch): boolean {
    const view = this.read(watch.request.session);
    return view.error === null && !view.current;
  }

  private reset(watch: Watch, frame: TranscriptFrame): void {
    switch (frame.reason) {
      case "targetUnavailable": {
        const { session, target } = watch.request;
        if (watch.explicit || target.kind !== "anchor") {
          this.fail(watch, "The requested transcript position no longer exists.");
        } else if (frame.historyRevision > target.entry.historyRevision) {
          // An edit can change the revision without removing the reader's entry.
          const anchor = {
            ...target,
            entry: { ...target.entry, historyRevision: frame.historyRevision },
          };
          this.setPosition(session, { ...this.readingPosition(session), target: anchor }, false);
          this.open(anchor, { repairs: 1 });
        } else {
          // Editing truncates the changed suffix. Stay a reader at its surviving boundary.
          this.open({ kind: "fraction", fraction: 1 }, { repairs: 1 });
        }
        break;
      }
      case "frameTooLarge":
        this.fail(watch, "The transcript viewport exceeds the transfer limit.");
        break;
      case "readFailed":
        this.fail(watch, "The transcript viewport could not be read.");
        break;
      default:
        this.recover(watch, "The transcript stream missed an update.");
    }
  }

  private recover(watch: Watch, reason: string): void {
    if (watch.repairs) this.fail(watch, reason);
    else {
      const pending = this.isPending(watch);
      const explicit = watch.explicit && pending;
      const coverage = pending ? watch.coverage : undefined;
      this.unconfirm(watch.request.session);
      this.open(
        explicit || coverage ? watch.request.target : this.readingTarget(watch.request.session),
        { explicit, repairs: 1, coverage },
      );
    }
  }

  private fail(watch: Watch, error: string, projection: TranscriptRebuild | null = null): void {
    this.release(watch);
    const session = watch.request.session;
    this.publish(session, {
      ...this.read(session),
      ...inactiveBoard,
      error,
      projection,
    });
  }

  private invalidate(session: string): void {
    if (this.watch?.request.session === session) {
      this.watch.pins = null;
      this.watch.frames.clear();
    }
    const view = this.read(session);
    this.publish(session, {
      ...view,
      ...inactiveBoard,
      ready: null,
      invalidation: view.invalidation + 1,
    });
  }

  private readingTarget(session: string): TranscriptAnchor | typeof latest {
    const { followsLatest, target } = this.readingPosition(session);
    return followsLatest ? latest : (target ?? latest);
  }

  private open(target: TranscriptTarget, options: WatchOptions = {}): void {
    const { session, stream } = this;
    if (!session || !stream) return;
    if (!this.registered) {
      // An early reset can require a different target or a body-only retry after the ack.
      if (this.watch) {
        this.release(this.watch);
        this.watch.replacement = { target, options };
      }
      return;
    }
    const watch = this.startWatch(session, stream, target, options);
    this.post(stream, watch.request, watch);
  }

  private startWatch(
    session: string,
    stream: string,
    target: TranscriptTarget,
    { explicit = false, repairs = 0, retry = false, coverage }: WatchOptions,
  ): Watch {
    this.stopWatch();
    const view = this.read(session);
    const size = this.measure();
    const retainedBoards = [...new Set([session, this.displayed])].flatMap((id) => {
      const board = id ? this.read(id).ready : null;
      if (!id || !board) return [];
      const root = id === session ? this.root : this.displayedRoot;
      return [
        {
          session: id,
          ...(root ? { root } : {}),
          historyRevision: board.cursor.historyRevision,
          ordinals: board.window.rows.map((row) => row.entryOrder),
        },
      ];
    });
    const retained = view.ready;
    const blocks =
      !repairs && !retry ? retained?.window.blocks.slice(0, maximumReusedBlocks) : null;
    const retainedBlocks =
      retained && blocks?.length
        ? {
            historyRevision: retained.cursor.historyRevision,
            formatterVersion: retained.window.formatterVersion,
            blocks: blocks.map(({ id, contentStamp }) => ({ id, contentStamp })),
          }
        : null;
    // Treat detaching from the tail as an older-edge read so a selection can upgrade it.
    if (
      this.slowDelivery &&
      !explicit &&
      !coverage &&
      target.kind === "anchor" &&
      retained?.target.kind === "tail"
    )
      coverage = readAheadCoverage("before");
    const request: TranscriptWatch = {
      version: 4,
      ...(stream === this.rowSpliceStream ? { rowSplices: true } : {}),
      command: ++this.command,
      session,
      ...(this.root ? { root: this.root } : {}),
      requestId: this.makeId(),
      target,
      viewportWidth: Math.max(1, Math.round(size.width)),
      viewportHeight: Math.max(1, Math.round(size.height)),
      ...(coverage ? { coverage: coverage.size } : {}),
      ...(view.foldGeneration
        ? { foldGeneration: view.foldGeneration, openWork: [...view.openWork] }
        : {}),
      ...(retainedBoards.length ? { retainedBoards } : {}),
      ...(retainedBlocks ? { retainedBlocks } : {}),
      ...(retry ? { retry: true } : {}),
    };
    const watch: Watch = {
      started: performance.now(),
      request,
      explicit,
      coverage,
      repairs,
      frames: new TranscriptFrames(),
      pins: blocks?.length ? new Map(blocks.map((block) => [block.id, block])) : null,
      rejectedLayout: false,
      receivedFrame: false,
      received: null,
      watermark: null,
      timer: undefined,
    };
    watch.timer = setTimeout(() => {
      if (this.watch === watch) this.fail(watch, "The transcript viewport did not arrive.");
    }, 25_000);
    this.watch = watch;
    this.publish(session, {
      ...view,
      seekingLatest: target.kind === "tail" && (explicit || view.ready?.target.kind !== "tail"),
      loadingAdjacent: coverage?.direction ?? null,
      error: null,
      projection: null,
    });
    return watch;
  }

  private release(watch: Watch): void {
    clearTimeout(watch.timer);
    watch.frames.clear();
    watch.pins = null;
    watch.received = null;
  }

  private stopWatch(sessionFacts?: "unconfirmed" | "held"): void {
    const watch = this.watch;
    this.watch = null;
    this.registration?.abort();
    this.registration = null;
    if (!watch) return;
    this.release(watch);
    const session = watch.request.session;
    const view = this.read(session);
    this.publish(session, {
      ...view,
      ...inactiveBoard,
      sessionFacts:
        view.sessionFacts === "unconfirmed" ? "unconfirmed" : (sessionFacts ?? view.sessionFacts),
      seekingLatest: false,
    });
  }

  private unconfirm(session: string): void {
    const view = this.read(session);
    if (view.sessionFacts !== "unconfirmed")
      this.publish(session, { ...view, sessionFacts: "unconfirmed" });
  }

  private post(stream: string, request: TranscriptWatch | TranscriptClear, watch?: Watch): void {
    const controller = new AbortController();
    this.registration = controller;
    void this.register(stream, request, controller.signal).catch((cause: unknown) => {
      if (!watch || this.watch !== watch || controller.signal.aborted) return;
      if (cause instanceof RequestError && (cause.status === 403 || cause.status === 404))
        this.invalidate(watch.request.session);
      if (this.watch !== watch || this.read(watch.request.session).error !== null) return;
      if (cause instanceof DOMException && cause.name === "TimeoutError") {
        // A matching stream frame proves registration even if the POST acknowledgement was lost.
        if (!watch.receivedFrame) this.recover(watch, "Transcript connection timed out.");
        return;
      }
      this.fail(watch, errorMessage(cause, "Could not watch the transcript."));
    });
  }

  private publish(session: string, view: TranscriptChatView): void {
    const chat = this.chats.get(session);
    if (chat) chat.view = view;
    else this.chats.set(session, { view, reading: view.position });
    for (const listener of this.listeners.get(session) ?? []) listener();
  }
}

function sameRetainedLayout(before: TranscriptWindow, next: TranscriptWindow): boolean {
  return (
    before.state.sessionId === next.state.sessionId &&
    before.state.historyRevision === next.state.historyRevision &&
    before.state.positionVersion === next.state.positionVersion &&
    before.state.entryCount === next.state.entryCount &&
    before.state.totalWeight === next.state.totalWeight &&
    before.workVersion === next.workVersion &&
    before.formatterVersion === next.formatterVersion &&
    before.hasBefore === next.hasBefore &&
    before.hasAfter === next.hasAfter &&
    before.beforeCursor === next.beforeCursor &&
    before.afterCursor === next.afterCursor &&
    (before.anchor && next.anchor
      ? sameTarget(before.anchor, next.anchor)
      : before.anchor === next.anchor) &&
    before.blocks.length === next.blocks.length &&
    before.blocks.every((block, index) => block === next.blocks[index])
  );
}

function markWatchSent(watch: TranscriptWatch): void {
  if (measureTranscriptTiming)
    markTranscript("watch-sent", { requestId: watch.requestId, target: watch.target.kind });
}

export function createTranscriptSync(origin: URL): TranscriptSync {
  return new TranscriptSync(async (stream, watch, signal) => {
    // Let synchronous selection and navigation settle before sending the surviving command.
    await Promise.resolve();
    signal.throwIfAborted();
    if ("target" in watch) markWatchSent(watch);
    await requestEmpty(
      new URL(`/api/events/${encodeURIComponent(stream)}/transcript`, origin),
      "POST",
      watch,
      AbortSignal.any([signal, AbortSignal.timeout(10_000)]),
    );
  }, measureTranscriptViewport);
}

function measureTranscriptViewport() {
  // Use the dimensions that the keyed candidate will occupy, including scrollbar gutter.
  const stack = document.querySelector(".transcript-chat-stack");
  const area =
    stack?.querySelector("#chat-view .transcript-viewport") ??
    stack?.querySelector(".transcript-viewport");
  const viewport = area?.querySelector(".transcript-scrollport");
  return {
    width:
      viewport?.clientWidth ||
      area?.clientWidth ||
      stack?.clientWidth ||
      document.documentElement.clientWidth,
    height:
      viewport?.clientHeight ||
      area?.clientHeight ||
      stack?.clientHeight ||
      document.documentElement.clientHeight,
  };
}

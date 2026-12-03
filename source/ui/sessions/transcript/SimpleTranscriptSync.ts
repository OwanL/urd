import { errorMessage } from "../../http/ErrorMessages.ts";
import { RequestError } from "../../http/RequestError.ts";
import { requestEmpty } from "../../http/Requests.ts";
import { newUuid } from "../../Uuid.ts";
import { nextSnapshotOrder } from "../SessionSnapshot.ts";
import type { TranscriptEntryRef } from "./Messages.ts";
import {
  ProjectedTranscriptFrames,
  retainedBlockBytes,
  type ProjectedTranscriptBatch,
  type ProjectedTranscriptLayout,
} from "./ProjectedTranscriptFrames.ts";
import {
  followLatest,
  forgetProjectedPosition,
  readProjectedPosition,
  saveProjectedPosition,
} from "./ProjectedTranscriptPosition.ts";
import { markTranscript, measureProjectedTranscript } from "./ProjectedTranscriptTiming.ts";
import type {
  ProjectedTranscriptBlockBody,
  ProjectedTranscriptEventName,
  ProjectedTranscriptFrame,
  ProjectedTranscriptPosition,
  ProjectedTranscriptTarget,
  ProjectedTranscriptWindow,
  SimpleTranscriptClear,
  SimpleTranscriptWatch,
} from "./ProjectedTranscriptProtocol.ts";
import { coversTarget, sameEpoch, samePosition, sameTarget } from "./TranscriptBoardCoverage.ts";
import {
  measureTranscriptViewport,
  type TranscriptChatView,
  type TranscriptPublication,
  type TranscriptSync,
} from "./TranscriptSync.ts";

const byteBudget = 12 * 1024 * 1024;
const hiddenBudget = 4 * 1024 * 1024;
const recentChats = 4;
const emptyValues: ReadonlyMap<string, string> = new Map();
const reusedByWindow = new WeakMap<
  ProjectedTranscriptWindow,
  readonly ProjectedTranscriptBlockBody[]
>();
const latest = { kind: "tail" } as const;
const initialView: TranscriptChatView = {
  ready: null,
  staging: null,
  position: followLatest,
  openWork: new Set(),
  foldGeneration: 0,
  current: false,
  seekingLatest: false,
  error: null,
  projection: null,
  invalidation: 0,
};

type Register = (
  stream: string,
  request: SimpleTranscriptWatch | SimpleTranscriptClear,
  signal: AbortSignal,
) => Promise<void>;

interface Watch {
  readonly request: SimpleTranscriptWatch;
  readonly explicit: boolean;
  readonly frames: ProjectedTranscriptFrames;
  pins: ReadonlyMap<string, ProjectedTranscriptBlockBody> | null;
  rejectedLayout: boolean;
  received: TranscriptPublication | null;
  watermark: string | null;
  repairs: number;
  timer: ReturnType<typeof setTimeout> | undefined;
  failed: boolean;
}

// One watch owns the exact received splice base. Only measured offers update applied chat facts.
export class SimpleTranscriptSync implements TranscriptSync {
  private readonly chats = new Map<string, TranscriptChatView>();
  private readonly listeners = new Map<string, Set<() => void>>();
  private session: string | null = null;
  private stream: string | null = null;
  private displayed: string | null = null;
  private watch: Watch | null = null;
  private deferred: ProjectedTranscriptTarget | null = null;
  private command = 0;
  private registration: AbortController | null = null;
  private pendingPosition: { session: string; position: ProjectedTranscriptPosition } | null = null;
  private positionTimer: ReturnType<typeof setTimeout> | undefined;

  private readonly register: Register;
  private readonly measure: () => { width: number; height: number };
  private readonly readPosition: typeof readProjectedPosition;
  private readonly writePosition: typeof saveProjectedPosition;
  private readonly makeId: () => string;

  constructor(
    register: Register,
    measure: () => { width: number; height: number },
    readPosition = readProjectedPosition,
    writePosition = saveProjectedPosition,
    makeId = newUuid,
  ) {
    this.register = register;
    this.measure = measure;
    this.readPosition = readPosition;
    this.writePosition = writePosition;
    this.makeId = makeId;
  }

  read(session: string): TranscriptChatView {
    return this.chats.get(session) ?? initialView;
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

  select(
    session: string | null,
    stream: string | null,
    displayed: string | null = null,
    paused = false,
  ): void {
    this.displayed = displayed;
    const priorStream = this.stream;
    if (paused) stream = null;
    if (this.session !== session || priorStream !== stream) {
      if (this.session !== session && session) markTranscript("open");
      const prior = this.watch;
      if (this.session !== session) this.deferred = null;
      else if (prior?.explicit && this.isPending(prior)) this.deferred = prior.request.target;
      this.stop();
      this.flushPosition();
      this.session = session;
      this.stream = stream;
      if (priorStream && (!stream || !session))
        this.post(priorStream, { version: 4, command: ++this.command });
      if (session) {
        const remembered = this.chats.get(session);
        this.chats.delete(session);
        this.publish(
          session,
          remembered ?? { ...initialView, position: this.readPosition(session) },
        );
      }
      if (session && stream) {
        const target = this.deferred;
        this.deferred = null;
        this.open(target ?? this.readingTarget(session), target !== null);
      }
    }
    for (const id of this.chats.keys()) {
      if (this.chats.size <= recentChats) break;
      if (id !== session && id !== displayed) this.chats.delete(id);
    }
    this.trimReady(paused ? hiddenBudget : byteBudget, paused);
  }

  forget(session: string): void {
    if (this.session === session) this.select(null, this.stream);
    if (this.pendingPosition?.session === session) this.flushPosition();
    this.invalidate(session);
    this.chats.delete(session);
    forgetProjectedPosition(session);
  }

  seek(session: string, target: ProjectedTranscriptTarget): void {
    if (target.kind === "tail") this.setPosition(session, followLatest, false);
    if (session !== this.session) return;
    const watch = this.watch;
    if (watch?.explicit && this.isPending(watch) && sameTarget(watch.request.target, target))
      return;
    if (this.stream) this.open(target, true);
    else this.deferred = target;
  }

  toggleFold(session: string, entry: TranscriptEntryRef, viewportOffset: number): void {
    if (session !== this.session) return;
    const view = this.read(session);
    const openWork = new Set(view.openWork);
    if (!openWork.delete(entry.executionId)) {
      if (openWork.size === 128) openWork.delete(openWork.values().next().value!);
      openWork.add(entry.executionId);
    }
    const target = { kind: "anchor", entry, utf8Offset: 0, before: true } as const;
    this.publish(session, { ...view, openWork, foldGeneration: view.foldGeneration + 1 });
    this.setPosition(session, { target, viewportOffset, followsLatest: false }, false);
    if (this.stream) this.open(target, true);
    else this.deferred = target;
  }

  retry(session: string): void {
    if (session !== this.session || this.read(session).projection?.retryable === false) return;
    this.open(
      this.watch?.request.target ?? this.readingTarget(session),
      this.watch?.explicit ?? false,
      0,
      true,
    );
  }

  refresh(session: string): void {
    if (session === this.session && !this.read(session).projection)
      this.open(this.readingTarget(session), false);
  }

  setPosition(session: string, position: ProjectedTranscriptPosition, rewatch = true): void {
    const view = this.read(session);
    if (samePosition(view.position, position)) return;
    this.publish(session, { ...view, position });
    if (this.pendingPosition?.session !== session) this.flushPosition();
    this.pendingPosition = { session, position };
    this.positionTimer ??= setTimeout(() => this.flushPosition(), 250);
    const watch = this.watch;
    if (!rewatch || !watch || watch.failed || session !== this.session || this.isPending(watch))
      return;
    if (view.position.followsLatest !== position.followsLatest)
      this.open(this.readingTarget(session), false);
  }

  flushPosition(): void {
    clearTimeout(this.positionTimer);
    this.positionTimer = undefined;
    if (this.pendingPosition)
      this.writePosition(this.pendingPosition.session, this.pendingPosition.position);
    this.pendingPosition = null;
  }

  canApply(session: string, window: ProjectedTranscriptWindow): boolean {
    if (session !== this.session) return false;
    const view = this.read(session);
    if (view.staging) return view.staging.window === window;
    const retained = view.ready;
    if (!retained?.window || retained.window !== window) return false;
    if (view.current) return true;
    if (
      this.watch?.explicit ||
      this.watch?.rejectedLayout ||
      this.deferred ||
      retained.drafts.length ||
      retained.window.openWork !== view.openWork
    )
      return false;
    const target = this.readingTarget(session);
    if (target.kind === "tail") return !retained.window.hasAfter;
    return (
      target.kind === "anchor" &&
      coversTarget(target, target, { ...retained.window, anchor: target })
    );
  }

  apply(session: string, window: ProjectedTranscriptWindow): void {
    const watch = this.watch;
    const view = this.read(session);
    if (!watch || session !== this.session || view.staging?.window !== window) return;
    const received = watch.received;
    this.publish(session, {
      ...view,
      ready: received?.window === window ? received : view.staging,
      staging: null,
      // Later ordered batches do not make this complete in-view target obsolete.
      current: true,
      seekingLatest: false,
    });
    watch.repairs = 0;
    this.offer(watch);
  }

  failLayout(session: string, window: ProjectedTranscriptWindow): void {
    const watch = this.watch;
    if (!watch || watch.request.session !== session) return;
    if (watch.received?.window === window || this.read(session).staging?.window === window)
      this.fail(watch, "The requested transcript viewport did not cover the screen.");
    else if (this.read(session).ready?.window === window) watch.rejectedLayout = true; // This retained layout is not the authoritative offer.
  }

  receive(
    name: ProjectedTranscriptEventName,
    frame: ProjectedTranscriptFrame,
    characters: number,
  ): void {
    const watch = this.watch;
    if (
      !watch ||
      frame.requestId !== watch.request.requestId ||
      frame.session !== watch.request.session
    )
      return;
    if (name === "transcriptInvalidate") {
      for (const board of watch.request.retainedBoards ?? []) {
        if (!frame.invalidatedSessions?.includes(board.session)) continue;
        const ready = this.read(board.session).ready;
        const rows = ready?.window?.rows;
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
    if (watch.failed) return;
    if (name === "transcriptReset") {
      this.reset(watch, frame);
      return;
    }
    if (name === "transcriptProjection") {
      const projection = frame.projection;
      if (!projection) return;
      if (projection.error) this.fail(watch, "The requested transcript could not be formatted.");
      else clearTimeout(watch.timer);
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
    frame: ProjectedTranscriptFrame,
    characters: number,
  ): void {
    const prior = watch.received;
    const sameBoard =
      prior &&
      sameEpoch(frame, prior.cursor) &&
      frame.formatterVersion === prior.window?.formatterVersion;
    if (
      typeof frame.watermark !== "string" ||
      !frame.watermark ||
      frame.watermark.length > 128 ||
      frame.support !== undefined ||
      (frame.rowStamp !== undefined &&
        (!frame.window ||
          typeof frame.rowStamp !== "string" ||
          !/^[0-9A-F]{64}$/.test(frame.rowStamp)))
    )
      throw new Error("Invalid transcript watermark or dependencies.");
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
    { frame, window, bytes, reusedBlocks }: ProjectedTranscriptBatch,
    watermark: string,
  ): void {
    const prior = watch.received;
    const view = this.read(frame.session);
    const target = frame.target ?? prior?.target ?? watch.request.target;
    if ((!prior && !window) || (window && !coversTarget(watch.request.target, target, window)))
      throw new Error("The requested transcript position was not reached.");
    const before = view.ready;
    if (
      before &&
      (frame.historyRevision < before.cursor.historyRevision ||
        (window &&
          before.window &&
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
    const rowStamp = window ? frame.rowStamp : prior?.rowStamp;
    const confirmed =
      !prior &&
      !watch.rejectedLayout &&
      window &&
      before?.window &&
      rowStamp &&
      before.rowStamp === rowStamp &&
      !before.drafts.length &&
      !frame.drafts?.length &&
      sameRetainedLayout(before.window, window) &&
      before.window.openWork === view.openWork
        ? before
        : null;
    const nextWindow =
      confirmed?.window ??
      (window
        ? { ...window, openWork: view.openWork, supportValues: emptyValues }
        : (prior?.window ?? null));
    if (window && nextWindow && !confirmed) reusedByWindow.set(nextWindow, reusedBlocks);
    if (!confirmed) this.admit(watch, bytes, window ? nextWindow : null);
    watch.watermark = watermark;
    watch.received = {
      cursor: {
        epoch: frame.epoch,
        sequence: frame.sequence,
        historyRevision: frame.historyRevision,
      },
      window: nextWindow,
      ...(rowStamp ? { rowStamp } : {}),
      snapshot: frame.snapshot ?? prior?.snapshot ?? null,
      snapshotOrder: frame.snapshot ? nextSnapshotOrder() : (prior?.snapshotOrder ?? 0),
      drafts: frame.drafts ?? prior?.drafts ?? [],
      metrics: frame.metrics === undefined ? (prior?.metrics ?? null) : frame.metrics,
      placedInputIds: frame.placedInputIds ?? prior?.placedInputIds ?? [],
      questionsNotice:
        frame.questionsVersion === undefined
          ? (prior?.questionsNotice ?? null)
          : `${frame.epoch}:${frame.questionsVersion}`,
      snapshotNotice: `${frame.epoch}:${frame.snapshotVersion ?? frame.sequence}`,
      target,
      bytes: window ? Math.max(confirmed?.bytes ?? 0, bytes) : (prior?.bytes ?? 0),
    };
    clearTimeout(watch.timer);
    this.offer(watch);
  }

  private offer(watch: Watch): void {
    const session = watch.request.session;
    const view = this.read(session);
    const next = watch.received;
    if (!next || view.staging) return;
    if (next.window !== view.ready?.window && next.window) {
      this.publish(session, { ...view, staging: next, projection: null, error: null });
    } else if (next !== view.ready) {
      watch.repairs = 0;
      this.publish(session, { ...view, ready: next, current: true, projection: null, error: null });
    }
  }

  private admit(
    watch: Watch,
    extra: number,
    nextWindow: ProjectedTranscriptWindow | null = null,
  ): void {
    const view = this.read(watch.request.session);
    const boards = new Map<ProjectedTranscriptWindow, number>();
    for (const publication of [
      view.ready,
      view.staging,
      watch.received,
      this.displayed ? this.read(this.displayed).ready : null,
    ]) {
      if (publication?.window) boards.set(publication.window, publication.bytes);
    }
    if (nextWindow) boards.set(nextWindow, extra);
    let bytes = nextWindow ? 0 : extra;
    const seen = new Set<ProjectedTranscriptBlockBody>();
    for (const [window, size] of boards) {
      bytes += size;
      for (const block of reusedByWindow.get(window) ?? [])
        if (seen.has(block)) bytes -= retainedBlockBytes(block);
      for (const block of window.blocks) seen.add(block as ProjectedTranscriptBlockBody);
    }
    this.trimReady(byteBudget - bytes, false, true);
    if (bytes > byteBudget)
      throw new Error("The transcript update exceeds the client memory limit.");
  }

  // Budget optional boards after visible, received and staging data. Evict oldest first.
  private trimReady(budget: number, paused: boolean, optionalOnly = false): void {
    let bytes = 0;
    for (const [id, view] of this.chats)
      if (!optionalOnly || (id !== this.session && id !== this.displayed))
        bytes += view.ready?.bytes ?? 0;
    for (const [id, view] of this.chats) {
      if (bytes <= budget) break;
      if (!view.ready || (!paused && (id === this.session || id === this.displayed))) continue;
      bytes -= view.ready.bytes;
      this.publish(id, { ...view, ready: null, current: false });
    }
  }

  private isPending(watch: Watch): boolean {
    return !watch.failed && (!watch.received || !this.read(watch.request.session).current);
  }

  private reset(watch: Watch, frame: ProjectedTranscriptFrame): void {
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
          this.setPosition(session, { ...this.read(session).position, target: anchor }, false);
          this.open(anchor, false, 1);
        } else {
          // Editing truncates the changed suffix. Stay a reader at its surviving boundary.
          this.open({ kind: "fraction", fraction: 1 }, false, 1);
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
      const explicit = watch.explicit && this.isPending(watch);
      this.open(
        explicit ? watch.request.target : this.readingTarget(watch.request.session),
        explicit,
        1,
      );
    }
  }

  private fail(watch: Watch, error: string): void {
    clearTimeout(watch.timer);
    watch.frames.clear();
    watch.pins = null;
    watch.received = null;
    watch.failed = true;
    const session = watch.request.session;
    this.publish(session, { ...this.read(session), staging: null, current: false, error });
  }

  private invalidate(session: string): void {
    if (this.watch?.request.session === session) {
      this.watch.pins = null;
      this.watch.frames.clear();
    }
    const view = this.read(session);
    this.publish(session, {
      ...view,
      staging: null,
      ready: null,
      current: false,
      invalidation: view.invalidation + 1,
    });
  }

  private readingTarget(session: string): ProjectedTranscriptTarget {
    const { position } = this.read(session);
    return position.followsLatest ? latest : (position.target ?? latest);
  }

  private open(
    target: ProjectedTranscriptTarget,
    explicit: boolean,
    repairs = 0,
    retry = false,
  ): void {
    const { session, stream } = this;
    if (!session || !stream) return;
    this.stop();
    const view = this.read(session);
    const size = this.measure();
    const retainedBoards = [...new Set([session, this.displayed])].flatMap((id) => {
      const board = id ? this.read(id).ready : null;
      if (!id || !board?.window) return [];
      return [
        {
          session: id,
          historyRevision: board.cursor.historyRevision,
          ordinals: board.window.rows.map((row) => row.entryOrder),
        },
      ];
    });
    const retained = view.ready;
    const blocks = !repairs && !retry ? retained?.window?.blocks : null;
    const retainedBlocks =
      retained?.window && blocks?.length
        ? {
            historyRevision: retained.cursor.historyRevision,
            formatterVersion: retained.window.formatterVersion,
            blocks: blocks.map(({ id, contentStamp }) => ({ id, contentStamp })),
          }
        : null;
    const request: SimpleTranscriptWatch = {
      version: 4,
      command: ++this.command,
      session,
      requestId: this.makeId(),
      target,
      viewportWidth: Math.max(1, Math.round(size.width)),
      viewportHeight: Math.max(1, Math.round(size.height)),
      ...(view.foldGeneration
        ? { foldGeneration: view.foldGeneration, openWork: [...view.openWork] }
        : {}),
      ...(retainedBoards.length ? { retainedBoards } : {}),
      ...(retainedBlocks ? { retainedBlocks } : {}),
      ...(retry ? { retry: true } : {}),
    };
    const watch: Watch = {
      request,
      explicit,
      repairs,
      frames: new ProjectedTranscriptFrames(true),
      pins: blocks?.length ? new Map(blocks.map((block) => [block.id, block])) : null,
      rejectedLayout: false,
      received: null,
      watermark: null,
      timer: undefined,
      failed: false,
    };
    watch.timer = setTimeout(() => {
      if (this.watch === watch) this.fail(watch, "The transcript viewport did not arrive.");
    }, 25_000);
    this.watch = watch;
    this.publish(session, {
      ...view,
      seekingLatest: target.kind === "tail" && (explicit || view.ready?.target.kind !== "tail"),
      error: null,
      projection: null,
    });
    if (measureProjectedTranscript)
      markTranscript("watch-sent", { requestId: request.requestId, target: target.kind });
    this.post(stream, request, watch);
  }

  private stop(): void {
    const watch = this.watch;
    this.watch = null;
    this.registration?.abort();
    this.registration = null;
    if (!watch) return;
    clearTimeout(watch.timer);
    watch.frames.clear();
    watch.pins = null;
    watch.received = null;
    const session = watch.request.session;
    this.publish(session, {
      ...this.read(session),
      staging: null,
      current: false,
      seekingLatest: false,
    });
  }

  private post(
    stream: string,
    request: SimpleTranscriptWatch | SimpleTranscriptClear,
    watch?: Watch,
  ): void {
    const controller = new AbortController();
    this.registration = controller;
    void this.register(stream, request, controller.signal).catch((cause: unknown) => {
      if (!watch || this.watch !== watch || controller.signal.aborted) return;
      if (cause instanceof RequestError && (cause.status === 403 || cause.status === 404))
        this.invalidate(watch.request.session);
      this.fail(watch, errorMessage(cause, "Could not watch the transcript."));
    });
  }

  private publish(session: string, view: TranscriptChatView): void {
    this.chats.set(session, view);
    for (const listener of this.listeners.get(session) ?? []) listener();
  }
}

function sameRetainedLayout(
  before: ProjectedTranscriptLayout,
  next: ProjectedTranscriptLayout,
): boolean {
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

export function createSimpleTranscriptSync(origin: URL): SimpleTranscriptSync {
  return new SimpleTranscriptSync(
    (stream, watch, signal) =>
      requestEmpty(
        new URL(`/api/events/${encodeURIComponent(stream)}/transcript`, origin),
        "POST",
        watch,
        AbortSignal.any([signal, AbortSignal.timeout(10_000)]),
      ),
    measureTranscriptViewport,
  );
}

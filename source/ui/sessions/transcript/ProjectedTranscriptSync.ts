import { errorMessage } from "../../http/ErrorMessages.ts";
import { requestEmpty } from "../../http/Requests.ts";
import { newUuid } from "../../Uuid.ts";
import type { ToolDraft } from "../SessionEvents.ts";
import type { SessionMetricsValue } from "../SessionMetrics.ts";
import { nextSnapshotOrder, type SessionSnapshot } from "../SessionSnapshot.ts";
import type { TranscriptEntryRef } from "./Messages.ts";
import {
  InvalidTranscriptBlockReference,
  ProjectedTranscriptFrames,
  maxTranscriptFrameCharacters,
  type ProjectedTranscriptBatch,
  type ProjectedTranscriptLayout,
  type ProjectedTranscriptResolvedWindow,
} from "./ProjectedTranscriptFrames.ts";
import {
  followLatest,
  forgetProjectedPosition,
  readProjectedPosition,
  saveProjectedPosition,
} from "./ProjectedTranscriptPosition.ts";
import type {
  ProjectedTranscriptAnchor,
  ProjectedTranscriptBlockBody,
  ProjectedTranscriptCursor,
  ProjectedTranscriptEventName,
  ProjectedTranscriptFrame,
  ProjectedTranscriptPosition,
  ProjectedTranscriptRebuild,
  ProjectedTranscriptSupportManifest,
  ProjectedTranscriptTarget,
  ProjectedTranscriptWatch,
  ProjectedTranscriptWindow,
} from "./ProjectedTranscriptProtocol.ts";

import {
  InvalidTranscriptSupport,
  TranscriptSupportBudgetExceeded,
  TranscriptSupportUnavailable,
  emptyTranscriptSupport,
  fetchTranscriptSupport,
  readTranscriptSupport,
  requiredTranscriptSupport,
  reuseTranscriptSupport,
  type FetchTranscriptSupport,
  type TranscriptSupportRequirements,
  type VerifiedTranscriptSupport,
} from "./ProjectedTranscriptSupport.ts";
import { markTranscript, measureProjectedTranscript } from "./ProjectedTranscriptTiming.ts";

const recentChats = 4;
const maximumOpenWork = 128;
const byteBudget = 8 * 1024 * 1024;
const hiddenBudget = 4 * 1024 * 1024;
const totalBudget = byteBudget + 4 * 1024 * 1024;
const maximumQueuedFrames = 32;
const maximumQueuedCharacters = 384 * 1024;
const responseTimeout = 25_000;

interface TranscriptView {
  readonly cursor: ProjectedTranscriptCursor;
  readonly window: ProjectedTranscriptResolvedWindow | null;
  readonly snapshot: SessionSnapshot | null;
  readonly snapshotOrder: number;
  readonly drafts: readonly ToolDraft[];
  readonly metrics: SessionMetricsValue | null;
  readonly placedInputIds: readonly string[];
  readonly questionsNotice: string | null;
  readonly snapshotNotice: string;
  readonly target: ProjectedTranscriptTarget;
  readonly bytes: number;
  readonly support: VerifiedTranscriptSupport;
}

interface ChatView {
  readonly ready: TranscriptView | null;
  readonly staging: TranscriptView | null;
  readonly position: ProjectedTranscriptPosition;
  readonly openWork: ReadonlySet<string>;
  readonly foldGeneration: number;
  readonly current: boolean;
  readonly seekingLatest: boolean;
  readonly error: string | null;
  readonly projection: ProjectedTranscriptRebuild | null;
  readonly invalidation: number;
}

interface Watch {
  readonly request: ProjectedTranscriptWatch;
  readonly stream: string;
  readonly explicit: boolean;
  readonly confirming: boolean;
  pins: ReadonlyMap<string, ProjectedTranscriptBlockBody> | null;
  certified: boolean;
  repairs: number;
  pending: boolean;
  failed: boolean;
  received: TranscriptView | null;
  pendingSupport: PendingSupport | null;
  queue: DeferredFrame[];
  queuedCharacters: number;
  timer: ReturnType<typeof setTimeout> | null;
}

type LayoutEvent = "transcriptSnapshot" | "transcriptDelta" | "transcriptHeartbeat";

interface DeferredFrame {
  readonly name: LayoutEvent;
  readonly frame: ProjectedTranscriptFrame;
  readonly characters: number;
}

interface PendingSupport {
  readonly batch: ProjectedTranscriptBatch;
  readonly baseline: boolean;
  readonly manifest: ProjectedTranscriptSupportManifest;
  readonly required: TranscriptSupportRequirements;
  readonly planBytes: number;
  read: ActiveSupportRead | null;
}

interface ActiveSupportRead {
  readonly controller: AbortController;
  bytes: number;
}

const initialView: ChatView = {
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

const latest: ProjectedTranscriptTarget = { kind: "tail" };
type RegisterWatch = (stream: string, request: ProjectedTranscriptWatch | null) => Promise<void>;

// A page watches one target at a time. Only measured layout earns a resume cursor.
export class ProjectedTranscriptSync {
  private readonly frames = new ProjectedTranscriptFrames();
  private readonly invalidBaselines = new WeakSet<ProjectedTranscriptResolvedWindow>();
  private readonly chats = new Map<string, ChatView>();
  private readonly listeners = new Map<string, Set<() => void>>();
  private stream: string | null = null;
  private selected: string | null = null;
  private watch: Watch | null = null;
  private supportRead: ActiveSupportRead | null = null;
  private retainedSession: string | null = null;
  private paused = false;
  private deferredSeek: ProjectedTranscriptTarget | null = null;
  private registering = false;
  private pendingRegistration: { stream: string; watch: Watch | null } | null = null;
  private writingPosition: ReturnType<typeof setTimeout> | null = null;
  private pendingPosition: { session: string; position: ProjectedTranscriptPosition } | null = null;
  private readonly register: RegisterWatch;
  private readonly measure: () => { width: number; height: number };
  private readonly readPosition: typeof readProjectedPosition;
  private readonly writePosition: typeof saveProjectedPosition;
  private readonly makeId: () => string;
  private readonly fetchSupport: FetchTranscriptSupport | undefined;

  constructor(
    register: RegisterWatch,
    measure: () => { width: number; height: number },
    readPosition = readProjectedPosition,
    writePosition = saveProjectedPosition,
    makeId = newUuid,
    fetchSupport?: FetchTranscriptSupport,
  ) {
    this.register = register;
    this.measure = measure;
    this.readPosition = readPosition;
    this.writePosition = writePosition;
    this.makeId = makeId;
    this.fetchSupport = fetchSupport;
  }

  read(session: string): ChatView {
    return this.chats.get(session) ?? initialView;
  }

  listen(session: string, listener: () => void): () => void {
    const waiting = this.listeners.get(session) ?? new Set<() => void>();
    this.listeners.set(session, waiting);
    waiting.add(listener);
    return () => {
      waiting.delete(listener);
      if (!waiting.size) this.listeners.delete(session);
    };
  }

  select(
    session: string | null,
    stream: string | null,
    visible: string | null = null,
    paused = false,
  ): void {
    this.retainedSession = visible !== session ? visible : null;
    this.paused = paused;
    if (paused) stream = null;
    if (this.selected === session && this.stream === stream) {
      this.trim(stream ? byteBudget : hiddenBudget);
      return;
    }
    this.flushPosition();
    const priorStream = this.stream;
    if (this.selected !== session && session) markTranscript("open");
    if (this.selected !== session) this.deferredSeek = null;
    else if (this.watch?.pending && this.watch.explicit && !this.watch.failed)
      this.deferredSeek = this.watch.request.target;
    this.stopWatch();
    this.selected = session;
    this.stream = stream;
    if (session) {
      const existing = this.chats.get(session);
      this.chats.delete(session); // Most recently used, including a retained applied window.
      this.publish(session, existing ?? { ...initialView, position: this.readPosition(session) });
      if (stream) {
        const deferred = this.deferredSeek;
        this.deferredSeek = null;
        this.open(deferred ?? this.readingTarget(session), deferred !== null, deferred === null);
      }
    }
    if (priorStream && (!session || !stream)) this.sendRegistration(priorStream, null);
    this.trim(stream ? byteBudget : hiddenBudget);
  }

  forget(session: string): void {
    if (this.selected === session) this.select(null, this.stream);
    if (this.pendingPosition?.session === session) this.flushPosition();
    this.chats.delete(session);
    forgetProjectedPosition(session);
  }

  seek(session: string, target: ProjectedTranscriptTarget): void {
    if (target.kind === "tail") this.setPosition(session, followLatest);
    if (this.selected !== session) return;
    if (!this.stream) {
      this.deferredSeek = target;
      return;
    }
    if (
      this.watch?.pending &&
      this.watch.explicit &&
      !this.watch.failed &&
      sameTarget(this.watch.request.target, target)
    )
      return;
    this.open(target, true, false);
  }

  toggleFold(session: string, entry: TranscriptEntryRef, viewportOffset: number): void {
    if (this.selected !== session) return;
    const view = this.read(session);
    const openWork = new Set(view.openWork);
    if (!openWork.delete(entry.executionId)) {
      if (openWork.size === maximumOpenWork) openWork.delete(openWork.values().next().value!);
      openWork.add(entry.executionId);
    }
    const target: ProjectedTranscriptAnchor = {
      kind: "anchor",
      entry,
      utf8Offset: 0,
      before: true,
    };
    const position = { target, viewportOffset, followsLatest: false };
    this.publish(session, { ...view, position, openWork, foldGeneration: view.foldGeneration + 1 });
    this.rememberPosition(session, position);
    if (this.stream) this.open(target, true, false);
    else this.deferredSeek = target;
  }

  retry(session: string): void {
    if (this.selected !== session) return;
    const projection = this.read(session).projection;
    if (projection && !projection.retryable) return;
    this.open(
      this.watch?.request.target ?? this.readingTarget(session),
      this.watch?.explicit ?? false,
      false,
      0,
      undefined,
      projection?.retryable === true,
    );
  }

  refresh(session: string): void {
    if (!this.read(session).projection) this.retry(session);
  }

  setPosition(session: string, position: ProjectedTranscriptPosition): void {
    const view = this.read(session);
    if (samePosition(view.position, position)) return;
    this.publish(session, { ...view, position });
    this.rememberPosition(session, position);
    if (
      this.selected === session &&
      view.position.followsLatest &&
      !position.followsLatest &&
      position.target &&
      this.watch?.request.target.kind === "tail"
    )
      this.open(position.target, false, false);
  }

  private rememberPosition(session: string, position: ProjectedTranscriptPosition): void {
    if (this.pendingPosition?.session !== session) this.flushPosition();
    this.pendingPosition = { session, position };
    this.writingPosition ??= setTimeout(() => this.flushPosition(), 250);
  }

  flushPosition(): void {
    if (this.writingPosition !== null) clearTimeout(this.writingPosition);
    this.writingPosition = null;
    if (this.pendingPosition)
      this.writePosition(this.pendingPosition.session, this.pendingPosition.position);
    this.pendingPosition = null;
  }

  apply(session: string, window: ProjectedTranscriptWindow): void {
    const view = this.read(session);
    if (view.staging?.window !== window) return;
    const watch = this.watch;
    this.publish(session, {
      ...view,
      ready: view.staging,
      staging: null,
      current: watch?.received === view.staging,
      projection: null,
      seekingLatest: false,
    });
    if (watch?.request.session === session) {
      watch.pending = false;
      watch.repairs = 0;
      if (watch.received !== view.staging) this.offer(watch);
    }
    this.trim(this.stream ? byteBudget : hiddenBudget);
  }

  receive(
    name: ProjectedTranscriptEventName,
    frame: ProjectedTranscriptFrame,
    characters: number,
  ): void {
    const watch = this.watch;
    if (
      !watch ||
      watch.request.session !== frame.session ||
      watch.request.requestId !== frame.requestId
    )
      return;
    if (name === "transcriptInvalidate") {
      let retractedCurrent = false;
      for (const board of watch.request.retainedBoards ?? []) {
        if (!frame.invalidatedSessions?.includes(board.session)) continue;
        const ready = this.read(board.session).ready;
        const rows = ready?.window?.rows;
        if (
          ready?.cursor.historyRevision === board.historyRevision &&
          rows?.length === board.ordinals.length &&
          rows.every((row, index) => row.entryOrder === board.ordinals[index])
        ) {
          this.invalidate(board.session);
          retractedCurrent ||= board.session === frame.session;
        }
      }
      // Invalidation can precede a reset. Neither a stale replay nor an unfinished
      // support read may reveal the retracted board again.
      if (
        !watch.failed &&
        (retractedCurrent ||
          (watch.pendingSupport && frame.invalidatedSessions?.includes(frame.session)))
      )
        this.repair(watch, "The transcript changed. Reload the requested position.");
      return;
    }
    if (name === "transcriptReset" && frame.reason === "historyChanged")
      this.invalidate(frame.session);
    if (watch.failed) return;
    if (name === "transcriptProjection") {
      if (frame.support !== undefined) {
        this.fail(watch, new InvalidTranscriptSupport().message);
        return;
      }
      const projection = frame.projection;
      if (!projection) return;
      this.stopTimer(watch);
      this.clearIncoming(watch);
      watch.pending = true;
      const view = this.read(frame.session);
      this.publish(frame.session, {
        ...view,
        staging: null,
        current: false,
        projection,
        error: projection.error === null ? null : rebuildError(projection.error),
      });
      return;
    }
    if (name === "transcriptReset") {
      if (frame.reason === "targetUnavailable") {
        if (!watch.explicit && watch.request.target.kind !== "tail") {
          this.setPosition(frame.session, followLatest);
          this.open(latest, false, false, 1);
        } else this.fail(watch, "The requested transcript position no longer exists.");
      } else this.repair(watch, "The transcript changed. Reload the requested position.");
      return;
    }
    if (watch.pendingSupport) {
      try {
        if (
          characters > maxTranscriptFrameCharacters ||
          watch.queue.length === maximumQueuedFrames ||
          watch.queuedCharacters + characters > maximumQueuedCharacters
        )
          throw new Error("Transcript updates arrived too quickly while loading metadata.");
        this.admit(characters * 6);
        watch.queue.push({ name, frame, characters });
        watch.queuedCharacters += characters;
      } catch (cause) {
        this.reject(watch, cause);
      }
      return;
    }
    this.receiveLayout(watch, name, frame, characters);
  }

  private receiveLayout(
    watch: Watch,
    name: LayoutEvent,
    frame: ProjectedTranscriptFrame,
    characters: number,
  ): void {
    const prior = watch.received;
    if (name === "transcriptHeartbeat") {
      if (frame.support !== undefined) {
        this.fail(watch, new InvalidTranscriptSupport().message);
        return;
      }
      if (this.read(frame.session).projection) return;
      if (!prior || !sameEpoch(frame, prior.cursor) || frame.sequence !== prior.cursor.sequence)
        this.repair(watch, "The transcript stream missed an update.");
      else if (watch.confirming && !watch.certified) {
        watch.certified = true;
        this.stopTimer(watch);
        this.offer(watch);
      } else if (this.read(frame.session).ready === prior) {
        watch.pending = false;
        watch.repairs = 0;
        this.stopTimer(watch);
        this.publish(frame.session, { ...this.read(frame.session), current: true });
      }
      return;
    }
    if (
      prior &&
      sameEpoch(frame, prior.cursor) &&
      (frame.sequence === prior.cursor.sequence ||
        (name === "transcriptDelta" && frame.sequence < prior.cursor.sequence))
    )
      return; // Retransmitted batch; it cannot advance layout or replace input facts.
    if (
      name === "transcriptDelta" &&
      (!prior || !sameEpoch(frame, prior.cursor) || frame.sequence !== prior.cursor.sequence + 1)
    ) {
      this.repair(watch, "The transcript stream missed an update.");
      return;
    }
    if (
      name === "transcriptSnapshot" &&
      prior &&
      sameEpoch(frame, prior.cursor) &&
      frame.sequence < prior.cursor.sequence
    ) {
      this.repair(watch, "A stale transcript viewport was returned.");
      return;
    }
    try {
      const baseline = name === "transcriptSnapshot";
      this.admit(characters * 6);
      const batch = this.frames.read(
        frame,
        characters,
        baseline,
        prior?.window ?? null,
        watch.pins,
      );
      if (batch) this.resolve(watch, batch, baseline);
    } catch (cause) {
      this.reject(watch, cause);
    }
  }

  private resolve(watch: Watch, batch: ProjectedTranscriptBatch, baseline: boolean): void {
    this.validateBatch(watch, batch, baseline);
    if (!batch.window) {
      this.accept(watch, batch, baseline, emptyTranscriptSupport);
      return;
    }
    const manifest = batch.frame.support;
    const required = requiredTranscriptSupport(batch.window);
    const support = reuseTranscriptSupport(
      manifest,
      required,
      watch.received?.support,
      this.read(batch.frame.session).ready?.support,
    );
    if (support) {
      this.accept(watch, batch, baseline, support);
      return;
    }
    if (!manifest || !this.fetchSupport) throw new TranscriptSupportUnavailable();
    const planBytes = 1024 + required.size * 256;
    this.admit(batch.bytes + planBytes);
    watch.pendingSupport = { batch, baseline, manifest, required, planBytes, read: null };
    this.startTimer(watch);
    this.startSupportRead();
  }

  private startSupportRead(): void {
    const watch = this.watch;
    const pending = watch?.pendingSupport;
    if (this.supportRead || !watch || !pending || !this.fetchSupport) return;
    const read = { controller: new AbortController(), bytes: pending.planBytes };
    this.supportRead = pending.read = read;
    void this.loadSupport(
      read,
      this.fetchSupport,
      watch.stream,
      watch.request.requestId,
      pending.manifest,
      pending.required,
      pending.planBytes,
    );
  }

  private async loadSupport(
    read: ActiveSupportRead,
    fetchSupport: FetchTranscriptSupport,
    stream: string,
    requestId: string,
    manifest: ProjectedTranscriptSupportManifest,
    required: TranscriptSupportRequirements,
    planBytes: number,
  ): Promise<void> {
    let support: VerifiedTranscriptSupport | null = null;
    let failure: unknown;
    try {
      const signal = read.controller.signal;
      const response = await fetchSupport(stream, requestId, manifest.id, signal).catch(() => {
        throw new TranscriptSupportUnavailable();
      });
      support = await readTranscriptSupport(response, manifest, required, signal, (bytes) => {
        read.bytes = bytes + planBytes;
        this.admit();
      });
    } catch (cause) {
      failure = cause;
    } finally {
      this.supportRead = null;
    }
    const watch = this.watch;
    const pending = watch?.pendingSupport;
    if (watch && pending?.read === read && !read.controller.signal.aborted) {
      watch.pendingSupport = null;
      try {
        if (!support) throw failure;
        this.accept(watch, pending.batch, pending.baseline, support);
        this.drain(watch);
      } catch (cause) {
        this.reject(watch, cause);
      }
    }
    this.startSupportRead();
  }

  private drain(watch: Watch): void {
    while (this.watch === watch && !watch.failed && !watch.pendingSupport) {
      const next = watch.queue.shift();
      if (!next) return;
      watch.queuedCharacters -= next.characters;
      this.receiveLayout(watch, next.name, next.frame, next.characters);
    }
  }

  private validateBatch(
    watch: Watch,
    { frame, window }: ProjectedTranscriptBatch,
    baseline: boolean,
  ): ProjectedTranscriptTarget {
    const target = frame.target ?? watch.received?.target ?? watch.request.target;
    if ((baseline && !window) || (window && !coversTarget(watch.request.target, target, window)))
      throw new Error("The requested transcript position was not reached.");
    const retained = this.read(frame.session).ready;
    if (
      retained &&
      ((sameEpoch(frame, retained.cursor) && retained.cursor.sequence > frame.sequence) ||
        (window &&
          retained.window &&
          frame.historyRevision === retained.cursor.historyRevision &&
          window.state.positionVersion < retained.window.state.positionVersion))
    )
      throw new Error("A stale transcript viewport was returned.");
    if (
      frame.snapshot &&
      (frame.snapshot.sessionId !== frame.session ||
        frame.snapshot.historyRevision !== frame.historyRevision)
    )
      throw new Error("The chat state does not match the transcript.");
    return target;
  }

  private accept(
    watch: Watch,
    batch: ProjectedTranscriptBatch,
    baseline: boolean,
    support: VerifiedTranscriptSupport,
  ): void {
    const { frame, window, bytes } = batch;
    const prior = watch.received;
    const target = this.validateBatch(watch, batch, baseline);
    const boardBytes = bytes + support.stringBytes + support.nativeBytes;
    if (window && boardBytes > byteBudget) {
      if (support.values.size) throw new TranscriptSupportBudgetExceeded();
      throw new Error("The transcript viewport exceeds the layout memory limit.");
    }
    this.admit(window ? boardBytes : bytes, support.urlScratch);
    const cursor = {
      epoch: frame.epoch,
      historyRevision: frame.historyRevision,
      sequence: frame.sequence,
    };
    watch.received = {
      cursor,
      window: window
        ? { ...window, openWork: new Set(watch.request.openWork), supportValues: support.values }
        : (prior?.window ?? null),
      snapshot: frame.snapshot ?? (baseline ? null : prior?.snapshot) ?? null,
      snapshotOrder: frame.snapshot ? nextSnapshotOrder() : (prior?.snapshotOrder ?? 0),
      drafts: frame.drafts ?? (baseline ? [] : prior?.drafts) ?? [],
      metrics: frame.metrics ?? (baseline ? null : prior?.metrics) ?? null,
      placedInputIds: frame.placedInputIds ?? (baseline ? [] : prior?.placedInputIds) ?? [],
      questionsNotice:
        frame.questionsVersion === undefined
          ? (prior?.questionsNotice ?? null)
          : `${frame.epoch}:${frame.questionsVersion}`,
      snapshotNotice: `${frame.epoch}:${frame.snapshotVersion ?? frame.sequence}`,
      target,
      bytes: window ? boardBytes : (prior?.bytes ?? 0),
      support: window ? support : (prior?.support ?? emptyTranscriptSupport),
    };
    if (baseline) watch.pins = null;
    if (
      baseline &&
      watch.explicit &&
      watch.pending &&
      target.kind === "tail" &&
      !watch.confirming
    ) {
      // A successful snapshot can have spent an arbitrary time in transit. Certify it against
      // current durable source via ordered replay + heartbeat before letting a Jump reveal it.
      this.open(target, true, false, watch.repairs, watch.received);
      return;
    }
    if (watch.confirming && !watch.certified) return;
    this.stopTimer(watch);
    this.offer(watch);
  }

  private offer(watch: Watch): void {
    const next = watch.received;
    const session = watch.request.session;
    const view = this.read(session);
    if (!next || (view.staging && (!watch.pending || !watch.explicit))) return;
    if (next.window !== view.ready?.window && next.window) {
      this.publish(session, { ...view, staging: next, projection: null, error: null });
      return;
    }
    watch.pending = false;
    watch.repairs = 0;
    this.publish(session, {
      ...view,
      ready: next,
      staging: null,
      projection: null,
      error: null,
      current: true,
      seekingLatest: false,
    });
  }

  private reject(watch: Watch, cause: unknown): void {
    if (this.watch !== watch || watch.failed) return;
    if (cause instanceof InvalidTranscriptBlockReference) {
      const window = this.read(watch.request.session).ready?.window;
      if (window) this.invalidBaselines.add(window);
    }
    const reason = errorMessage(cause, "Invalid transcript update.");
    if (cause instanceof TranscriptSupportBudgetExceeded) {
      this.fail(watch, reason, { error: "supportBudgetExceeded", retryable: false });
    } else if (cause instanceof InvalidTranscriptSupport) this.fail(watch, reason);
    else this.repair(watch, reason);
  }

  private repair(watch: Watch, reason: string): void {
    if (watch.repairs >= 1) {
      this.fail(watch, reason);
      return;
    }
    const explicit = watch.explicit && watch.pending;
    const recoverTarget = explicit
      ? watch.request.target
      : this.readingTarget(watch.request.session);
    this.open(recoverTarget, explicit, false, watch.repairs + 1);
  }

  private fail(
    watch: Watch,
    reason: string,
    projection: ProjectedTranscriptRebuild | null = null,
  ): void {
    this.stopTimer(watch);
    watch.failed = true;
    watch.pins = null;
    watch.received = null;
    this.clearIncoming(watch);
    const session = watch.request.session;
    this.publish(session, {
      ...this.read(session),
      staging: null,
      current: false,
      projection,
      seekingLatest: false,
      error: reason,
    });
  }

  private invalidate(session: string): void {
    const view = this.read(session);
    this.publish(session, {
      ...view,
      ready: null,
      staging: null,
      current: false,
      invalidation: view.invalidation + 1,
    });
  }

  private readingTarget(session: string): ProjectedTranscriptTarget {
    const position = this.read(session).position;
    return position.followsLatest ? latest : (position.target ?? latest);
  }

  private open(
    target: ProjectedTranscriptTarget,
    explicit: boolean,
    resume: boolean,
    repairs = 0,
    checkTail?: TranscriptView,
    retryExact = false,
  ): void {
    const session = this.selected;
    const stream = this.stream;
    if (!session || !stream) return;
    this.stopWatch();
    const view = this.read(session);
    const retained =
      view.ready?.window && !this.invalidBaselines.has(view.ready.window) ? view.ready : null;
    const previous =
      checkTail ??
      (resume &&
      !view.openWork.size &&
      target.kind === "tail" &&
      retained?.target.kind === "tail" &&
      !retained.window?.openWork?.size
        ? retained
        : null);
    const canReference = repairs === 0 && (!previous || view.openWork.size > 0);
    const known = canReference ? (previous ?? retained)?.window?.blocks : undefined;
    const size = this.measure();
    const retainedBoards = [session, this.retainedSession].flatMap((id) => {
      if (!id) return [];
      const ready = this.read(id).ready;
      return ready?.window
        ? [
            {
              session: id,
              historyRevision: ready.cursor.historyRevision,
              ordinals: ready.window.rows.map((row) => row.entryOrder),
            },
          ]
        : [];
    });
    const request: ProjectedTranscriptWatch = {
      version: 3,
      session,
      requestId: this.makeId(),
      target,
      viewportWidth: Math.max(1, Math.round(size.width)),
      ...(view.foldGeneration
        ? { foldGeneration: view.foldGeneration, openWork: [...view.openWork] }
        : {}),
      viewportHeight: Math.max(1, Math.round(size.height)),
      ...(previous ? { resume: previous.cursor } : {}),
      ...(known?.length
        ? { knownBlocks: known.map(({ id, contentStamp }) => ({ id, contentStamp })) }
        : {}),
      ...(retainedBoards.length ? { retainedBoards } : {}),
      ...(retryExact ? { retryExact: true } : {}),
      ...(measureProjectedTranscript ? { timing: true } : {}),
    };
    const watch: Watch = {
      request,
      stream,
      explicit,
      confirming: checkTail !== undefined,
      pins: known ? new Map(known.map((block) => [block.id, block])) : null,
      certified: false,
      repairs,
      received: previous,
      pendingSupport: null,
      queue: [],
      queuedCharacters: 0,
      timer: null,
      pending: true,
      failed: false,
    };
    this.watch = watch;
    this.startTimer(watch);
    this.publish(session, {
      ...view,
      staging: null,
      current: false,
      seekingLatest: explicit && target.kind === "tail",
      projection: null,
      error: null,
    });
    this.sendRegistration(stream, watch);
  }

  private sendRegistration(stream: string, watch: Watch | null): void {
    this.pendingRegistration = { stream, watch };
    if (!this.registering) void this.registerPending();
  }

  private async registerPending(): Promise<void> {
    this.registering = true;
    try {
      while (this.pendingRegistration) {
        const { stream, watch } = this.pendingRegistration;
        this.pendingRegistration = null;
        try {
          await this.register(stream, watch?.request ?? null);
        } catch (cause) {
          if (watch && this.watch === watch)
            this.fail(watch, errorMessage(cause, "Could not watch the transcript."));
        }
      }
    } finally {
      this.registering = false;
    }
  }

  private stopWatch(): void {
    const watch = this.watch;
    if (!watch) return;
    this.clearIncoming(watch);
    this.stopTimer(watch);
    watch.pins = null;
    this.watch = null;
    const session = watch.request.session;
    this.publish(session, {
      ...this.read(session),
      staging: null,
      current: false,
      seekingLatest: false,
    });
  }

  private clearIncoming(watch: Watch): void {
    this.frames.clear();
    watch.pendingSupport?.read?.controller.abort();
    watch.pendingSupport = null;
    watch.queue = [];
    watch.queuedCharacters = 0;
  }

  private startTimer(watch: Watch): void {
    watch.timer ??= setTimeout(() => {
      if (this.watch === watch)
        this.fail(
          watch,
          watch.pendingSupport
            ? "Transcript metadata did not arrive."
            : "The transcript viewport did not arrive.",
        );
    }, responseTimeout);
  }

  private stopTimer(watch: Watch): void {
    if (watch.timer !== null) clearTimeout(watch.timer);
    watch.timer = null;
  }

  private admit(extra = 0, urlScratch = 0): void {
    const watch = this.watch;
    const selected = watch ? this.read(watch.request.session) : initialView;
    const additional = new Set([selected.staging, watch?.received]);
    additional.delete(selected.ready);
    let bytes =
      extra +
      this.frames.retainedBytes +
      (watch?.queuedCharacters ?? 0) * 6 +
      (watch?.pendingSupport?.batch.bytes ?? 0) +
      (this.supportRead?.bytes ?? 0) +
      (watch?.pendingSupport && !watch.pendingSupport.read ? watch.pendingSupport.planBytes : 0);
    for (const candidate of additional) {
      if (!candidate || candidate.window === selected.ready?.window) continue;
      bytes += candidate.bytes;
      urlScratch = Math.max(urlScratch, candidate.support.urlScratch);
    }
    for (const session of [this.selected, this.retainedSession]) {
      if (session)
        urlScratch = Math.max(urlScratch, this.read(session).ready?.support.urlScratch ?? 0);
    }
    // Only one URL validation at a time. Its transient percent-encoded serialization
    // may reach three bytes per UTF-8 input byte, separate from stored strings and attrs.
    const budget = totalBudget - bytes - urlScratch;
    if (this.trim(Math.min(byteBudget, budget)) > budget)
      throw new Error("The transcript update exceeds the client memory limit.");
  }

  private trim(budget: number): number {
    let used = 0;
    let count = 0;
    const newestFirst = [...this.chats].reverse();
    for (const [session, view] of newestFirst) {
      if (!this.isDisplayed(session)) continue;
      used += view.ready?.bytes ?? 0;
      count++;
    }
    for (const [session, view] of newestFirst) {
      if (this.isDisplayed(session)) continue;
      const bytes = view.ready?.bytes ?? 0;
      if (count < recentChats && used + bytes <= budget) {
        used += bytes;
        count++;
      } else if (session === this.selected || session === this.retainedSession) {
        this.publish(session, { ...view, ready: null, current: false });
      } else this.chats.delete(session);
    }
    return used;
  }

  private isDisplayed(session: string): boolean {
    return !this.paused && (session === this.selected || session === this.retainedSession);
  }

  private publish(session: string, view: ChatView): void {
    this.chats.set(session, view);
    for (const listener of this.listeners.get(session) ?? []) listener();
  }
}

function rebuildError(reason: string): string {
  switch (reason) {
    case "budgetExceeded":
      return "This transcript exceeds the rebuild memory limit. Retrying may hit the same limit.";
    case "supportBudgetExceeded":
      return "Transcript metadata exceeds the viewport memory limit.";
    case "supportUnavailable":
      return "Transcript metadata is unavailable.";
    case "workerUnavailable":
    case "disposed":
      return "Exact transcript rebuilding is unavailable on this host.";
    case "cacheUnavailable":
      return "The rebuilt transcript could not be saved. Check available disk space or retry.";
    default:
      return "The requested transcript could not be rebuilt.";
  }
}

function sameEpoch(left: ProjectedTranscriptCursor, right: ProjectedTranscriptCursor): boolean {
  return left.epoch === right.epoch && left.historyRevision === right.historyRevision;
}

function samePosition(
  left: ProjectedTranscriptPosition,
  right: ProjectedTranscriptPosition,
): boolean {
  if (left.followsLatest !== right.followsLatest || left.viewportOffset !== right.viewportOffset)
    return false;
  if (!left.target || !right.target) return left.target === right.target;
  return (
    left.target.utf8Offset === right.target.utf8Offset &&
    left.target.before === right.target.before &&
    left.target.entry.entryId === right.target.entry.entryId &&
    left.target.entry.historyRevision === right.target.entry.historyRevision
  );
}

function coversTarget(
  request: ProjectedTranscriptTarget,
  target: ProjectedTranscriptTarget,
  window: ProjectedTranscriptLayout,
): boolean {
  if (!sameTarget(request, target)) return false;
  if (request.kind === "tail") return !window.hasAfter;
  const resolved = window.anchor;
  if (!resolved) return request.kind === "fraction" && window.state.entryCount === 0;
  const row = window.rows.find(({ entry }) => entry.entry.entryId === resolved.entry.entryId);
  return Boolean(
    row &&
    window.blocks.some(
      (block) =>
        block.entryOrder === row.entryOrder &&
        (block.kind !== "markdown" ||
          (block.markdown &&
            block.markdown.source.start <= resolved.utf8Offset &&
            resolved.utf8Offset <= block.markdown.source.end)),
    ),
  );
}

function sameTarget(left: ProjectedTranscriptTarget, right: ProjectedTranscriptTarget): boolean {
  if (left.kind === "tail") return right.kind === "tail";
  if (left.kind === "fraction")
    return right.kind === "fraction" && left.fraction === right.fraction;
  if (left.kind === "anchor")
    return (
      right.kind === "anchor" &&
      left.utf8Offset === right.utf8Offset &&
      Boolean(left.before) === Boolean(right.before) &&
      left.entry.entryId === right.entry.entryId &&
      left.entry.executionId === right.entry.executionId &&
      left.entry.historyRevision === right.entry.historyRevision
    );
  return (
    (right.kind === "before" || right.kind === "after") &&
    left.kind === right.kind &&
    left.cursor === right.cursor
  );
}

export function createProjectedTranscriptSync(origin: URL): ProjectedTranscriptSync {
  return new ProjectedTranscriptSync(
    (stream, watch) => {
      if (measureProjectedTranscript && watch)
        markTranscript("watch-sent", { requestId: watch.requestId, target: watch.target.kind });
      return requestEmpty(
        new URL(`/api/events/${encodeURIComponent(stream)}/transcript`, origin),
        "POST",
        watch,
        AbortSignal.timeout(10_000),
      );
    },
    () => {
      // An open or seek keeps the old scrollport visible at the width and height
      // the next transcript will occupy. The area also exists before its first window.
      const area = document.querySelector(".projected-chat-stack .projected-transcript-area");
      const viewport = area?.querySelector(".projected-scrollport");
      return {
        width: viewport?.clientWidth || area?.clientWidth || document.documentElement.clientWidth,
        height:
          viewport?.clientHeight || area?.clientHeight || document.documentElement.clientHeight,
      };
    },
    undefined,
    undefined,
    undefined,
    fetchTranscriptSupport(origin),
  );
}

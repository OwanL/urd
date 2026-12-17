import { CompactionCommands } from "./CompactionCommands.ts";
import {
  PendingInputRemovalCommands,
  pendingInputRemovalKey,
} from "./PendingInputRemovalCommands.ts";
export { pendingInputRemovalKey } from "./PendingInputRemovalCommands.ts";
import { SubmissionCommands } from "./SubmissionCommands.ts";
import { PromptQueueCommands, type PromptQueueClient } from "./PromptQueueCommands.ts";
import { RequestError } from "../http/RequestError.ts";
import { errorMessage, requestErrorDescription } from "../http/ErrorMessages.ts";
import type {
  ChatCompactionState,
  ChatResumeState,
  ChatStopState,
  PendingInputRemovalState,
  StartInterruptState,
} from "../chat/ChatCommands.ts";
import type { MessageEditingAccess } from "../chat/message-editing/MessageEditingAccess.ts";
import type { ChatState, PromptDraft } from "../chat/ChatState.ts";
export type { PendingInputRemovalState } from "../chat/ChatCommands.ts";
import type {
  SubagentProviderConnectionIds,
  SubagentProviders,
} from "../providers/subagents/SubagentProviderSelection.ts";
import type { ContinuationReceipt } from "../sessions/inputs/Continuation.ts";
import type {
  QueueStartJournal,
  QueueResumeReceipt,
  StartInterruptReceipt,
  StartOperation,
} from "../sessions/inputs/StartOperation.ts";
import type { StopReceipt } from "../sessions/inputs/Stop.ts";
import { newUuid } from "../Uuid.ts";
import {
  applyContinuationReceipt,
  executionSettled,
  idleChatSelection,
  isRecord,
} from "../chat/ChatState.ts";
import type { LlmSelection } from "../providers/LlmSelection.ts";

import type { WorkspaceState } from "./WorkspaceState.ts";
import type { CloseTally, SessionClient } from "../sessions/SessionClient.ts";
import { nextSnapshotOrder } from "../sessions/SessionSnapshot.ts";
import type { SessionSnapshot } from "../sessions/SessionSnapshot.ts";
import type { UserMessageReceipt } from "../sessions/inputs/UserMessageSubmission.ts";

export type WorkspaceStopState = ChatStopState & {
  readonly observeAfter: number;
  readonly priorInterruptId?: string;
};
type Observation = () => Promise<void> | void;
type ObservationKey = string | WorkspaceStopState | ChatResumeState;
type QueueRelease = Extract<QueueStartJournal, { kind: "queueResume" }>;

export interface WorkspaceCommandState extends CommandTables {
  readonly closing: ReadonlySet<string>;
  readonly unconfirmedCloses: ReadonlySet<string>;
  readonly closeError: { readonly sessionId: string; readonly message: string } | null;
  readonly savingSubagentProviders: ReadonlySet<string>;
  readonly subagentProviderError: { readonly sessionId: string; readonly message: string } | null;
}

interface CommandTables {
  readonly compactions: Readonly<Record<string, ChatCompactionState>>;
  readonly stopping: Readonly<Record<string, WorkspaceStopState>>;
  readonly resuming: Readonly<Record<string, ChatResumeState>>;
  readonly checking: Readonly<Record<string, boolean>>;
  readonly checkingContinuations: Readonly<Record<string, boolean>>;
  readonly pendingInputRemovals: Readonly<Record<string, PendingInputRemovalState>>;
  readonly queueHolds: Readonly<Record<string, { interruptId: string; observeAfter: number }>>;
  readonly startInterrupts: Readonly<Record<string, StartInterruptState>>;
}

export interface WorkspaceCommandAccess extends MessageEditingAccess {
  read(): WorkspaceState;
  save(state: WorkspaceState): boolean;
  updateChat(
    id: string,
    update: (previous: ChatState) => ChatState,
    lastSelection?: LlmSelection,
  ): boolean;
}

export const emptyWorkspaceCommandState: WorkspaceCommandState = {
  closing: new Set(),
  unconfirmedCloses: new Set(),
  closeError: null,
  savingSubagentProviders: new Set(),
  subagentProviderError: null,
  compactions: {},
  stopping: {},
  resuming: {},
  checking: {},
  checkingContinuations: {},
  pendingInputRemovals: {},
  queueHolds: {},
  startInterrupts: {},
};

type WorkspaceCommandClient = Pick<
  SessionClient,
  | "closeSession"
  | "submitMessage"
  | "getMessageReceipt"
  | "getSnapshot"
  | "setSubagentProviders"
  | "continueSession"
  | "getContinuationReceipt"
  | "startCompaction"
  | "cancelCompaction"
  | "getCompactionOperation"
  | "removePendingInput"
  | "stopExecution"
  | "interruptStart"
  | "resumePromptQueue"
  | "getPromptQueueResumeReceipt"
> &
  PromptQueueClient;

// Coordinates durable workspace commands without retrying uncertain dispatches.
export class WorkspaceCommands {
  private readonly submissions: SubmissionCommands;
  private readonly promptQueue: PromptQueueCommands;
  private readonly compactions: CompactionCommands;
  private readonly removals: PendingInputRemovalCommands;
  private readonly client: WorkspaceCommandClient;
  private readonly access: WorkspaceCommandAccess;
  private readonly changed: (state: WorkspaceCommandState) => void;
  private readonly refreshSnapshot: () => void;
  private readonly preferenceSaveBlocks: (command: "execute") => boolean;
  private state = emptyWorkspaceCommandState;
  private readonly receiptReads = new Map<string, AbortController | null>();
  private readonly continuationChecks = new Map<
    string,
    { operationId: string; controller: AbortController | null }
  >();
  private readonly stoppingRequests = new Set<string>();
  private readonly stopAdmissions = new Map<
    WorkspaceStopState,
    { request: Promise<StopReceipt | null>; observed?: SessionSnapshot }
  >();
  private readonly observations = new Map<ObservationKey, Observation | null>();
  private readonly queueStartFences = new Map<string, number>();

  constructor(
    client: WorkspaceCommandClient,
    access: WorkspaceCommandAccess,
    changed: (state: WorkspaceCommandState) => void,
    refreshSnapshot: () => void,
    preferenceSaveBlocks: (command: "execute") => boolean = () => false,
  ) {
    this.client = client;
    this.access = access;
    this.changed = changed;
    this.refreshSnapshot = refreshSnapshot;
    this.preferenceSaveBlocks = preferenceSaveBlocks;
    this.removals = new PendingInputRemovalCommands(client, {
      get: (key) => this.state.pendingInputRemovals[key],
      set: (key, state) => this.setEntry("pendingInputRemovals", key, state),
      knownExecutionId: (id) => this.access.read().chats[id]?.knownExecutionId ?? null,
      observeSnapshot: (snapshot, knownWhenRead) => this.observeSnapshot(snapshot, knownWhenRead),
      refreshSnapshot,
    });
    this.compactions = new CompactionCommands(client, {
      get: (id) => this.state.compactions[id],
      set: (id, state) => this.setEntry("compactions", id, state),
      refreshSnapshot,
    });
    this.promptQueue = new PromptQueueCommands(client, access, refreshSnapshot, (id, operationId) =>
      this.clearQueueStart(id, operationId),
    );
    this.submissions = new SubmissionCommands(client, access, {
      executionSettingsSaving: (id) => this.executionSettingsSaving(id),
      isCompacting: (id) => this.isCompacting(id),
      isStopping: (id) => this.state.stopping[id]?.pending === true,
      hasPendingInputRemoval: (id) => this.hasPendingInputRemoval(id),
      isChecking: (id) => this.receiptReads.has(id),
      isCheckingContinuation: (id, operationId) =>
        this.continuationChecks.get(id)?.operationId === operationId,
      beginReceiptRead: (id, controller) => {
        this.receiptReads.set(id, controller);
        this.setEntry("checking", id, true);
      },
      endReceiptRead: (id) => {
        this.receiptReads.delete(id);
        this.setEntry("checking", id, null);
      },
      beginContinuationReceiptRead: (id, operationId, controller) => {
        this.continuationChecks.set(id, { operationId, controller });
        this.setEntry("checkingContinuations", id, true);
      },
      acceptContinuation: (id, operationId, receipt) =>
        this.acceptContinuation(id, operationId, receipt),
      endContinuationReceiptRead: (id, operationId) => this.finishContinuation(id, operationId),
      refreshSnapshot,
    });
  }

  get status(): WorkspaceCommandState {
    return this.state;
  }

  pendingInputRemoval(
    sessionId: string,
    executionId: string,
    submissionId: string,
  ): PendingInputRemovalState | undefined {
    return this.state.pendingInputRemovals[
      pendingInputRemovalKey(sessionId, executionId, submissionId)
    ];
  }

  hasPendingInputRemoval(sessionId: string): boolean {
    return Object.values(this.state.pendingInputRemovals).some(
      (removal) => removal.sessionId === sessionId,
    );
  }

  async saveSubagentProviders(
    id: string,
    connectionIds: SubagentProviderConnectionIds,
  ): Promise<SubagentProviders | null> {
    if (this.state.closing.has(id) || this.state.savingSubagentProviders.has(id)) return null;
    this.publish({
      savingSubagentProviders: new Set([...this.state.savingSubagentProviders, id]),
      subagentProviderError:
        this.state.subagentProviderError?.sessionId === id
          ? null
          : this.state.subagentProviderError,
    });
    try {
      return await this.client.setSubagentProviders(id, connectionIds);
    } catch (cause) {
      this.publish({
        subagentProviderError: {
          sessionId: id,
          message: `Subagent provider change could not be confirmed. ${
            cause instanceof RequestError ? requestErrorDescription(cause) : errorMessage(cause)
          }`,
        },
      });
      return null;
    } finally {
      const next = new Set(this.state.savingSubagentProviders);
      next.delete(id);
      this.publish({ savingSubagentProviders: next });
    }
  }

  private executionSettingsSaving(id: string): boolean {
    return this.state.savingSubagentProviders.has(id) || this.preferenceSaveBlocks("execute");
  }

  canClose(id: string, status: string | undefined): boolean {
    const workspace = this.access.read();
    const chat = workspace.chats[id];
    const compaction = this.state.compactions[id];
    const drainedFault = status === "faulted-can-close";
    return Boolean(
      (status === "idle" || status === "failed" || drainedFault) &&
      workspace.tabs.includes(id) &&
      chat &&
      this.access.canPersist() &&
      !chat.pending &&
      !chat.pendingPrompt &&
      !chat.pendingContinuation &&
      !chat.messageEdit &&
      !chat.queueStart &&
      !this.state.queueHolds[id] &&
      (drainedFault || (!chat.knownExecutionId && !this.state.stopping[id])) &&
      !this.state.closing.has(id) &&
      !this.state.savingSubagentProviders.has(id) &&
      (!compaction || compaction.phase === "settled") &&
      !this.hasPendingInputRemoval(id),
    );
  }

  async close(
    id: string,
    status: string | undefined,
    forget: (id: string) => void,
  ): Promise<CloseTally | void> {
    if (!this.canClose(id, status)) return;
    this.publish({ closing: new Set([...this.state.closing, id]), closeError: null });
    let tally: CloseTally | void;
    try {
      tally = await this.client.closeSession(id);
    } catch (cause) {
      if (cause instanceof RequestError && cause.status === 409) {
        this.finishClose(id, "Chat is still busy or Urd can’t confirm its work has stopped.");
        this.refreshSnapshot();
      } else {
        // Even a 404 can mean the server lacks the close route. Check the session
        // itself before discarding its draft; never resend a destructive request.
        await this.checkClose(id, forget);
      }
      return;
    }
    forget(id);
    this.finishClose(id);
    return tally;
  }

  async retryCloseChecks(forget: (id: string) => void): Promise<void> {
    const ids = this.state.unconfirmedCloses;
    if (!ids.size) return;
    this.publish({ unconfirmedCloses: new Set() });
    await Promise.all([...ids].map((id) => this.checkClose(id, forget)));
  }

  private finishClose(id: string, message?: string): void {
    const closing = new Set(this.state.closing);
    closing.delete(id);
    this.publish({
      closing,
      ...(message && this.access.read().chats[id]
        ? { closeError: { sessionId: id, message } }
        : {}),
    });
  }

  private async checkClose(id: string, forget: (id: string) => void): Promise<void> {
    const observed = await this.checkAfterClose(id);
    if (!this.access.read().chats[id]) this.finishClose(id);
    else if (observed === "missing") {
      forget(id);
      this.finishClose(id);
    } else if (observed === "open")
      this.finishClose(id, "Closure could not be confirmed. The chat was still open when checked.");
    else this.publish({ unconfirmedCloses: new Set([...this.state.unconfirmedCloses, id]) });
  }

  private async checkAfterClose(id: string): Promise<"open" | "missing" | "unknown"> {
    try {
      const snapshot = await this.client.getSnapshot(id, AbortSignal.timeout(5_000));
      return snapshot.sessionId === id ? "open" : "unknown";
    } catch (cause) {
      return cause instanceof RequestError && cause.status === 404 ? "missing" : "unknown";
    }
  }

  enqueuePrompt(
    id: string,
    snapshot: SessionSnapshot,
    selection: LlmSelection,
    onJournaled?: (submissionId: string) => void,
    draft?: PromptDraft,
  ) {
    if (this.state.closing.has(id) || this.executionSettingsSaving(id))
      return Promise.resolve(null);
    const chat = this.access.read().chats[id];
    const startsWork =
      !snapshot.unsettledExecutionId &&
      !snapshot.promptQueueInterruptId &&
      !this.state.queueHolds[id] &&
      !chat?.knownExecutionId &&
      !chat?.pending &&
      !chat?.pendingContinuation;
    return this.promptQueue.enqueue(
      id,
      snapshot,
      selection,
      (operationId) => {
        if (this.access.read().chats[id]?.queueStart?.operationId === operationId)
          this.queueStartFences.set(id, nextSnapshotOrder());
        onJournaled?.(operationId);
      },
      draft,
      startsWork,
    );
  }

  checkPromptQueueReceipt(id: string) {
    return this.promptQueue.reconcile(id, "check");
  }

  retryEnqueuePrompt(id: string) {
    if (this.state.closing.has(id) || this.executionSettingsSaving(id))
      return Promise.resolve(null);
    return this.promptQueue.reconcile(id, "retry");
  }

  async continueSession(
    id: string,
    snapshot: SessionSnapshot,
    canContinue: boolean,
    defaultSelection: LlmSelection | null = null,
  ): Promise<void> {
    if (this.state.closing.has(id) || !canContinue || this.state.resuming[id]) return;
    const stopping = this.state.stopping[id];
    const executionId = snapshot.unsettledExecutionId;
    const interrupting =
      stopping?.pending && stopping.action === "interrupt" && stopping.executionId === executionId;
    const checkpoint = interrupting ? stopping.interruptId : snapshot.interruptId;
    if (!executionId || (!interrupting && !checkpoint)) {
      await this.submissions.continueSession(id, snapshot, canContinue, defaultSelection);
      return;
    }

    const operationId = newUuid();
    const state: ChatResumeState = {
      executionId,
      operationId,
      phase: interrupting && !checkpoint ? "waiting-for-interrupt" : "admitting",
    };
    this.setEntry("resuming", id, state);
    const pendingStop = interrupting ? this.stopAdmissions.get(stopping)?.request : undefined;
    const receipt = pendingStop ? await pendingStop : null;
    if (this.status.resuming[id] !== state) return;
    const interruptId = checkpoint ?? receipt?.interruptId;
    if (!interruptId || (pendingStop && !receipt)) {
      this.setEntry("resuming", id, null);
      return;
    }
    this.setEntry("resuming", id, { ...state, interruptId, phase: "admitting" });
    await this.submissions.continueSession(
      id,
      { ...snapshot, unsettledExecutionId: executionId, canContinue: true, interruptId },
      true,
      defaultSelection,
      { operationId, interruptId },
    );
    this.clearUnadmittedResume(id, operationId);
  }

  checkReceipt(id: string): Promise<UserMessageReceipt | null> {
    return this.submissions.checkReceipt(id);
  }
  checkContinuationReceipt(id: string): Promise<ContinuationReceipt | null> {
    return this.submissions.checkContinuationReceipt(id);
  }
  retryOriginalContinuation(id: string): Promise<ContinuationReceipt | null> {
    return this.submissions.retryOriginalContinuation(id);
  }
  retryOriginalSubmission(id: string): Promise<UserMessageReceipt | null> {
    return this.submissions.retryOriginalSubmission(id);
  }

  async compact(
    id: string,
    snapshot: SessionSnapshot,
    canCompact: boolean,
    defaultSelection: LlmSelection | null = null,
  ): Promise<void> {
    const chat = this.access.read().chats[id];
    const selection = idleChatSelection(chat, snapshot, defaultSelection);
    if (
      !canCompact ||
      this.state.closing.has(id) ||
      this.executionSettingsSaving(id) ||
      snapshot.sessionId !== id ||
      snapshot.canCompact !== true ||
      snapshot.admissionFenced ||
      snapshot.stopRequested ||
      !chat ||
      !this.access.canPersist() ||
      !selection ||
      chat.pending ||
      chat.pendingContinuation ||
      chat.messageEdit ||
      this.state.stopping[id] ||
      this.hasPendingInputRemoval(id) ||
      (this.state.compactions[id] && this.state.compactions[id].phase !== "settled")
    )
      return;

    await this.compactions.start(id, snapshot, selection);
  }

  cancelCompaction(id: string, snapshot: SessionSnapshot): Promise<void> {
    if (snapshot.sessionId !== id || snapshot.manualCompactionId) return Promise.resolve();
    const current = this.state.compactions[id];
    const operationId =
      snapshot.queuedCompactionId ??
      (current?.phase === "observing" && current.queued ? current.operationId : null);
    if (
      !operationId ||
      (current?.phase === "settled" && current.cancelledOperationId === operationId)
    )
      return Promise.resolve();
    return this.compactions.cancel(id, operationId);
  }

  private isCompacting(id: string): boolean {
    const operation = this.state.compactions[id];
    return (
      operation?.phase === "starting" || (operation?.phase === "observing" && !operation.queued)
    );
  }

  removePendingInput(
    id: string,
    executionId: string,
    submissionId: string,
    canRemove: boolean,
  ): Promise<void> {
    if (this.state.closing.has(id)) return Promise.resolve();
    return this.removals.remove(id, executionId, submissionId, canRemove);
  }

  checkPendingInputRemoval(id: string, executionId: string, submissionId: string): Promise<void> {
    return this.removals.check(id, executionId, submissionId);
  }

  canInterruptStart(id: string, start: StartOperation): boolean {
    const interrupt = this.state.startInterrupts[id];
    return (
      !this.state.closing.has(id) &&
      !(
        interrupt?.start.kind === start.kind &&
        interrupt.start.operationId === start.operationId &&
        (interrupt.pending || interrupt.confirmed)
      )
    );
  }

  async interruptStart(id: string, start: StartOperation): Promise<StartInterruptReceipt | null> {
    if (!this.canInterruptStart(id, start)) return null;
    const resume = this.state.resuming[id];
    if (
      start.kind === "continuation" &&
      resume?.operationId === start.operationId &&
      resume.phase === "waiting-for-interrupt"
    ) {
      // No request has been sent; the old execution's checkpoint stays intact.
      this.setEntry("resuming", id, null);
      return null;
    }
    const previousStop = this.state.stopping[id];
    const pending: StartInterruptState = { start, pending: true, confirmed: false };
    this.setEntry("startInterrupts", id, pending);
    try {
      const receipt = await this.client.interruptStart(id, start);
      if (
        receipt.operationId !== start.operationId ||
        !["prevented", "requested", "stale"].includes(receipt.status) ||
        (receipt.status === "requested" &&
          (!receipt.interruptId ||
            (!receipt.executionId && start.kind !== "queue" && start.kind !== "queueResume")))
      )
        throw new Error("Interrupt acknowledgement did not match the start.");
      if (this.state.startInterrupts[id] !== pending) return receipt;
      this.setEntry("startInterrupts", id, { start, pending: false, confirmed: true });
      this.applyStartInterrupt(id, start, receipt, previousStop);
      return receipt;
    } catch (cause) {
      if (this.state.startInterrupts[id] === pending)
        this.setEntry("startInterrupts", id, {
          start,
          pending: false,
          confirmed: false,
          error: `Interrupt acknowledgement uncertain: ${errorMessage(cause)}`,
        });
      return null;
    } finally {
      this.refreshSnapshot();
    }
  }

  private applyStartInterrupt(
    id: string,
    start: StartOperation,
    receipt: StartInterruptReceipt,
    previousStop: WorkspaceStopState | undefined,
  ): void {
    const { operationId, kind } = start;
    const queue = kind === "queue" || kind === "queueResume";
    if (kind === "continuation") {
      if (this.state.resuming[id]?.operationId === operationId) this.setEntry("resuming", id, null);
      if (receipt.status !== "stale") {
        if (this.access.read().chats[id]?.pendingContinuation?.original.operationId === operationId)
          this.access.updateChat(id, (chat) => ({
            ...chat,
            pendingContinuation: null,
            knownExecutionId: receipt.executionId ?? chat.knownExecutionId,
          }));
        this.finishContinuation(id, operationId, true);
      }
    } else if (kind === "message" && receipt.status === "prevented") {
      if (this.access.read().chats[id]?.pending?.original.submissionId === operationId)
        this.access.updateChat(id, (chat) => ({ ...chat, pending: null }));
    }
    if (queue) this.clearQueueStart(id, operationId);
    if (receipt.status !== "requested" || !receipt.interruptId) return;
    const observeAfter = nextSnapshotOrder();
    const { executionId, interruptId } = receipt;
    if (!executionId) {
      this.setEntry("queueHolds", id, { interruptId, observeAfter });
      return;
    }
    if (this.state.stopping[id] !== previousStop) return;
    if (queue && this.access.read().chats[id]?.knownExecutionId === null)
      this.access.updateChat(id, (chat) => ({ ...chat, knownExecutionId: executionId }));
    this.setEntry("stopping", id, {
      executionId,
      action: "interrupt",
      pending: true,
      error: null,
      observeAfter,
      interruptId,
      ...(kind === "continuation" ? { expectedResumeOperationId: operationId } : {}),
    });
  }

  async resumePromptQueue(id: string, interruptId: string): Promise<void> {
    const chat = this.access.read().chats[id];
    if (this.state.closing.has(id) || !chat || chat.queueStart || !this.access.canPersist()) return;
    const operationId = newUuid();
    const start = { kind: "queueResume", operationId, interruptId } as const;
    this.queueStartFences.set(id, nextSnapshotOrder());
    if (!this.access.updateChat(id, (previous) => ({ ...previous, queueStart: start }))) {
      this.clearQueueStart(id, operationId);
      this.access.updateChat(id, (previous) => ({
        ...previous,
        promptQueueError: "The Resume journal could not be saved. The queue was not released.",
      }));
      return;
    }
    try {
      const receipt = await this.client.resumePromptQueue(id, interruptId, operationId);
      this.applyQueueRelease(id, start, receipt);
    } catch (cause) {
      // Keep the exact release target when acknowledgement was lost. A held queue
      // is not proof that the earlier release request will never reach the server.
      if (!this.currentQueueStart(id, start)) return;
      if (!this.state.startInterrupts[id]?.pending)
        this.setEntry("startInterrupts", id, {
          start,
          pending: false,
          confirmed: false,
          error: `Resume acknowledgement uncertain: ${errorMessage(cause)}`,
        });
      this.checkQueueStart(id, start);
    } finally {
      this.refreshSnapshot();
    }
  }

  async stop(id: string, snapshot: SessionSnapshot, stopId: string | undefined): Promise<void> {
    const executionId = snapshot.unsettledExecutionId;
    const resumeId = snapshot.pendingResumeOperationId ?? snapshot.activeResumeOperationId;
    const expectedAction = resumeId ? "interrupt" : snapshot.stopAction;
    if (
      !id ||
      !executionId ||
      !expectedAction ||
      (stopId && !resumeId) ||
      this.state.closing.has(id)
    )
      return;
    const requestKey = `${id}/${executionId}/${resumeId ?? "interrupt"}`;
    if (this.stoppingRequests.has(requestKey)) return;
    this.stoppingRequests.add(requestKey);
    const pending = {
      executionId,
      action: expectedAction,
      ...(resumeId ? { expectedResumeOperationId: resumeId } : {}),
      pending: true,
      observeAfter: nextSnapshotOrder(),
      error: null,
    };
    this.setEntry("stopping", id, pending);
    const finish = (next: WorkspaceStopState | null) => {
      if (this.state.stopping[id] !== pending) return;
      this.setEntry("stopping", id, next);
      // A drain can be published before the acknowledgement supplies its checkpoint.
      // Recheck after admission instead of accepting a pre-acknowledgement frame.
      const observed = this.stopAdmissions.get(pending)?.observed;
      if (next && observed) this.checkStop(next, observed);
    };
    const request = (async (): Promise<StopReceipt | null> => {
      try {
        const receipt = await this.client.stopExecution(
          id,
          executionId,
          expectedAction,
          resumeId ?? undefined,
          expectedAction === "endPaused" ? (snapshot.interruptId ?? undefined) : undefined,
        );
        if (
          receipt.executionId !== executionId ||
          (receipt.status !== "settled" &&
            (receipt.status !== "requested" ||
              receipt.action !== expectedAction ||
              (receipt.action === "interrupt" && !receipt.interruptId)))
        )
          throw new Error("Stop was not acknowledged.");
        finish(
          receipt.status === "settled"
            ? null
            : {
                ...pending,
                observeAfter: nextSnapshotOrder(),
                ...(receipt.interruptId ? { interruptId: receipt.interruptId } : {}),
              },
        );
        if (resumeId && this.state.resuming[id]?.operationId === resumeId)
          this.setEntry("resuming", id, null);
        return receipt;
      } catch (cause) {
        const stale =
          cause instanceof RequestError &&
          cause.status === 409 &&
          isRecord(cause.responseBody) &&
          cause.responseBody.status === "stale";
        finish({
          ...pending,
          ...(snapshot.interruptId ? { priorInterruptId: snapshot.interruptId } : {}),
          pending: false,
          error: stale
            ? "Stop was rejected because the run changed state."
            : `Stop acknowledgement uncertain: ${errorMessage(cause)}`,
        });
        return null;
      } finally {
        this.stoppingRequests.delete(requestKey);
        this.refreshSnapshot();
      }
    })();
    this.stopAdmissions.set(pending, { request });
    try {
      await request;
    } finally {
      this.stopAdmissions.delete(pending);
    }
  }

  observeSnapshot(
    snapshot: SessionSnapshot,
    knownWhenRead: string | null,
    readOrder?: number,
  ): void {
    this.observeQueueStart(snapshot, readOrder);
    this.observeContinuation(snapshot);
    const resume = this.state.resuming[snapshot.sessionId];
    if (resume?.phase === "accepted" && snapshot.pendingResumeOperationId !== resume.operationId)
      this.checkResumed(snapshot.sessionId, resume);
    const compaction = this.state.compactions[snapshot.sessionId];
    const observedId = snapshot.manualCompactionId ?? snapshot.queuedCompactionId;
    if (
      observedId &&
      (!compaction ||
        (compaction.phase === "settled" && compaction.cancelledOperationId !== observedId))
    ) {
      this.setEntry("compactions", snapshot.sessionId, {
        phase: "observing",
        operationId: observedId,
        queued: observedId === snapshot.queuedCompactionId,
      });
    }
    if (
      (compaction?.phase === "observing" || compaction?.phase === "uncertain") &&
      snapshot.unsettledExecutionId !== compaction.operationId &&
      snapshot.queuedCompactionId !== compaction.operationId &&
      snapshot.manualCompactionId !== compaction.operationId
    )
      void this.compactions.check(snapshot.sessionId, compaction.operationId);

    const executionId = this.access.read().chats[snapshot.sessionId]?.knownExecutionId;
    if (executionId) {
      if (executionSettled(snapshot, executionId, knownWhenRead))
        this.clearKnownExecution(snapshot.sessionId, executionId);
      else if (
        snapshot.unsettledExecutionId === null &&
        snapshot.queuedInputExecutionId !== executionId
      )
        this.checkExecutionSettlement(snapshot.sessionId, executionId);
    }

    const stopping = this.state.stopping[snapshot.sessionId];
    if (!stopping || readOrder === undefined || readOrder <= stopping.observeAfter) return;

    const admission = this.stopAdmissions.get(stopping);
    if (admission && !snapshot.requiresRecovery) {
      admission.observed = snapshot;
      return;
    }
    this.observeStop(snapshot, stopping);
  }

  private observeContinuation(snapshot: SessionSnapshot): void {
    const id = snapshot.sessionId;
    const original = this.access.read().chats[id]?.pendingContinuation?.original;
    if (!original) return;
    const { operationId } = original;
    const executionId = original.resumePaused ? original.expectedLastExecutionId : operationId;
    const observed = original.resumePaused
      ? snapshot.unsettledExecutionId === executionId &&
        (snapshot.pendingResumeOperationId === operationId ||
          snapshot.activeResumeOperationId === operationId)
      : snapshot.unsettledExecutionId === executionId ||
        snapshot.lastSettlement?.executionId === executionId;
    if (!observed) return;
    this.acceptContinuation(id, operationId, { sessionId: id, operationId, executionId }, true);
    this.finishContinuation(id, operationId, true);
  }

  private acceptContinuation(
    id: string,
    operationId: string,
    receipt: ContinuationReceipt,
    observed = false,
  ) {
    if (this.access.read().chats[id]?.pendingContinuation?.original.operationId !== operationId)
      return;
    this.access.updateChat(id, (chat) => applyContinuationReceipt(chat, id, receipt));
    const resume = this.state.resuming[id];
    if (
      resume?.phase !== "admitting" ||
      resume.operationId !== operationId ||
      resume.executionId !== receipt.executionId
    )
      return;
    const accepted = { ...resume, phase: "accepted" } as const;
    this.setEntry("resuming", id, accepted);
    // Snapshot observations schedule their own check once the pending generation drains.
    if (!observed) this.checkResumed(id, accepted);
  }

  private clearUnadmittedResume(id: string, operationId: string) {
    const resume = this.state.resuming[id];
    if (
      resume?.operationId === operationId &&
      resume.phase === "admitting" &&
      this.access.read().chats[id]?.pendingContinuation?.original.operationId !== operationId
    )
      this.setEntry("resuming", id, null);
  }

  private observeQueueStart(snapshot: SessionSnapshot, readOrder?: number): void {
    if (readOrder === undefined) return;
    const id = snapshot.sessionId;
    const hold = this.state.queueHolds[id];
    if (hold && readOrder > hold.observeAfter) this.setEntry("queueHolds", id, null);
    const start = this.access.read().chats[id]?.queueStart;
    if (
      !start ||
      readOrder <= (this.queueStartFences.get(id) ?? 0) ||
      !this.currentQueueStart(id, start)
    )
      return;
    if (start.kind === "queueResume") {
      if (snapshot.promptQueueResumeOperationId === start.operationId) {
        if (!start.releaseConfirmed) this.confirmQueueRelease(id, start);
        return;
      }
      if (start.releaseConfirmed && snapshot.promptQueueInterruptId === start.interruptId) return;
    } else if (snapshot.promptQueueInterruptId) {
      this.clearQueueStart(id, start.operationId);
      return;
    }
    this.checkQueueStart(id, start);
  }

  private currentQueueStart(id: string, start: QueueStartJournal) {
    const current = this.access.read().chats[id]?.queueStart;
    const interrupt = this.state.startInterrupts[id];
    return (
      current?.operationId === start.operationId &&
      current.kind === start.kind &&
      !(interrupt?.start.operationId === start.operationId && interrupt.pending) &&
      (current.kind === "queue" ||
        (start.kind === "queueResume" &&
          current.interruptId === start.interruptId &&
          current.releaseConfirmed === start.releaseConfirmed))
    );
  }

  private applyQueueRelease(id: string, start: QueueRelease, receipt: QueueResumeReceipt) {
    if (!this.currentQueueStart(id, start)) return;
    const { operationId, interruptId } = start;
    if (
      receipt.operationId !== operationId ||
      receipt.interruptId !== interruptId ||
      !["released", "stale"].includes(receipt.status)
    )
      throw new Error("Resume acknowledgement did not match the queue hold.");
    if (receipt.status === "released") {
      this.queueStartFences.set(id, nextSnapshotOrder());
      const confirmed = this.confirmQueueRelease(id, start);
      this.checkQueueStart(id, confirmed);
    } else this.clearQueueStart(id, operationId);
    if (this.state.queueHolds[id]?.interruptId === interruptId)
      this.setEntry("queueHolds", id, null);
  }

  private checkQueueStart(id: string, start: QueueStartJournal) {
    // Receipt and snapshot checks can overlap if a release is confirmed mid-read.
    const phase = start.kind === "queueResume" && start.releaseConfirmed ? "snapshot" : "receipt";
    void this.scheduleObservation(`${phase}/${id}/${start.operationId}`, () => {
      if (this.currentQueueStart(id, start))
        return this.readQueueStart(id, start, AbortSignal.timeout(5_000));
    });
  }

  private async readQueueStart(id: string, start: QueueStartJournal, deadline: AbortSignal) {
    const { operationId } = start;
    if (start.kind === "queueResume") {
      if (!start.releaseConfirmed) {
        const receipt = await this.client.getPromptQueueResumeReceipt(id, operationId, deadline);
        if (receipt) this.applyQueueRelease(id, start, receipt);
        return;
      }
      // A delayed transcript frame can describe idle before release. Verify that
      // neither the old hold nor its released work is still addressable.
      const order = nextSnapshotOrder();
      const snapshot = await this.client.getSnapshot(id, deadline);
      if (
        snapshot.sessionId === id &&
        this.currentQueueStart(id, start) &&
        order > (this.queueStartFences.get(id) ?? 0) &&
        snapshot.promptQueueResumeOperationId !== operationId &&
        snapshot.promptQueueInterruptId !== start.interruptId
      )
        this.clearQueueStart(id, operationId);
      return;
    }
    const receipt = await this.client.getMessageReceipt(id, operationId, deadline);
    if (!this.currentQueueStart(id, start)) return;
    if (!receipt) {
      const queued = await this.client.getPromptQueueReceipt(id, operationId, deadline);
      if (
        queued?.sessionId === id &&
        queued.submission.submissionId === operationId &&
        queued.status === "removed" &&
        this.currentQueueStart(id, start)
      )
        this.clearQueueStart(id, operationId);
      return;
    }
    if (
      receipt.sessionId !== id ||
      receipt.submission.submissionId !== operationId ||
      receipt.acceptance !== "accepted" ||
      !receipt.executionId
    )
      return;
    const snapshot = await this.client.getSnapshot(id, deadline);
    if (
      snapshot.sessionId === id &&
      this.currentQueueStart(id, start) &&
      executionSettled(snapshot, receipt.executionId, receipt.executionId)
    )
      this.clearQueueStart(id, operationId);
  }

  // Keep only the latest trailing check, including the checkpoint that prompted it.
  // Each read verifies identity before dispatch and before applying its result.
  private async scheduleObservation(key: ObservationKey, read: Observation) {
    if (this.observations.has(key)) {
      this.observations.set(key, read);
      return;
    }
    let next: Observation | null = read;
    while (next) {
      this.observations.set(key, null);
      try {
        await next();
      } catch {
        // Failed reads prove nothing. Only another observation requests a retry.
      }
      next = this.observations.get(key) ?? null;
    }
    this.observations.delete(key);
  }

  private checkSnapshot(
    id: string,
    key: ObservationKey,
    current: () => boolean,
    apply: (snapshot: SessionSnapshot) => void,
  ) {
    void this.scheduleObservation(key, async () => {
      if (!current()) return;
      const snapshot = await this.client.getSnapshot(id, AbortSignal.timeout(5_000));
      if (snapshot.sessionId === id && current()) apply(snapshot);
    });
  }

  private checkStop(stopping: WorkspaceStopState, observed: SessionSnapshot) {
    const id = observed.sessionId;
    this.checkSnapshot(
      id,
      stopping,
      () => this.state.stopping[id] === stopping,
      (snapshot) => this.observeStop(snapshot, stopping, observed),
    );
  }

  private observeStop(
    snapshot: SessionSnapshot,
    stopping: WorkspaceStopState,
    checkedAfter?: SessionSnapshot,
  ) {
    const { sessionId: id, interruptId } = snapshot;
    const sameExecution = snapshot.unsettledExecutionId === stopping.executionId;
    const replaced =
      stopping.interruptId && (!sameExecution || interruptId !== stopping.interruptId);
    const drained =
      sameExecution &&
      interruptId &&
      !snapshot.stopRequested &&
      snapshot.pauses?.some(({ reason }) => reason === "interrupted");
    // Without an acknowledgement we can retire the warning on a verified pause,
    // but cannot attribute a checkpoint to a specific Resume or admit one locally.
    const lostInterrupt =
      !stopping.pending &&
      stopping.action === "interrupt" &&
      !stopping.expectedResumeOperationId &&
      !snapshot.activeResumeOperationId &&
      !snapshot.pendingResumeOperationId &&
      interruptId !== stopping.priorInterruptId &&
      drained;
    if (!checkedAfter && (replaced || lostInterrupt)) {
      this.checkStop(stopping, snapshot);
      return;
    }
    // Idle alone is not settlement evidence for a lost Stop or a saved pause.
    const settled =
      !stopping.interruptId && snapshot.lastSettlement?.executionId === stopping.executionId;
    if (
      settled ||
      snapshot.requiresRecovery ||
      (!this.state.resuming[id] &&
        (replaced ||
          (lostInterrupt && checkedAfter?.interruptId === interruptId) ||
          (drained && interruptId === stopping.interruptId)))
    )
      this.setEntry("stopping", id, null);
  }

  private checkResumed(id: string, resume: ChatResumeState) {
    const { operationId, executionId } = resume;
    this.checkSnapshot(
      id,
      resume,
      () => this.state.resuming[id] === resume,
      (snapshot) => {
        const applied =
          snapshot.activeResumeOperationId === operationId &&
          !snapshot.pendingResumeOperationId &&
          !snapshot.stopRequested &&
          !snapshot.pauses?.some(({ reason }) => reason === "interrupted") &&
          snapshot.stopAction === "interrupt";
        const superseded =
          (snapshot.pendingResumeOperationId &&
            snapshot.pendingResumeOperationId !== operationId) ||
          (!snapshot.pendingResumeOperationId &&
            ((snapshot.activeResumeOperationId &&
              snapshot.activeResumeOperationId !== operationId) ||
              (resume.interruptId &&
                snapshot.interruptId &&
                snapshot.interruptId !== resume.interruptId)));
        // This read starts after Resume was accepted. A quick settlement or successor
        // is authoritative too; waiting only for the resumed driver can miss it entirely.
        const settled = executionSettled(snapshot, executionId, executionId);
        if (
          !(
            this.state.startInterrupts[id]?.pending &&
            this.state.startInterrupts[id]?.start.operationId === operationId
          ) &&
          this.state.stopping[id]?.expectedResumeOperationId !== operationId &&
          (settled || (snapshot.unsettledExecutionId === executionId && (applied || superseded)))
        ) {
          this.setEntry("resuming", id, null);
          const stopping = this.state.stopping[id];
          if (stopping?.executionId === executionId && !stopping.expectedResumeOperationId)
            this.setEntry("stopping", id, null);
          this.refreshSnapshot();
        }
      },
    );
  }

  private checkExecutionSettlement(id: string, executionId: string) {
    // Unlike a streamed snapshot, this read starts after recording the receipt.
    this.checkSnapshot(
      id,
      `settlement/${id}/${executionId}`,
      () => this.access.read().chats[id]?.knownExecutionId === executionId,
      (snapshot) => {
        if (executionSettled(snapshot, executionId, executionId))
          this.clearKnownExecution(id, executionId);
      },
    );
  }

  private clearKnownExecution(id: string, executionId: string): void {
    if (this.access.read().chats[id]?.knownExecutionId === executionId)
      this.access.updateChat(id, (previous) => ({ ...previous, knownExecutionId: null }));
  }

  watchPendingReceipts(): () => void {
    const abortReads = () => {
      for (const controller of this.receiptReads.values()) controller?.abort();
      for (const { controller } of this.continuationChecks.values()) controller?.abort();
      this.promptQueue.abortReads();
    };
    const checkPending = () => {
      if (document.hidden) {
        abortReads();
        return;
      }
      for (const [id, chat] of Object.entries(this.access.read().chats)) {
        if (chat.pending?.status === "uncertain") void this.checkReceipt(id);
        if (chat.pendingPrompt?.status === "uncertain") void this.checkPromptQueueReceipt(id);
        if (chat.pendingContinuation?.status === "uncertain")
          void this.checkContinuationReceipt(id);
        if (chat.queueStart?.kind === "queueResume") this.checkQueueStart(id, chat.queueStart);
      }
    };
    checkPending();
    window.addEventListener("focus", checkPending);
    document.addEventListener("visibilitychange", checkPending);
    return () => {
      abortReads();
      window.removeEventListener("focus", checkPending);
      document.removeEventListener("visibilitychange", checkPending);
    };
  }

  private finishContinuation(id: string, operationId: string, cancel = false) {
    const check = this.continuationChecks.get(id);
    if (check?.operationId !== operationId) return;
    if (cancel) check.controller?.abort();
    this.continuationChecks.delete(id);
    this.setEntry("checkingContinuations", id, null);
    this.clearUnadmittedResume(id, operationId);
  }

  private clearQueueStart(id: string, operationId: string): void {
    if (this.access.read().chats[id]?.queueStart?.operationId !== operationId) return;
    this.queueStartFences.delete(id);
    this.access.updateChat(id, (chat) => ({ ...chat, queueStart: undefined }));
    const interrupt = this.state.startInterrupts[id];
    if (interrupt?.start.operationId === operationId && interrupt.error)
      this.setEntry("startInterrupts", id, null);
  }

  private confirmQueueRelease(id: string, start: QueueRelease) {
    const confirmed = { ...start, releaseConfirmed: true };
    this.access.updateChat(id, (chat) => ({ ...chat, queueStart: confirmed }));
    return confirmed;
  }

  private setEntry<K extends keyof CommandTables>(
    table: K,
    id: string,
    value: CommandTables[K][string] | null,
  ) {
    const next: Record<string, unknown> = { ...this.state[table] };
    if (value === null) delete next[id];
    else next[id] = value;
    this.publish({ [table]: next });
  }

  private publish(update: Partial<WorkspaceCommandState>): void {
    this.state = { ...this.state, ...update };
    this.changed(this.state);
  }
}

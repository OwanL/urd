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
import { compactionBlocksSend } from "../chat/ChatCommands.ts";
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
import type {
  UserMessageReceipt,
  UserMessageSubmission,
} from "../sessions/inputs/UserMessageSubmission.ts";

export type WorkspaceStopState = ChatStopState & {
  readonly observeAfter: number;
  readonly interruptId?: string;
};
type WorkspaceCompactionState = ChatCompactionState;

export interface WorkspaceCommandState {
  readonly closing: ReadonlySet<string>;
  readonly unconfirmedCloses: ReadonlySet<string>;
  readonly closeError: { readonly sessionId: string; readonly message: string } | null;
  readonly savingSubagentProviders: ReadonlySet<string>;
  readonly subagentProviderError: { readonly sessionId: string; readonly message: string } | null;
  readonly compactions: Readonly<Record<string, WorkspaceCompactionState>>;
  readonly stopping: Readonly<Record<string, WorkspaceStopState>>;
  readonly resuming: Readonly<Record<string, ChatResumeState>>;
  readonly checking: Readonly<Record<string, boolean>>;
  readonly checkingContinuations: Readonly<Record<string, boolean>>;
  readonly pendingInputRemovals: Readonly<Record<string, PendingInputRemovalState>>;
  readonly queueHolds: Readonly<Record<string, { interruptId: string; observeAfter: number }>>;
  readonly startInterrupts: Readonly<Record<string, StartInterruptState>>;
}

export interface NotSentResendResult {
  readonly submissionId: string;
  readonly receipt: UserMessageReceipt | null;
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
  private readonly checks = new Set<string>();
  private readonly receiptReads = new Map<string, AbortController>();
  private readonly continuationChecks = new Map<string, string>();
  private readonly continuationReceiptReads = new Map<string, AbortController>();
  private readonly stoppingRequests = new Set<string>();
  private readonly stopAdmissions = new Map<string, Promise<StopReceipt | null>>();
  private readonly queueStartReads = new Set<string>();
  private readonly queueSnapshotReads = new Set<string>();
  private readonly queueStartFences = new Map<string, number>();
  private readonly resumeChecks = new Set<string>();
  private readonly stopChecks = new Set<string>();
  private readonly settlementReads = new Set<string>();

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
      set: (key, state) => this.setPendingInputRemoval(key, state),
      knownExecutionId: (id) => this.access.read().chats[id]?.knownExecutionId ?? null,
      observeSnapshot: (snapshot, knownWhenRead) => this.observeSnapshot(snapshot, knownWhenRead),
      refreshSnapshot,
    });
    this.compactions = new CompactionCommands(client, {
      get: (id) => this.state.compactions[id],
      set: (id, state) => this.setCompaction(id, state),
      refreshSnapshot,
    });
    this.promptQueue = new PromptQueueCommands(client, access, refreshSnapshot);
    this.submissions = new SubmissionCommands(client, access, {
      executionSettingsSaving: (id) => this.executionSettingsSaving(id),
      isCompacting: (id) => this.isCompacting(id),
      compactionBlocksSend: (id, snapshot) =>
        compactionBlocksSend(snapshot, this.state.compactions[id]),
      isStopping: (id) => this.state.stopping[id]?.pending === true,
      hasPendingInputRemoval: (id) => this.hasPendingInputRemoval(id),
      isChecking: (id) => this.checks.has(id),
      isCheckingContinuation: (id, operationId) => this.continuationChecks.get(id) === operationId,
      beginReceiptRead: (id, controller) => {
        if (controller) this.receiptReads.set(id, controller);
        this.checks.add(id);
        this.setChecking(id, true);
      },
      endReceiptRead: (id) => {
        this.checks.delete(id);
        this.receiptReads.delete(id);
        this.setChecking(id, false);
      },
      beginContinuationReceiptRead: (id, operationId, controller) => {
        if (controller) this.continuationReceiptReads.set(id, controller);
        this.continuationChecks.set(id, operationId);
        this.setCheckingContinuation(id, true);
      },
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

  send(
    id: string,
    snapshot: SessionSnapshot,
    active: boolean,
    canSend: boolean,
    defaultSelection: LlmSelection | null = null,
    onJournaled?: (submissionId: string) => void,
  ): Promise<UserMessageReceipt | null> {
    if (this.state.closing.has(id)) return Promise.resolve(null);
    return this.submissions.send(id, snapshot, active, canSend, defaultSelection, onJournaled);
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
    let startId: string | undefined;
    return this.promptQueue
      .enqueue(
        id,
        snapshot,
        selection,
        (operationId) => {
          if (this.access.read().chats[id]?.queueStart?.operationId === operationId) {
            startId = operationId;
            this.queueStartFences.set(id, nextSnapshotOrder());
          }
          onJournaled?.(operationId);
        },
        draft,
        startsWork,
      )
      .then((receipt) => {
        if (
          startId &&
          (receipt?.status === "removed" ||
            (!receipt && !this.access.read().chats[id]?.pendingPrompt))
        )
          this.clearQueueStart(id, startId);
        return receipt;
      });
  }

  checkPromptQueueReceipt(id: string) {
    return this.promptQueue.reconcile(id, "check");
  }

  retryEnqueuePrompt(id: string) {
    if (this.state.closing.has(id) || this.executionSettingsSaving(id))
      return Promise.resolve(null);
    return this.promptQueue.reconcile(id, "retry");
  }

  continueSession(
    id: string,
    snapshot: SessionSnapshot,
    canContinue: boolean,
    defaultSelection: LlmSelection | null = null,
  ): Promise<void> {
    if (this.state.closing.has(id) || !canContinue || this.state.resuming[id])
      return Promise.resolve();
    const stopping = this.state.stopping[id];
    const executionId = snapshot.unsettledExecutionId;
    const interrupting =
      stopping?.pending && stopping.action === "interrupt" && stopping.executionId === executionId;
    const checkpoint = interrupting ? stopping.interruptId : snapshot.interruptId;
    if (!executionId || (!interrupting && !checkpoint))
      return this.submissions
        .continueSession(id, snapshot, canContinue, defaultSelection)
        .then(() => {});

    const operationId = newUuid();
    const state: ChatResumeState = {
      executionId,
      operationId,
      phase: interrupting && !checkpoint ? "waiting-for-interrupt" : "admitting",
    };
    this.setResuming(id, state);
    const pendingStop = interrupting ? this.stopAdmissions.get(id) : undefined;
    return (async () => {
      const receipt = pendingStop ? await pendingStop : null;
      const interruptId = checkpoint ?? receipt?.interruptId;
      if (!interruptId || (pendingStop && !receipt)) {
        if (this.state.resuming[id]?.operationId === operationId) this.setResuming(id, null);
        return;
      }
      if (this.state.resuming[id]?.operationId !== operationId) return;
      this.setResuming(id, { ...state, interruptId, phase: "admitting" });
      const resumed = await this.submissions.continueSession(
        id,
        { ...snapshot, unsettledExecutionId: executionId, canContinue: true, interruptId },
        true,
        defaultSelection,
        { operationId, interruptId },
      );
      if (this.state.resuming[id]?.operationId !== operationId) return;
      if (
        resumed?.sessionId === id &&
        resumed.operationId === operationId &&
        resumed.executionId === executionId
      ) {
        this.setResuming(id, { ...state, interruptId, phase: "accepted" });
        void this.checkResumed(id, operationId, executionId);
      } else if (
        this.access.read().chats[id]?.pendingContinuation?.original.operationId === operationId
      ) {
        this.setResuming(id, { ...state, interruptId, phase: "admitting" });
      } else this.setResuming(id, null);
    })();
  }
  resendNotSent(
    id: string,
    snapshot: SessionSnapshot,
    source: UserMessageSubmission,
  ): Promise<NotSentResendResult | null> {
    if (this.state.closing.has(id)) return Promise.resolve(null);
    return this.submissions.resendNotSent(id, snapshot, source);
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

  private setCompaction(id: string, compaction: WorkspaceCompactionState): void {
    this.publish({ compactions: { ...this.state.compactions, [id]: compaction } });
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
      this.setResuming(id, null);
      return null;
    }
    const previousStop = this.state.stopping[id];
    const pending: StartInterruptState = { start, pending: true, confirmed: false };
    this.setStartInterrupt(id, pending);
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
      this.setStartInterrupt(id, { start, pending: false, confirmed: true });
      this.applyStartInterrupt(id, start, receipt, previousStop);
      return receipt;
    } catch (cause) {
      if (this.state.startInterrupts[id] === pending)
        this.setStartInterrupt(id, {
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
    if (kind === "continuation") {
      if (this.state.resuming[id]?.operationId === operationId) this.setResuming(id, null);
      if (receipt.status !== "stale") {
        if (this.access.read().chats[id]?.pendingContinuation?.original.operationId === operationId)
          this.access.updateChat(id, (chat) => ({
            ...chat,
            pendingContinuation: null,
            knownExecutionId: receipt.executionId ?? chat.knownExecutionId,
          }));
        if (this.continuationChecks.get(id) === operationId) {
          this.continuationReceiptReads.get(id)?.abort();
          this.finishContinuation(id, operationId);
        }
      }
    } else if (kind === "message" && receipt.status === "prevented") {
      if (this.access.read().chats[id]?.pending?.original.submissionId === operationId)
        this.access.updateChat(id, (chat) => ({ ...chat, pending: null }));
    }
    if (kind === "queue" || kind === "queueResume") this.clearQueueStart(id, operationId);
    if (receipt.status !== "requested" || !receipt.interruptId) return;
    const observeAfter = nextSnapshotOrder();
    if (receipt.executionId) {
      if (this.state.stopping[id] === previousStop) {
        const executionId = receipt.executionId;
        if (
          (kind === "queue" || kind === "queueResume") &&
          this.access.read().chats[id]?.knownExecutionId === null
        )
          this.access.updateChat(id, (chat) => ({ ...chat, knownExecutionId: executionId }));
        this.setStopping(id, {
          executionId: receipt.executionId,
          action: "interrupt",
          pending: true,
          error: null,
          observeAfter,
          interruptId: receipt.interruptId,
          ...(kind === "continuation" ? { expectedResumeOperationId: operationId } : {}),
        });
      }
    } else this.setQueueHold(id, { interruptId: receipt.interruptId, observeAfter });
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
      if (this.access.read().chats[id]?.queueStart?.operationId !== operationId) return;
      if (
        receipt.operationId !== operationId ||
        receipt.interruptId !== interruptId ||
        !["released", "stale"].includes(receipt.status)
      )
        throw new Error("Resume acknowledgement did not match the queue hold.");
      if (receipt.status === "released") {
        this.queueStartFences.set(id, nextSnapshotOrder());
        this.confirmQueueRelease(id, start);
        void this.checkQueueSnapshot(id, operationId);
      } else this.clearQueueStart(id, operationId);
      if (this.state.queueHolds[id]?.interruptId === interruptId) this.setQueueHold(id, null);
    } catch (cause) {
      // Keep the exact release target when acknowledgement was lost. A held queue
      // is not proof that the earlier release request will never reach the server.
      if (
        this.access.read().chats[id]?.queueStart?.operationId === operationId &&
        !this.state.startInterrupts[id]?.pending
      )
        this.setStartInterrupt(id, {
          start,
          pending: false,
          confirmed: false,
          error: `Resume acknowledgement uncertain: ${errorMessage(cause)}`,
        });
      if (this.access.read().chats[id]?.queueStart?.operationId === operationId)
        void this.checkQueueReleaseReceipt(id, start);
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
    this.setStopping(id, pending);
    const request = (async (): Promise<StopReceipt | null> => {
      try {
        const receipt = await this.client.stopExecution(
          id,
          executionId,
          expectedAction,
          resumeId ?? undefined,
        );
        if (
          receipt.executionId !== executionId ||
          (receipt.status !== "settled" &&
            (receipt.status !== "requested" ||
              receipt.action !== expectedAction ||
              (receipt.action === "interrupt" && !receipt.interruptId)))
        )
          throw new Error("Stop was not acknowledged.");
        if (this.state.stopping[id] === pending)
          this.setStopping(
            id,
            receipt.status === "settled"
              ? null
              : {
                  ...pending,
                  observeAfter: nextSnapshotOrder(),
                  ...(receipt.interruptId ? { interruptId: receipt.interruptId } : {}),
                },
          );
        if (resumeId && this.state.resuming[id]?.operationId === resumeId)
          this.setResuming(id, null);
        return receipt;
      } catch (cause) {
        if (this.state.stopping[id] === pending) {
          const stale =
            cause instanceof RequestError &&
            cause.status === 409 &&
            isRecord(cause.responseBody) &&
            cause.responseBody.status === "stale";
          this.setStopping(id, {
            ...pending,
            pending: false,
            error: stale
              ? "Stop was rejected because the run changed state."
              : `Stop acknowledgement uncertain: ${errorMessage(cause)}`,
          });
        }
        return null;
      } finally {
        this.stoppingRequests.delete(requestKey);
        this.refreshSnapshot();
      }
    })();
    this.stopAdmissions.set(id, request);
    try {
      await request;
    } finally {
      if (this.stopAdmissions.get(id) === request) this.stopAdmissions.delete(id);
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
    if (
      resume?.phase === "admitting" &&
      !this.access.read().chats[snapshot.sessionId]?.pendingContinuation &&
      (snapshot.pendingResumeOperationId === resume.operationId ||
        snapshot.activeResumeOperationId === resume.operationId)
    )
      this.setResuming(snapshot.sessionId, { ...resume, phase: "accepted" });
    if (
      this.state.resuming[snapshot.sessionId]?.phase === "accepted" &&
      resume &&
      snapshot.pendingResumeOperationId !== resume.operationId
    )
      void this.checkResumed(snapshot.sessionId, resume.operationId, resume.executionId);
    const compaction = this.state.compactions[snapshot.sessionId];
    const observedId = snapshot.manualCompactionId ?? snapshot.queuedCompactionId;
    if (
      observedId &&
      (!compaction ||
        (compaction.phase === "settled" && compaction.cancelledOperationId !== observedId))
    ) {
      this.setCompaction(snapshot.sessionId, {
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
        void this.checkExecutionSettlement(snapshot.sessionId, executionId);
    }

    const stopping = this.state.stopping[snapshot.sessionId];
    if (!stopping || readOrder === undefined || readOrder <= stopping.observeAfter) return;

    const interruptionDrained =
      stopping.interruptId &&
      !snapshot.stopRequested &&
      snapshot.interruptId === stopping.interruptId &&
      snapshot.pauses?.some(({ reason }) => reason === "interrupted");
    if (
      stopping.interruptId &&
      (snapshot.unsettledExecutionId !== stopping.executionId ||
        snapshot.interruptId !== stopping.interruptId)
    ) {
      void this.checkStopReplaced(snapshot.sessionId, stopping);
      return;
    }
    if (
      snapshot.requiresRecovery ||
      (interruptionDrained && !this.state.resuming[snapshot.sessionId])
    )
      this.setStopping(snapshot.sessionId, null);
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
    this.access.updateChat(id, (chat) =>
      chat.pendingContinuation?.original.operationId === operationId
        ? applyContinuationReceipt(chat, id, { sessionId: id, operationId, executionId })
        : chat,
    );
    if (this.continuationChecks.get(id) === operationId) {
      this.continuationReceiptReads.get(id)?.abort();
      this.finishContinuation(id, operationId);
    }
  }

  private observeQueueStart(
    snapshot: SessionSnapshot,
    readOrder?: number,
    authoritative = false,
  ): void {
    const id = snapshot.sessionId;
    const hold = this.state.queueHolds[id];
    if (hold && readOrder !== undefined && readOrder > hold.observeAfter)
      this.setQueueHold(id, null);
    const start = this.access.read().chats[id]?.queueStart;
    const interrupt = this.state.startInterrupts[id];
    if (
      !start ||
      readOrder === undefined ||
      readOrder <= (this.queueStartFences.get(id) ?? 0) ||
      (interrupt?.start.operationId === start.operationId && interrupt.pending)
    )
      return;
    if (start.kind === "queueResume") {
      if (snapshot.promptQueueResumeOperationId === start.operationId) {
        if (!start.releaseConfirmed) this.confirmQueueRelease(id, start);
      } else if (start.releaseConfirmed && snapshot.promptQueueInterruptId !== start.interruptId) {
        // A delayed transcript frame can describe idle before the release. Confirm
        // that neither this hold nor its released work is still addressable.
        if (authoritative) this.clearQueueStart(id, start.operationId);
        else void this.checkQueueSnapshot(id, start.operationId);
      } else if (!start.releaseConfirmed) void this.checkQueueReleaseReceipt(id, start);
    } else if (snapshot.promptQueueInterruptId) {
      this.clearQueueStart(id, start.operationId);
    } else if (!this.queueStartReads.has(start.operationId)) {
      void this.checkQueueStart(id, start);
    }
  }

  private async checkQueueReleaseReceipt(
    id: string,
    start: Extract<QueueStartJournal, { kind: "queueResume" }>,
  ): Promise<void> {
    const { operationId, interruptId } = start;
    if (this.queueStartReads.has(operationId)) return;
    this.queueStartReads.add(operationId);
    try {
      const receipt = await this.client.getPromptQueueResumeReceipt(
        id,
        operationId,
        AbortSignal.timeout(5_000),
      );
      if (
        !receipt ||
        receipt.operationId !== operationId ||
        receipt.interruptId !== interruptId ||
        this.access.read().chats[id]?.queueStart?.operationId !== operationId ||
        (this.state.startInterrupts[id]?.start.operationId === operationId &&
          this.state.startInterrupts[id]?.pending)
      )
        return;
      if (receipt.status === "stale") this.clearQueueStart(id, operationId);
      else if (receipt.status === "released") {
        this.queueStartFences.set(id, nextSnapshotOrder());
        this.confirmQueueRelease(id, start);
        await this.checkQueueSnapshot(id, operationId);
      }
    } catch {
      // Missing acknowledgement is not proof the release request will never arrive.
    } finally {
      this.queueStartReads.delete(operationId);
    }
  }

  private async checkQueueSnapshot(id: string, operationId: string): Promise<void> {
    if (this.queueSnapshotReads.has(operationId)) return;
    this.queueSnapshotReads.add(operationId);
    const readOrder = nextSnapshotOrder();
    try {
      const snapshot = await this.client.getSnapshot(id, AbortSignal.timeout(5_000));
      if (
        snapshot.sessionId === id &&
        this.access.read().chats[id]?.queueStart?.operationId === operationId
      )
        this.observeQueueStart(snapshot, readOrder, true);
    } catch {
      // A later snapshot can reconcile the journal; never replay the release.
    } finally {
      this.queueSnapshotReads.delete(operationId);
    }
  }

  private async checkQueueStart(id: string, start: QueueStartJournal): Promise<void> {
    this.queueStartReads.add(start.operationId);
    try {
      const deadline = AbortSignal.timeout(5_000);
      const receipt = await this.client.getMessageReceipt(id, start.operationId, deadline);
      if (!receipt) {
        const queued = await this.client.getPromptQueueReceipt(id, start.operationId, deadline);
        if (
          queued?.sessionId === id &&
          queued.submission.submissionId === start.operationId &&
          queued.status === "removed" &&
          this.access.read().chats[id]?.queueStart?.operationId === start.operationId
        )
          this.clearQueueStart(id, start.operationId);
        return;
      }
      if (
        receipt.sessionId !== id ||
        receipt.submission.submissionId !== start.operationId ||
        receipt.acceptance !== "accepted" ||
        !receipt.executionId ||
        this.access.read().chats[id]?.queueStart?.operationId !== start.operationId
      )
        return;
      const snapshot = await this.client.getSnapshot(id, deadline);
      if (
        snapshot.sessionId !== id ||
        this.access.read().chats[id]?.queueStart?.operationId !== start.operationId ||
        !executionSettled(snapshot, receipt.executionId, receipt.executionId)
      )
        return;
      this.clearQueueStart(id, start.operationId);
    } catch {
      // Admission may not have happened yet; observe again on the next update.
    } finally {
      this.queueStartReads.delete(start.operationId);
    }
  }

  private async checkStopReplaced(id: string, stopping: WorkspaceStopState): Promise<void> {
    if (this.stopChecks.has(id)) return;
    this.stopChecks.add(id);
    try {
      const snapshot = await this.client.getSnapshot(id, AbortSignal.timeout(5_000));
      if (
        this.state.stopping[id] === stopping &&
        !this.state.resuming[id] &&
        (snapshot.unsettledExecutionId !== stopping.executionId ||
          (stopping.interruptId && snapshot.interruptId !== stopping.interruptId))
      )
        this.setStopping(id, null);
    } catch {
      // An unavailable observation cannot establish that the target changed.
    } finally {
      this.stopChecks.delete(id);
    }
  }

  private async checkResumed(id: string, operationId: string, executionId: string): Promise<void> {
    if (this.resumeChecks.has(id)) return;
    this.resumeChecks.add(id);
    try {
      const snapshot = await this.client.getSnapshot(id, AbortSignal.timeout(5_000));
      const resume = this.state.resuming[id];
      const applied =
        snapshot.activeResumeOperationId === operationId &&
        !snapshot.pendingResumeOperationId &&
        !snapshot.stopRequested &&
        !snapshot.pauses?.some(({ reason }) => reason === "interrupted") &&
        snapshot.stopAction === "interrupt";
      const superseded =
        (snapshot.pendingResumeOperationId && snapshot.pendingResumeOperationId !== operationId) ||
        (!snapshot.pendingResumeOperationId &&
          ((snapshot.activeResumeOperationId && snapshot.activeResumeOperationId !== operationId) ||
            (resume?.interruptId &&
              snapshot.interruptId &&
              snapshot.interruptId !== resume.interruptId)));
      // This read starts after Resume was accepted. A quick settlement or successor
      // is authoritative too; waiting only for the resumed driver can miss it entirely.
      const settled = executionSettled(snapshot, executionId, executionId);
      if (
        snapshot.sessionId === id &&
        resume?.operationId === operationId &&
        !(
          this.state.startInterrupts[id]?.pending &&
          this.state.startInterrupts[id]?.start.operationId === operationId
        ) &&
        this.state.stopping[id]?.expectedResumeOperationId !== operationId &&
        (settled || (snapshot.unsettledExecutionId === executionId && (applied || superseded)))
      ) {
        this.setResuming(id, null);
        const stopping = this.state.stopping[id];
        if (stopping?.executionId === executionId && !stopping.expectedResumeOperationId)
          this.setStopping(id, null);
        this.refreshSnapshot();
      }
    } catch {
      // A failed observation does not repeat or infer the command.
    } finally {
      this.resumeChecks.delete(id);
    }
  }

  private async checkExecutionSettlement(id: string, executionId: string): Promise<void> {
    const key = `${id}:${executionId}`;
    if (this.settlementReads.has(key)) return;
    this.settlementReads.add(key);
    try {
      // A later run can replace the latest settlement. Unlike a streamed snapshot,
      // this read starts after the tab recorded the execution receipt.
      const snapshot = await this.client.getSnapshot(id, AbortSignal.timeout(5_000));
      if (snapshot.sessionId === id && executionSettled(snapshot, executionId, executionId))
        this.clearKnownExecution(id, executionId);
    } catch {
      // A failed read is not proof; the next snapshot can trigger another check.
    } finally {
      this.settlementReads.delete(key);
    }
  }

  private clearKnownExecution(id: string, executionId: string): void {
    if (this.access.read().chats[id]?.knownExecutionId === executionId)
      this.access.updateChat(id, (previous) => ({ ...previous, knownExecutionId: null }));
  }

  watchPendingReceipts(): () => void {
    const reads = this.receiptReads;
    const continuationReads = this.continuationReceiptReads;
    const checkPending = () => {
      if (document.hidden) {
        for (const controller of reads.values()) controller.abort();
        for (const controller of continuationReads.values()) controller.abort();
        this.promptQueue.abortReads();
        return;
      }
      for (const [id, chat] of Object.entries(this.access.read().chats)) {
        if (chat.pending?.status === "uncertain") void this.checkReceipt(id);
        if (chat.pendingPrompt?.status === "uncertain") void this.checkPromptQueueReceipt(id);
        if (chat.pendingContinuation?.status === "uncertain")
          void this.checkContinuationReceipt(id);
        if (chat.queueStart?.kind === "queueResume") {
          const start = chat.queueStart;
          if (start.releaseConfirmed) void this.checkQueueSnapshot(id, start.operationId);
          else void this.checkQueueReleaseReceipt(id, start);
        }
      }
    };
    checkPending();
    window.addEventListener("focus", checkPending);
    document.addEventListener("visibilitychange", checkPending);
    return () => {
      for (const controller of reads.values()) controller.abort();
      for (const controller of continuationReads.values()) controller.abort();
      window.removeEventListener("focus", checkPending);
      document.removeEventListener("visibilitychange", checkPending);
      this.promptQueue.abortReads();
    };
  }

  private finishContinuation(id: string, operationId: string): void {
    if (this.continuationChecks.get(id) !== operationId) return;
    this.continuationChecks.delete(id);
    this.continuationReceiptReads.delete(id);
    this.setCheckingContinuation(id, false);
  }

  private clearQueueStart(id: string, operationId: string): void {
    if (this.access.read().chats[id]?.queueStart?.operationId !== operationId) return;
    this.queueStartFences.delete(id);
    this.access.updateChat(id, (chat) => ({ ...chat, queueStart: undefined }));
    const interrupt = this.state.startInterrupts[id];
    if (interrupt?.start.operationId === operationId && interrupt.error) {
      const next = { ...this.state.startInterrupts };
      delete next[id];
      this.publish({ startInterrupts: next });
    }
  }

  private confirmQueueRelease(
    id: string,
    start: Extract<QueueStartJournal, { kind: "queueResume" }>,
  ): void {
    this.access.updateChat(id, (chat) =>
      chat.queueStart?.operationId === start.operationId
        ? { ...chat, queueStart: { ...start, releaseConfirmed: true } }
        : chat,
    );
  }

  private setQueueHold(id: string, hold: WorkspaceCommandState["queueHolds"][string] | null): void {
    const next = { ...this.state.queueHolds };
    if (hold) next[id] = hold;
    else delete next[id];
    this.publish({ queueHolds: next });
  }

  private setStartInterrupt(id: string, state: StartInterruptState): void {
    this.publish({ startInterrupts: { ...this.state.startInterrupts, [id]: state } });
  }

  private setCheckingContinuation(id: string, checking: boolean): void {
    const next = { ...this.state.checkingContinuations };
    if (checking) next[id] = true;
    else delete next[id];
    this.publish({ checkingContinuations: next });
  }

  private setPendingInputRemoval(key: string, state: PendingInputRemovalState | null): void {
    const next = { ...this.state.pendingInputRemovals };
    if (state) next[key] = state;
    else delete next[key];
    this.publish({ pendingInputRemovals: next });
  }

  private setChecking(id: string, checking: boolean): void {
    const next = { ...this.state.checking };
    if (checking) next[id] = true;
    else delete next[id];
    this.publish({ checking: next });
  }

  private setResuming(id: string, state: ChatResumeState | null): void {
    const next = { ...this.state.resuming };
    if (state) next[id] = state;
    else delete next[id];
    this.publish({ resuming: next });
  }

  private setStopping(id: string, state: WorkspaceStopState | null): void {
    const next = { ...this.state.stopping };
    if (state) next[id] = state;
    else delete next[id];
    this.publish({ stopping: next });
  }

  private publish(update: Partial<WorkspaceCommandState>): void {
    this.state = { ...this.state, ...update };
    this.changed(this.state);
  }
}

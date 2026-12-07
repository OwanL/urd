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
  ChatStopState,
  PendingInputRemovalState,
} from "../chat/ChatCommands.ts";
import type { MessageEditingAccess } from "../chat/message-editing/MessageEditingAccess.ts";
import type { ChatState, PromptDraft } from "../chat/ChatState.ts";
export type { PendingInputRemovalState } from "../chat/ChatCommands.ts";
import type {
  SubagentProviderConnectionIds,
  SubagentProviders,
} from "../providers/subagents/SubagentProviderSelection.ts";
import type { ContinuationReceipt } from "../sessions/inputs/Continuation.ts";
import { executionSettled, idleChatSelection, isRecord } from "../chat/ChatState.ts";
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
  readonly checking: Readonly<Record<string, boolean>>;
  readonly checkingContinuations: Readonly<Record<string, boolean>>;
  readonly pendingInputRemovals: Readonly<Record<string, PendingInputRemovalState>>;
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
  checking: {},
  checkingContinuations: {},
  pendingInputRemovals: {},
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
  private readonly continuationChecks = new Set<string>();
  private readonly continuationReceiptReads = new Map<string, AbortController>();
  private readonly stoppingRequests = new Set<string>();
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
      isStopping: (id) => !!this.state.stopping[id],
      hasPendingInputRemoval: (id) => this.hasPendingInputRemoval(id),
      isChecking: (id) => this.checks.has(id),
      isCheckingContinuation: (id) => this.continuationChecks.has(id),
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
      beginContinuationReceiptRead: (id, controller) => {
        if (controller) this.continuationReceiptReads.set(id, controller);
        this.continuationChecks.add(id);
        this.setCheckingContinuation(id, true);
      },
      endContinuationReceiptRead: (id) => {
        this.continuationChecks.delete(id);
        this.continuationReceiptReads.delete(id);
        this.setCheckingContinuation(id, false);
      },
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
    return this.promptQueue.enqueue(id, snapshot, selection, onJournaled, draft);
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
    if (this.state.closing.has(id)) return Promise.resolve();
    return this.submissions.continueSession(id, snapshot, canContinue, defaultSelection);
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

  async stop(id: string, snapshot: SessionSnapshot, stopId: string | undefined): Promise<void> {
    const executionId = snapshot.unsettledExecutionId;
    const expectedAction = snapshot.stopAction;
    if (!id || !executionId || !expectedAction || stopId || this.state.closing.has(id)) return;
    const requestKey = `${id}/${executionId}`;
    if (this.stoppingRequests.has(requestKey)) return;
    this.stoppingRequests.add(requestKey);
    const pending = { executionId, pending: true, observeAfter: nextSnapshotOrder(), error: null };
    this.setStopping(id, pending);
    try {
      const receipt = await this.client.stopExecution(id, executionId, expectedAction);
      if (
        receipt.executionId !== executionId ||
        (receipt.status !== "settled" &&
          (receipt.status !== "requested" ||
            receipt.action !== expectedAction ||
            (receipt.action === "interrupt" && !receipt.interruptId)))
      )
        throw new Error("Stop was not acknowledged.");
      if (this.state.stopping[id] === pending)
        this.setStopping(id, {
          ...pending,
          observeAfter: nextSnapshotOrder(),
          ...(receipt.interruptId ? { interruptId: receipt.interruptId } : {}),
        });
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
    } finally {
      this.stoppingRequests.delete(requestKey);
      this.refreshSnapshot();
    }
  }

  observeSnapshot(
    snapshot: SessionSnapshot,
    knownWhenRead: string | null,
    readOrder?: number,
  ): void {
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
    // A fresh read after acknowledgement may instead see a resume or a later interruption
    // in another window. The acknowledged checkpoint is no longer current in either case.
    const interruptionReplaced =
      stopping.interruptId &&
      !snapshot.stopRequested &&
      snapshot.interruptId !== stopping.interruptId;
    if (
      snapshot.unsettledExecutionId !== stopping.executionId ||
      snapshot.requiresRecovery ||
      interruptionDrained ||
      interruptionReplaced
    )
      this.setStopping(snapshot.sessionId, null);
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

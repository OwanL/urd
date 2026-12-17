import { RequestError } from "../http/RequestError.ts";
import { errorMessage, requestErrorDescription } from "../http/ErrorMessages.ts";
import { newUuid } from "../Uuid.ts";
import { applyReceipt, beginContinuation, idleChatSelection } from "../chat/ChatState.ts";
import type { LlmSelection } from "../providers/LlmSelection.ts";
import type { SessionClient } from "../sessions/SessionClient.ts";
import { pausedExecutionId, type SessionSnapshot } from "../sessions/SessionSnapshot.ts";
import type {
  ContinuationReceipt,
  ContinuationSubmission,
} from "../sessions/inputs/Continuation.ts";
import type { UserMessageReceipt } from "../sessions/inputs/UserMessageSubmission.ts";
import type { WorkspaceCommandAccess } from "./WorkspaceCommands.ts";

type SubmissionClient = Pick<
  SessionClient,
  "submitMessage" | "getMessageReceipt" | "continueSession" | "getContinuationReceipt"
>;
type SubmissionCoordinator = {
  executionSettingsSaving(id: string): boolean;
  isCompacting(id: string): boolean;
  isStopping(id: string): boolean;
  hasPendingInputRemoval(id: string): boolean;
  isChecking(id: string): boolean;
  isCheckingContinuation(id: string, operationId: string): boolean;
  beginReceiptRead(id: string, controller: AbortController | null): void;
  endReceiptRead(id: string): void;
  beginContinuationReceiptRead(
    id: string,
    operationId: string,
    controller: AbortController | null,
  ): void;
  acceptContinuation(id: string, operationId: string, receipt: ContinuationReceipt): void;
  endContinuationReceiptRead(id: string, operationId: string): void;
  refreshSnapshot(): void;
};

// The coordinator owns admission state, publication and receipt-read cancellation.
export class SubmissionCommands {
  private readonly client: SubmissionClient;
  private readonly access: WorkspaceCommandAccess;
  private readonly coordinator: SubmissionCoordinator;

  constructor(
    client: SubmissionClient,
    access: WorkspaceCommandAccess,
    coordinator: SubmissionCoordinator,
  ) {
    this.client = client;
    this.access = access;
    this.coordinator = coordinator;
  }

  async continueSession(
    id: string,
    snapshot: SessionSnapshot,
    canContinue: boolean,
    defaultSelection: LlmSelection | null,
    interrupt?: { operationId: string; interruptId: string },
  ): Promise<ContinuationReceipt | null> {
    const latest = this.access.read().chats[id];
    const pausedId = interrupt ? snapshot.unsettledExecutionId : pausedExecutionId(snapshot);
    const selection = pausedId
      ? snapshot.latestLlmSelection
      : idleChatSelection(latest, snapshot, defaultSelection);
    const expectedLastExecutionId = pausedId ?? snapshot.lastSettlement?.executionId;
    if (
      !canContinue ||
      this.coordinator.executionSettingsSaving(id) ||
      !this.access.canPersist() ||
      snapshot.sessionId !== id ||
      snapshot.canContinue !== true ||
      (snapshot.pauses?.some(({ reason }) => reason === "interrupted") && !interrupt) ||
      (snapshot.unsettledExecutionId !== null && !pausedId) ||
      snapshot.admissionFenced ||
      (snapshot.stopRequested && !interrupt) ||
      !expectedLastExecutionId ||
      !latest ||
      !selection ||
      latest.pending ||
      latest.pendingContinuation ||
      latest.messageEdit ||
      (!pausedId && latest.draftImages.length > 0) ||
      (latest.knownExecutionId && latest.knownExecutionId !== pausedId) ||
      (this.coordinator.isStopping(id) && !interrupt) ||
      this.coordinator.hasPendingInputRemoval(id) ||
      (!pausedId && this.coordinator.isCompacting(id))
    )
      return null;

    const original: ContinuationSubmission = {
      operationId: interrupt?.operationId ?? newUuid(),
      expectedHistoryRevision: snapshot.historyRevision,
      expectedLastExecutionId,
      expectedInterruptId: interrupt?.interruptId ?? null,
      resumePaused: pausedId !== null,
      llmSelection: structuredClone(selection),
    };
    if (
      !this.access.updateChat(
        id,
        (previous) => beginContinuation(previous, original),
        pausedId ? undefined : selection,
      )
    ) {
      this.access.updateChat(id, (previous) =>
        previous.pendingContinuation
          ? {
              ...previous,
              pendingContinuation: { ...previous.pendingContinuation, status: "uncertain" },
              error: "Continue was not dispatched because its journal could not be saved.",
            }
          : previous,
      );
      return null;
    }
    return this.retryOriginalContinuation(id);
  }

  checkReceipt(id: string): Promise<UserMessageReceipt | null> {
    return this.reconcile(id, false);
  }

  checkContinuationReceipt(id: string): Promise<ContinuationReceipt | null> {
    return this.reconcileContinuation(id, false);
  }

  retryOriginalContinuation(id: string): Promise<ContinuationReceipt | null> {
    return this.reconcileContinuation(id, true);
  }

  retryOriginalSubmission(id: string): Promise<UserMessageReceipt | null> {
    return this.reconcile(id, true);
  }

  private async reconcileContinuation(
    id: string,
    retry: boolean,
  ): Promise<ContinuationReceipt | null> {
    const original = this.access.read().chats[id]?.pendingContinuation?.original;
    if (
      !original ||
      this.coordinator.isCheckingContinuation(id, original.operationId) ||
      (retry && (!this.access.canPersist() || this.coordinator.executionSettingsSaving(id))) ||
      (!retry && document.hidden)
    )
      return null;

    const { operationId } = original;
    const controller = retry ? null : new AbortController();
    const current = () =>
      !controller?.signal.aborted &&
      this.access.read().chats[id]?.pendingContinuation?.original.operationId === operationId;
    const update = (status: "sending" | "uncertain" | null, error: string | null) =>
      this.access.updateChat(id, (chat) => ({
        ...chat,
        pendingContinuation: status ? { original, status } : null,
        error,
      }));
    this.coordinator.beginContinuationReceiptRead(id, operationId, controller);
    let conflict: RequestError | undefined;
    try {
      if (!current()) return null;
      if (retry && !update("sending", null))
        throw new Error("The original Continue could not be journaled; it was not dispatched.");
      let receipt: ContinuationReceipt | null;
      try {
        receipt = retry
          ? await this.client.continueSession(id, original)
          : await this.client.getContinuationReceipt(id, operationId, controller?.signal);
      } catch (cause) {
        // An exact retry may conflict after the original was already accepted.
        if (!retry || !(cause instanceof RequestError) || cause.status !== 409 || !current())
          throw cause;
        conflict = cause;
        receipt = await this.client.getContinuationReceipt(id, operationId);
      }
      if (!current()) return null;
      if (receipt) this.coordinator.acceptContinuation(id, operationId, receipt);
      else if (conflict)
        update(null, `Continue was rejected: ${requestErrorDescription(conflict)}`);
      else update("uncertain", "No receipt found. Continue remains uncertain.");
      return receipt;
    } catch (cause) {
      if (current())
        update(
          "uncertain",
          conflict ? `Continue outcome is uncertain: ${errorMessage(cause)}` : errorMessage(cause),
        );
      return null;
    } finally {
      this.coordinator.endContinuationReceiptRead(id, operationId);
      this.coordinator.refreshSnapshot();
    }
  }

  private async reconcile(id: string, retry: boolean): Promise<UserMessageReceipt | null> {
    const pending = this.access.read().chats[id]?.pending;
    if (
      !pending ||
      this.coordinator.isChecking(id) ||
      (retry && (!this.access.canPersist() || this.coordinator.executionSettingsSaving(id))) ||
      (!retry && document.hidden)
    )
      return null;

    const controller = retry ? null : new AbortController();
    const { original } = pending;
    const { submissionId } = original;
    const current = () =>
      !controller?.signal.aborted &&
      this.access.read().chats[id]?.pending?.original.submissionId === submissionId;
    const update = (status: "sending" | "uncertain", error: string | null) =>
      this.access.updateChat(id, (chat) => ({ ...chat, pending: { ...pending, status }, error }));
    const accept = (receipt: UserMessageReceipt) => {
      if (!current()) return null;
      this.access.updateChat(id, (chat) => applyReceipt(chat, id, receipt));
      return receipt;
    };
    this.coordinator.beginReceiptRead(id, controller);
    try {
      if (!current()) return null;
      if (retry && !update("sending", null))
        throw new Error("The original Send could not be journaled; it was not dispatched.");
      const receipt = retry
        ? await this.client.submitMessage(id, original)
        : await this.client.getMessageReceipt(id, original.submissionId, controller?.signal);
      if (receipt === null) throw new Error("No receipt found. Send remains uncertain.");
      return accept(receipt);
    } catch (cause) {
      if (!current()) return null;
      if (retry && cause instanceof RequestError && cause.status === 400) {
        try {
          const receipt = await this.client.getMessageReceipt(id, original.submissionId);
          if (receipt) return accept(receipt);
        } catch {
          // A failed receipt read cannot establish whether the submission was admitted.
        }
      }
      if (current()) update("uncertain", errorMessage(cause));
      return null;
    } finally {
      this.coordinator.endReceiptRead(id);
      this.coordinator.refreshSnapshot();
    }
  }
}

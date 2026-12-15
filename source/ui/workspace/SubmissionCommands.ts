import { RequestError } from "../http/RequestError.ts";
import { errorMessage, requestErrorDescription } from "../http/ErrorMessages.ts";
import { newUuid } from "../Uuid.ts";
import {
  applyContinuationReceipt,
  applyReceipt,
  beginContinuation,
  idleChatSelection,
} from "../chat/ChatState.ts";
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

    const controller = retry ? null : new AbortController();
    this.coordinator.beginContinuationReceiptRead(id, original.operationId, controller);
    try {
      if (
        retry &&
        !this.access.updateChat(id, (previous) =>
          previous.pendingContinuation?.original.operationId === original.operationId
            ? {
                ...previous,
                pendingContinuation: { ...previous.pendingContinuation, status: "sending" },
                error: null,
              }
            : previous,
        )
      )
        throw new Error("The original Continue could not be journaled; it was not dispatched.");
      const receipt = retry
        ? await this.client.continueSession(id, original)
        : await this.client.getContinuationReceipt(id, original.operationId, controller?.signal);
      if (receipt === null) throw new Error("No receipt found. Continue remains uncertain.");
      this.resolveContinuation(id, original, receipt);
      return receipt;
    } catch (cause) {
      if (
        controller?.signal.aborted ||
        this.access.read().chats[id]?.pendingContinuation?.original.operationId !==
          original.operationId
      )
        return null;
      if (retry && cause instanceof RequestError && cause.status === 409)
        return await this.resolveContinuationConflict(id, original, cause);
      this.markContinuationUncertain(id, original, errorMessage(cause));
      return null;
    } finally {
      this.coordinator.endContinuationReceiptRead(id, original.operationId);
      this.coordinator.refreshSnapshot();
    }
  }

  private async resolveContinuationConflict(
    id: string,
    original: ContinuationSubmission,
    conflict: RequestError,
  ): Promise<ContinuationReceipt | null> {
    try {
      const receipt = await this.client.getContinuationReceipt(id, original.operationId);
      if (receipt) {
        this.resolveContinuation(id, original, receipt);
        return receipt;
      }
      this.access.updateChat(id, (previous) =>
        previous.pendingContinuation?.original.operationId === original.operationId
          ? {
              ...previous,
              pendingContinuation: null,
              error: `Continue was rejected: ${requestErrorDescription(conflict)}`,
            }
          : previous,
      );
    } catch (cause) {
      this.markContinuationUncertain(
        id,
        original,
        `Continue outcome is uncertain: ${errorMessage(cause)}`,
      );
    }
    return null;
  }

  private resolveContinuation(
    id: string,
    original: ContinuationSubmission,
    receipt: ContinuationReceipt,
  ): void {
    this.access.updateChat(id, (previous) =>
      previous.pendingContinuation?.original.operationId === original.operationId
        ? applyContinuationReceipt(previous, id, receipt)
        : previous,
    );
  }

  private markContinuationUncertain(
    id: string,
    original: ContinuationSubmission,
    error: string,
  ): void {
    this.access.updateChat(id, (previous) =>
      previous.pendingContinuation?.original.operationId === original.operationId
        ? {
            ...previous,
            pendingContinuation: { ...previous.pendingContinuation, status: "uncertain" },
            error,
          }
        : previous,
    );
  }

  private applyMessageReceipt(id: string, submissionId: string, receipt: UserMessageReceipt): void {
    this.access.updateChat(id, (previous) =>
      previous.pending?.original.submissionId === submissionId
        ? applyReceipt(previous, id, receipt)
        : previous,
    );
  }

  private async reconcile(id: string, retry: boolean): Promise<UserMessageReceipt | null> {
    const original = this.access.read().chats[id]?.pending?.original;
    if (
      !original ||
      this.coordinator.isChecking(id) ||
      (retry && (!this.access.canPersist() || this.coordinator.executionSettingsSaving(id))) ||
      (!retry && document.hidden)
    )
      return null;

    const controller = retry ? null : new AbortController();
    this.coordinator.beginReceiptRead(id, controller);
    try {
      if (
        retry &&
        !this.access.updateChat(id, (previous) =>
          previous.pending
            ? { ...previous, pending: { ...previous.pending, status: "sending" }, error: null }
            : previous,
        )
      )
        throw new Error("The original Send could not be journaled; it was not dispatched.");
      const receipt = retry
        ? await this.client.submitMessage(id, original)
        : await this.client.getMessageReceipt(id, original.submissionId, controller?.signal);
      if (receipt === null) throw new Error("No receipt found. Send remains uncertain.");
      this.applyMessageReceipt(id, original.submissionId, receipt);
      return receipt;
    } catch (cause) {
      if (controller?.signal.aborted) return null;
      if (retry && cause instanceof RequestError && cause.status === 400) {
        try {
          const receipt = await this.client.getMessageReceipt(id, original.submissionId);
          if (receipt) {
            this.applyMessageReceipt(id, original.submissionId, receipt);
            return receipt;
          }
        } catch {
          // A failed receipt read cannot establish whether the submission was admitted.
        }
      }
      this.access.updateChat(id, (previous) =>
        previous.pending?.original.submissionId === original.submissionId
          ? {
              ...previous,
              pending: { ...previous.pending, status: "uncertain" },
              error: errorMessage(cause),
            }
          : previous,
      );
      return null;
    } finally {
      this.coordinator.endReceiptRead(id);
      this.coordinator.refreshSnapshot();
    }
  }
}

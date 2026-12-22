import { RequestError } from "../../http/RequestError.ts";
import { errorMessage, requestErrorDescription } from "../../http/ErrorMessages.ts";
import { newUuid } from "../../Uuid.ts";
import { applyReceipt, beginContinuation, idleChatSelection } from "../../chat/ChatState.ts";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import { pausedExecutionId, type SessionSnapshot } from "../../sessions/SessionSnapshot.ts";
import type {
  ContinuationReceipt,
  ContinuationSubmission,
} from "../../sessions/inputs/Continuation.ts";
import type { UserMessageReceipt } from "../../sessions/inputs/UserMessageSubmission.ts";
import type { ReceiptOperation, ReceiptRequests } from "./ReceiptRequests.ts";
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
  receipts: ReceiptRequests;
  acceptContinuation(id: string, operationId: string, receipt: ContinuationReceipt): void;
  clearUnadmittedResume(id: string, operationId: string): void;
  refreshSnapshot(): void;
};

// A retry posts the saved operation. Checking a receipt never creates a new one.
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
    return this.reconcileContinuation(id, "submit");
  }

  async reconcileContinuation(
    id: string,
    operation: ReceiptOperation,
  ): Promise<ContinuationReceipt | null> {
    const checking = operation === "check";
    const original = this.access.read().chats[id]?.pendingContinuation?.original;
    if (
      !original ||
      (!checking && (!this.access.canPersist() || this.coordinator.executionSettingsSaving(id)))
    )
      return null;

    const { operationId } = original;
    const request = this.coordinator.receipts.begin(id, "continuation", operationId, operation);
    if (!request) return null;
    const current = () =>
      !request.signal?.aborted &&
      this.access.read().chats[id]?.pendingContinuation?.original.operationId === operationId;
    const update = (status: "sending" | "uncertain" | null, error: string | null) =>
      this.access.updateChat(id, (chat) => ({
        ...chat,
        pendingContinuation: status ? { original, status } : null,
        error,
      }));
    let conflict: RequestError | undefined;
    try {
      if (!current()) return null;
      if (operation === "retry" && !update("sending", null))
        throw new Error("The original Continue could not be journaled; it was not dispatched.");
      let receipt: ContinuationReceipt | null;
      try {
        receipt = checking
          ? await this.client.getContinuationReceipt(id, operationId, request.signal)
          : await this.client.continueSession(id, original);
      } catch (cause) {
        // An exact retry may conflict after the original was already accepted.
        if (checking || !(cause instanceof RequestError) || cause.status !== 409 || !current())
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
      request.finish();
      this.coordinator.clearUnadmittedResume(id, operationId);
      this.coordinator.refreshSnapshot();
    }
  }

  async reconcileMessage(
    id: string,
    operation: "check" | "retry",
  ): Promise<UserMessageReceipt | null> {
    const retry = operation === "retry";
    const pending = this.access.read().chats[id]?.pending;
    if (
      !pending ||
      (retry && (!this.access.canPersist() || this.coordinator.executionSettingsSaving(id)))
    )
      return null;

    const { original } = pending;
    const { submissionId } = original;
    const request = this.coordinator.receipts.begin(id, "message", submissionId, operation);
    if (!request) return null;
    const current = () =>
      !request.signal?.aborted &&
      this.access.read().chats[id]?.pending?.original.submissionId === submissionId;
    const update = (status: "sending" | "uncertain", error: string | null) =>
      this.access.updateChat(id, (chat) => ({ ...chat, pending: { ...pending, status }, error }));
    const accept = (receipt: UserMessageReceipt) => {
      if (!current()) return null;
      this.access.updateChat(id, (chat) => applyReceipt(chat, id, receipt));
      return receipt;
    };
    try {
      if (!current()) return null;
      if (retry && !update("sending", null))
        throw new Error("The original Send could not be journaled; it was not dispatched.");
      const receipt = retry
        ? await this.client.submitMessage(id, original)
        : await this.client.getMessageReceipt(id, original.submissionId, request.signal);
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
      request.finish();
      this.coordinator.refreshSnapshot();
    }
  }
}

import {
  applyPromptQueueReceipt,
  beginPromptEnqueue,
  capturePromptDraft,
  usesSavedMessageSelection,
  type PromptDraft,
} from "../chat/ChatState.ts";
import { canEnqueuePrompt } from "../chat/ChatStatus.ts";
import { errorMessage, requestErrorDescription } from "../http/ErrorMessages.ts";
import { RequestError } from "../http/RequestError.ts";
import type { LlmSelection } from "../providers/LlmSelection.ts";
import type { SessionClient } from "../sessions/SessionClient.ts";
import type { SessionSnapshot } from "../sessions/SessionSnapshot.ts";
import { newUuid } from "../Uuid.ts";
import type { WorkspaceCommandAccess } from "./WorkspaceCommands.ts";

export type PromptQueueClient = Pick<SessionClient, "enqueuePrompt" | "getPromptQueueReceipt">;

// Queue acceptance is independent of any legacy Send/Continue journal and of execution admission.
export class PromptQueueCommands {
  private readonly client: PromptQueueClient;
  private readonly access: WorkspaceCommandAccess;
  private readonly refreshSession: () => void;
  private readonly requests = new Map<string, AbortController | null>();
  private readonly retireStart: (id: string, operationId: string) => void;

  constructor(
    client: PromptQueueClient,
    access: WorkspaceCommandAccess,
    refreshSession: () => void,
    retireStart: (id: string, operationId: string) => void,
  ) {
    this.client = client;
    this.access = access;
    this.refreshSession = refreshSession;
    this.retireStart = retireStart;
  }

  enqueue(
    id: string,
    snapshot: SessionSnapshot,
    selection: LlmSelection,
    onJournaled: (submissionId: string) => void,
    captured: PromptDraft | undefined,
    startsWork: boolean,
  ) {
    const chat = this.access.read().chats[id];
    if (snapshot.sessionId !== id || !this.access.canPersist() || !chat)
      return Promise.resolve(null);
    const draft = captured ?? capturePromptDraft(chat);
    if (!canEnqueuePrompt(chat, snapshot, selection, draft)) return Promise.resolve(null);

    const original = {
      submissionId: newUuid(),
      expectedHistoryRevision: snapshot.historyRevision,
      text: draft.text,
      ...(draft.imageIds.length ? { imageIds: draft.imageIds } : {}),
      llmSelection: selection,
    };
    const rememberSelection =
      !chat.pending &&
      !chat.pendingContinuation &&
      !usesSavedMessageSelection(snapshot, Boolean(snapshot.unsettledExecutionId));
    if (
      !this.access.updateChat(
        id,
        (previous) => {
          const next = beginPromptEnqueue(previous, original, draft);
          return startsWork && !previous.queueStart
            ? { ...next, queueStart: { kind: "queue", operationId: original.submissionId } }
            : next;
        },
        rememberSelection ? selection : undefined,
      )
    ) {
      this.access.updateChat(id, (previous) => ({
        ...previous,
        pendingPrompt: undefined,
        queueStart:
          previous.queueStart?.operationId === original.submissionId
            ? undefined
            : previous.queueStart,
        promptQueueError: "The queue journal could not be saved. The message was not sent.",
      }));
      return Promise.resolve(null);
    }
    onJournaled(original.submissionId);
    return this.reconcile(id, "enqueue");
  }

  async reconcile(id: string, operation: "enqueue" | "check" | "retry") {
    const journal = this.access.read().chats[id]?.pendingPrompt;
    const original = journal?.original;
    const checking = operation === "check";
    if (
      !original ||
      this.requests.has(id) ||
      !this.access.canPersist() ||
      (checking && (document.hidden || journal.status !== "uncertain"))
    )
      return null;

    const controller = checking ? new AbortController() : null;
    const current = () =>
      this.access.read().chats[id]?.pendingPrompt?.original.submissionId === original.submissionId;
    this.requests.set(id, controller);
    try {
      if (
        operation === "retry" &&
        !this.access.updateChat(id, (previous) => ({
          ...previous,
          pendingPrompt: { ...journal, status: "sending" },
          promptQueueError: undefined,
        }))
      )
        throw new Error("The retry was not sent because its journal could not be saved.");
      const receipt = checking
        ? await this.client.getPromptQueueReceipt(id, original.submissionId, controller?.signal)
        : await this.client.enqueuePrompt(id, original);
      if (controller?.signal.aborted || !current()) return null;
      if (!receipt) throw new Error("No queue receipt found.");
      const saved = this.access.updateChat(id, (chat) =>
        applyPromptQueueReceipt(chat, id, receipt),
      );
      if (receipt.status === "removed") this.retireStart(id, original.submissionId);
      return saved ? receipt : null;
    } catch (cause) {
      if (controller?.signal.aborted || !current()) return null;
      const refused =
        operation === "enqueue" && cause instanceof RequestError && cause.status === 400;
      this.access.updateChat(id, (previous) => ({
        ...previous,
        pendingPrompt: refused ? undefined : { ...journal, status: "uncertain" },
        promptQueueError: refused
          ? `Message not queued: ${requestErrorDescription(cause)}`
          : errorMessage(cause),
      }));
      if (refused) this.retireStart(id, original.submissionId);
      return null;
    } finally {
      this.requests.delete(id);
      this.refreshSession();
    }
  }

  abortReads() {
    for (const controller of this.requests.values()) controller?.abort();
  }
}

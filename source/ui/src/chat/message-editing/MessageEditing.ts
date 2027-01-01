import { RequestError } from "../../http/RequestError.ts";
import { newUuid } from "../../Uuid.ts";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import type {
  MessageEditReceipt,
  MessageEditSubmission,
} from "../../sessions/inputs/MessageEdit.ts";
import type {
  MessageContentCursor,
  MessageContentPage,
  TranscriptEntryRef,
  TranscriptTextFacts,
  UserImage,
} from "../../sessions/transcript/Messages.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { MessageEditingAccess } from "./MessageEditingAccess.ts";
import type {
  ReceiptOperation,
  ReceiptRequests,
} from "../../workspace/commands/ReceiptRequests.ts";
import { submissionTextError } from "../../sessions/inputs/UserMessageSubmission.ts";
import { isUserImage } from "../ChatState.ts";
import { maxUserImages } from "../user-images/ImagePaste.ts";

const journalError = "Could not send the edit because the request could not be saved locally.";

export type MessageEditClient = Pick<
  SessionClient,
  "getMessageContent" | "editMessage" | "getMessageEditReceipt"
>;

// Owns inline drafts and their submission journals independently of transcript row lifetimes.
export class MessageEditing {
  // Keep only the last complete original for reopening after Cancel, never draft text.
  private lastRead?: { id: string; facts: TranscriptTextFacts; text: string };
  private readonly reads = new Map<string, AbortController>();
  private readonly accepted = new WeakSet<MessageEditSubmission>();
  private readonly receipts: ReceiptRequests;
  private readonly client: MessageEditClient;
  private readonly access: MessageEditingAccess;
  private readonly refresh: () => void;

  constructor(
    client: MessageEditClient,
    access: MessageEditingAccess,
    receipts: ReceiptRequests,
    refresh: () => void,
  ) {
    this.receipts = receipts;
    this.client = client;
    this.access = access;
    this.refresh = refresh;
  }

  async open(
    id: string,
    target: TranscriptEntryRef,
    facts: TranscriptTextFacts | undefined,
    images: readonly UserImage[] = [],
  ): Promise<void> {
    const chat = this.access.read().chats[id];
    if (
      !chat ||
      chat.pending ||
      chat.pendingContinuation ||
      chat.messageEdit ||
      target.kind !== "user" ||
      !this.access.canPersist()
    )
      return;
    const last = this.lastRead;
    const original =
      facts?.isClosed &&
      last?.id === id &&
      sameCursor(last.facts.from, facts.from) &&
      sameCursor(last.facts.availableThrough, facts.availableThrough) &&
      facts.from.message.executionId === target.executionId &&
      facts.from.message.messageId === target.entryId &&
      facts.from.message.historyRevision === target.historyRevision
        ? last.text
        : undefined;
    if (
      !this.access.updateChat(id, (previous) => ({
        ...previous,
        messageEdit: {
          target,
          text: original ?? "",
          images: [...images],
          status: facts && original === undefined ? "loading" : "editing",
          error: null,
        },
      }))
    )
      return;
    if (!facts || original !== undefined) return;
    const controller = new AbortController();
    this.reads.set(id, controller);
    try {
      let cursor = facts.from;
      const pieces: string[] = [];
      let page: MessageContentPage;
      do {
        page = await this.client.getMessageContent(id, cursor, controller.signal, "edit");
        controller.signal.throwIfAborted();
        if (!sameCursor(page.from, cursor)) throw new Error("Message cursor did not match.");
        pieces.push(page.text);
        if (
          page.hasMore &&
          page.next.segmentIndex === cursor.segmentIndex &&
          page.next.utf8Offset === cursor.utf8Offset
        )
          throw new Error("Message content did not advance.");
        cursor = page.next;
      } while (page.hasMore);
      const text = pieces.join("");
      if (
        text.length <= 64 * 1024 &&
        facts.isClosed &&
        facts.from.message.role === "user" &&
        facts.from.segmentIndex === 0 &&
        facts.from.utf8Offset === 0 &&
        page.isClosed &&
        sameCursor(page.next, facts.availableThrough) &&
        sameCursor(page.availableThrough, facts.availableThrough)
      )
        this.lastRead = { id, facts, text };
      this.access.updateChat(id, (previous) =>
        previous.messageEdit?.target === target
          ? {
              ...previous,
              messageEdit: {
                ...previous.messageEdit,
                text,
                status: "editing",
                error: null,
              },
            }
          : previous,
      );
    } catch (cause) {
      if (controller.signal.aborted) return;
      this.access.updateChat(id, (previous) =>
        previous.messageEdit?.target === target
          ? {
              ...previous,
              messageEdit: {
                ...previous.messageEdit,
                error: description(cause) || "Could not load the message.",
              },
            }
          : previous,
      );
    } finally {
      if (this.reads.get(id) === controller) this.reads.delete(id);
    }
  }

  change(id: string, text: string): void {
    this.access.updateChat(id, (chat) =>
      chat.messageEdit?.status === "editing"
        ? {
            ...chat,
            messageEdit: { ...chat.messageEdit, text, error: null },
          }
        : chat,
    );
  }

  appendImage(id: string, target: TranscriptEntryRef, image: UserImage): boolean {
    if (!isUserImage(image)) return false;
    let changed = false;
    this.access.updateChat(id, (chat) => {
      const edit = chat.messageEdit;
      if (
        edit?.target !== target ||
        edit.status !== "editing" ||
        edit.images?.some((item) => item.imageId === image.imageId)
      )
        return chat;
      changed = true;
      return {
        ...chat,
        messageEdit: { ...edit, images: [...(edit.images ?? []), image], error: null },
      };
    });
    return changed;
  }

  removeImage(id: string, target: TranscriptEntryRef, imageId: string): boolean {
    let changed = false;
    this.access.updateChat(id, (chat) => {
      const edit = chat.messageEdit;
      if (
        edit?.target !== target ||
        edit.status !== "editing" ||
        !edit.images?.some((image) => image.imageId === imageId)
      )
        return chat;
      changed = true;
      return {
        ...chat,
        messageEdit: {
          ...edit,
          images: edit.images.filter((image) => image.imageId !== imageId),
          error: null,
        },
      };
    });
    return changed;
  }

  cancel(id: string): void {
    this.reads.get(id)?.abort();
    this.access.updateChat(id, (chat) =>
      chat.messageEdit?.submission ? chat : { ...chat, messageEdit: undefined },
    );
  }

  async save(id: string, selection: LlmSelection | null): Promise<void> {
    const chat = this.access.read().chats[id];
    const edit = chat?.messageEdit;
    if (
      !edit ||
      edit.status !== "editing" ||
      (!edit.text.trim() && !edit.images?.length) ||
      (edit.images?.length ?? 0) > maxUserImages ||
      submissionTextError(edit.text) ||
      !selection ||
      (selection.supportsImages === false && !!edit.images?.length) ||
      chat.pending ||
      chat.pendingContinuation ||
      !this.access.canPersist()
    )
      return;
    const original: MessageEditSubmission = {
      operationId: newUuid(),
      message: {
        executionId: edit.target.executionId,
        messageId: edit.target.entryId,
        role: "user",
        historyRevision: edit.target.historyRevision,
      },
      text: edit.text,
      imageIds: (edit.images ?? []).map((image) => image.imageId),
      llmSelection: structuredClone(selection),
    };
    if (
      !this.access.updateChat(id, (previous) => ({
        ...previous,
        messageEdit: { ...edit, submission: original, status: "saving", error: null },
      }))
    ) {
      this.access.updateChat(id, (previous) => ({
        ...previous,
        messageEdit: {
          ...edit,
          error: journalError,
        },
      }));
      return;
    }
    await this.reconcile(id, "submit");
  }

  async reconcile(id: string, operation: ReceiptOperation = "check"): Promise<void> {
    const checking = operation === "check";
    const edit = this.access.read().chats[id]?.messageEdit;
    const original = edit?.submission;
    if (!original || (!checking && !this.access.canPersist())) return;
    const request = this.receipts.begin(id, "edit", original.operationId, operation);
    if (!request) return;
    try {
      if (
        operation === "retry" &&
        !this.access.updateChat(id, (chat) => ({
          ...chat,
          messageEdit: { ...edit, status: "saving", error: null },
        }))
      )
        throw new Error(journalError);
      const receipt = checking
        ? await this.client.getMessageEditReceipt(id, original.operationId, request.signal)
        : await this.client.editMessage(id, original);
      if (request.signal?.aborted) return;
      if (receipt === null) throw new Error("No receipt found. The edit is still unconfirmed.");
      this.applyReceipt(id, original, receipt);
    } catch (cause) {
      if (request.signal?.aborted) return;
      const rejected = cause instanceof RequestError && [400, 404, 409].includes(cause.status);
      this.access.updateChat(id, (chat) =>
        chat.messageEdit?.submission?.operationId === original.operationId
          ? {
              ...chat,
              messageEdit: {
                ...chat.messageEdit,
                submission: rejected ? undefined : original,
                status: rejected ? "editing" : "uncertain",
                error: rejected
                  ? "The edit was rejected. Review the conversation before trying again."
                  : description(cause),
              },
            }
          : chat,
      );
    } finally {
      request.finish();
      this.refresh();
    }
  }

  wasAccepted(submission: MessageEditSubmission): boolean {
    return this.accepted.has(submission);
  }

  private applyReceipt(
    id: string,
    original: MessageEditSubmission,
    receipt: MessageEditReceipt,
  ): void {
    if (
      receipt.sessionId !== id ||
      receipt.operationId !== original.operationId ||
      receipt.historyRevision !== original.message.historyRevision + 1 ||
      !receipt.executionId
    )
      throw new Error("Edit receipt does not match the original request.");
    this.access.updateChat(id, (chat) => {
      if (chat.messageEdit?.submission?.operationId !== original.operationId) return chat;
      this.accepted.add(original);
      return {
        ...chat,
        messageEdit: undefined,
        knownExecutionId: receipt.executionId,
        error: null,
      };
    });
  }
}

function sameCursor(left: MessageContentCursor, right: MessageContentCursor): boolean {
  return (
    left.segmentIndex === right.segmentIndex &&
    left.utf8Offset === right.utf8Offset &&
    left.message.executionId === right.message.executionId &&
    left.message.messageId === right.message.messageId &&
    left.message.role === right.message.role &&
    left.message.historyRevision === right.message.historyRevision
  );
}

function description(cause: unknown): string {
  return cause instanceof Error ? cause.message : String(cause);
}

import { matchMessageReceipt, messageRefusalError } from "../chat/ChatState.ts";
import { maxUserImages } from "../chat/user-images/ImagePaste.ts";
import { errorMessage, requestErrorDescription } from "../http/ErrorMessages.ts";
import { RequestError } from "../http/RequestError.ts";
import type { LlmSelection } from "../providers/LlmSelection.ts";
import type { SubagentProviderConnectionIds } from "../providers/subagents/SubagentProviderSelection.ts";
import type { SessionClient } from "../sessions/SessionClient.ts";
import type { SessionPreparation } from "../sessions/SessionPreparation.ts";
import {
  submissionTextError,
  type UserMessageReceipt,
} from "../sessions/inputs/UserMessageSubmission.ts";
import type { UserImage } from "../sessions/transcript/Messages.ts";
import { newUuid } from "../Uuid.ts";
import {
  decodeNewChat,
  emptyNewChat,
  type FirstSendAttempt,
  type NewChatState,
} from "./NewChatState.ts";

export type NewChatSendStatus = {
  kind: "idle" | "pending" | "unknown" | "refused" | "closed";
  message?: string;
};

export interface NewChatDraftView {
  state: NewChatState;
  status: NewChatSendStatus;
  storageIssue: string | null;
}

type FirstSendClient = Pick<
  SessionClient,
  | "prepareSession"
  | "getSessionPreparation"
  | "getSnapshot"
  | "setWorkingDirectory"
  | "getSubagentProviders"
  | "setSubagentProviders"
  | "submitMessage"
  | "getMessageReceipt"
>;

interface DraftImages {
  read(id: string): Promise<Blob | undefined>;
  upload(sessionId: string, id: string, blob: Blob, signal: AbortSignal): Promise<UserImage>;
  remove(ids: readonly string[]): Promise<void>;
}

interface NewChatAccess {
  storage(): Storage;
  images: DraftImages;
  changed(view: NewChatDraftView): void;
  promote(receipt: UserMessageReceipt, selection: LlmSelection): boolean;
}

const storageKey = "urd.new-chat.v1";

// Owns the untabbed draft and the exact first-Send journal across navigation and reloads.
export class NewChatDraft {
  private state = emptyNewChat();
  private status: NewChatSendStatus = { kind: "idle" };
  private storageIssue: string | null = null;
  private storageReadFailed = false;
  private running = false;
  private readonly client: FirstSendClient;
  private readonly access: NewChatAccess;

  constructor(client: FirstSendClient, access: NewChatAccess) {
    this.client = client;
    this.access = access;
    this.load();
  }

  get view(): NewChatDraftView {
    return { state: this.state, status: this.status, storageIssue: this.storageIssue };
  }

  get editable(): boolean {
    return !this.running && !this.state.attempt && !this.storageReadFailed;
  }

  hidesSession = (id: string): boolean => this.state.preparation?.sessionId === id;

  editText(text: string): void {
    if (this.editable && text !== this.state.text)
      this.save({ ...this.state, text, textVersion: this.state.textVersion + 1 }, true);
  }

  selectModel(selection: LlmSelection): boolean {
    return this.editable && this.save({ ...this.state, selection }, true);
  }

  selectDirectory(workingDirectory: string): boolean {
    return this.editable && this.save({ ...this.state, workingDirectory }, true);
  }

  selectProviders(connectionIds: SubagentProviderConnectionIds): void {
    if (this.editable) this.save({ ...this.state, connectionIds }, true);
  }

  addImage(id: string): boolean {
    if (!this.editable || this.state.imageIds.length >= maxUserImages) return false;
    this.save({ ...this.state, imageIds: [...this.state.imageIds, id] }, true);
    return true;
  }

  removeImage(id: string): void {
    if (!this.editable || !this.state.imageIds.includes(id)) return;
    this.save({ ...this.state, imageIds: this.state.imageIds.filter((image) => image !== id) });
  }

  retryStorage(): void {
    if (this.storageReadFailed) {
      this.load();
      this.publish();
    } else if (this.storageIssue) this.save(this.state);
  }

  async send(selection: LlmSelection, settings: SessionPreparation): Promise<void> {
    const { text, textVersion, imageIds } = this.state;
    if (
      !this.editable ||
      this.storageIssue ||
      (!text.trim() && !imageIds.length) ||
      (imageIds.length > 0 && !selection.supportsImages) ||
      submissionTextError(text)
    )
      return;
    const frozenSettings = structuredClone(settings);
    const preparation = this.state.preparation ?? {
      sessionId: newUuid(),
      original: frozenSettings,
      confirmed: false,
    };
    const attempt: FirstSendAttempt = {
      original: {
        submissionId: newUuid(),
        expectedHistoryRevision: 0,
        text,
        ...(imageIds.length ? { imageIds: [...imageIds] } : {}),
        llmSelection: structuredClone(selection),
      },
      textVersion,
      settings: frozenSettings,
      phase: "preparing",
    };
    if (this.save({ ...this.state, preparation, attempt })) await this.run("send");
  }

  check(): Promise<void> {
    return this.run("check");
  }

  retry(): Promise<void> {
    return this.run("retry");
  }

  keepDraft(): void {
    if (this.running || this.status.kind !== "closed") return;
    const previous = this.status;
    this.status = { kind: "idle" };
    if (!this.save({ ...this.state, preparation: null, attempt: null })) {
      this.status = previous;
      this.publish();
    }
  }

  private async run(action: "send" | "check" | "retry"): Promise<void> {
    const { attempt, preparation } = this.state;
    if (
      !attempt ||
      !preparation ||
      this.running ||
      this.storageIssue ||
      this.status.kind === "closed"
    )
      return;
    const { sessionId } = preparation;
    this.running = true;
    this.setStatus({
      kind: "pending",
      message: action === "check" ? "Checking first Send…" : "Starting chat…",
    });
    try {
      const observed =
        action !== "send" || preparation.confirmed
          ? await this.client.getSessionPreparation(sessionId, AbortSignal.timeout(10_000))
          : null;
      if (observed && (attempt.phase === "submitting" || observed.status === "visible")) {
        const receipt = await this.client.getMessageReceipt(
          sessionId,
          attempt.original.submissionId,
          AbortSignal.timeout(10_000),
        );
        if (receipt !== null) {
          this.resolve(sessionId, attempt, receipt);
          return;
        }
      }
      if (observed?.status === "visible")
        throw new Error("The chat opened, but this Send could not be confirmed.");
      if (!observed && (attempt.phase === "submitting" || preparation.confirmed))
        throw new Error("The previously prepared chat could not be found.");
      if (action === "check") {
        this.setStatus({
          kind: "unknown",
          message: "First Send is unconfirmed. Retry the original Send.",
        });
        return;
      }
      if (attempt.phase === "submitting") {
        await this.submit(sessionId, attempt, false);
        return;
      }
      await this.prepareAndSubmit(attempt, preparation, observed !== null);
    } catch (cause) {
      if (cause instanceof RequestError && cause.status === 410) {
        this.setStatus({
          kind: "closed",
          message:
            attempt.phase === "submitting"
              ? "The prepared chat was closed. Its first Send outcome can no longer be checked."
              : "The prepared chat was closed before the first Send.",
        });
      } else {
        this.setStatus({
          kind: "unknown",
          message: `First Send could not be confirmed: ${errorMessage(cause)}`,
        });
      }
    } finally {
      this.running = false;
      this.publish();
    }
  }

  private async prepareAndSubmit(
    attempt: FirstSendAttempt,
    preparation: NonNullable<NewChatState["preparation"]>,
    alreadyPrepared: boolean,
  ): Promise<void> {
    const { sessionId } = preparation;
    try {
      const images = await Promise.all(
        (attempt.original.imageIds ?? []).map(async (id) => {
          const blob = await this.access.images.read(id);
          return { id, blob };
        }),
      );
      if (images.some(({ blob }) => !blob)) {
        this.reject(
          "An attachment is missing. Remove it and paste the image again.",
          alreadyPrepared,
        );
        return;
      }
      if (!alreadyPrepared || !preparation.confirmed) {
        try {
          const receipt = await this.client.prepareSession(sessionId, preparation.original);
          if (receipt.status === "visible")
            throw new Error("The prepared chat is already visible.");
        } catch (cause) {
          if (!(cause instanceof RequestError) || cause.status !== 409) throw cause;
          this.reject("The chat preparation identity was rejected. The draft was kept.", false);
          return;
        }
      }
      if (!this.save({ ...this.state, preparation: { ...preparation, confirmed: true } }))
        throw new Error("Chat preparation could not be saved locally. No Send was dispatched.");
      if (
        preparation.confirmed ||
        preparation.original.workingDirectory !== attempt.settings.workingDirectory ||
        !sameProviders(preparation.original.connectionIds, attempt.settings.connectionIds)
      )
        await this.applySettings(sessionId, attempt.settings);
      for (const { id, blob } of images)
        await this.access.images.upload(sessionId, id, blob!, AbortSignal.timeout(30_000));
    } catch (cause) {
      if (cause instanceof RequestError && [400, 413, 415, 422].includes(cause.status)) {
        this.reject(
          `First Send was rejected: ${requestErrorDescription(cause)}`,
          this.state.preparation?.confirmed === true,
        );
        return;
      }
      throw cause;
    }
    const submitting = { ...attempt, phase: "submitting" as const };
    if (!this.save({ ...this.state, attempt: submitting }))
      throw new Error("The Send journal could not be saved. No Send was dispatched.");
    await this.submit(sessionId, submitting, true);
  }

  private async applySettings(sessionId: string, settings: SessionPreparation): Promise<void> {
    const signal = AbortSignal.timeout(10_000);
    const [snapshot, providers] = await Promise.all([
      this.client.getSnapshot(sessionId, signal),
      this.client.getSubagentProviders(sessionId, signal),
    ]);
    if (
      snapshot.sessionId !== sessionId ||
      snapshot.historyRevision !== 0 ||
      !snapshot.canChangeWorkingDirectory
    )
      throw new Error("The prepared conversation is no longer empty.");
    const { workingDirectory, connectionIds } = settings;
    if (workingDirectory !== null && workingDirectory !== snapshot.workingDirectory) {
      const saved = await this.client.setWorkingDirectory(sessionId, workingDirectory);
      if (saved !== workingDirectory)
        throw new Error("The expected working directory was not confirmed.");
    }
    if (!sameProviders(providers.connectionIds, connectionIds)) {
      const saved = await this.client.setSubagentProviders(sessionId, connectionIds);
      if (!sameProviders(saved.connectionIds, connectionIds))
        throw new Error("The expected subagent providers were not confirmed.");
    }
  }

  private async submit(
    sessionId: string,
    attempt: FirstSendAttempt,
    firstDispatch: boolean,
  ): Promise<void> {
    let receipt: UserMessageReceipt;
    try {
      receipt = await this.client.submitMessage(sessionId, attempt.original);
    } catch (cause) {
      if (firstDispatch && cause instanceof RequestError && cause.status === 400) {
        this.reject(`First Send was rejected: ${requestErrorDescription(cause)}`, true);
        return;
      }
      throw cause;
    }
    this.resolve(sessionId, attempt, receipt);
  }

  private resolve(sessionId: string, attempt: FirstSendAttempt, acknowledgement: unknown): void {
    const receipt = matchMessageReceipt(sessionId, attempt.original, acknowledgement);
    if (receipt.acceptance === "refused") {
      this.reject(messageRefusalError(receipt) ?? "First Send was refused.", true);
      return;
    }
    if (!this.access.promote(receipt, attempt.original.llmSelection!))
      throw new Error("Send was accepted, but the chat could not be saved locally.");
    const current = this.state;
    const textUnchanged =
      current.textVersion === attempt.textVersion && current.text === attempt.original.text;
    const sentImages = new Set(attempt.original.imageIds);
    const next = {
      ...emptyNewChat(),
      text: textUnchanged ? "" : current.text,
      textVersion: current.textVersion,
      imageIds: current.imageIds.filter((id) => !sentImages.has(id)),
    };
    this.status = { kind: "idle" };
    if (!this.save(next))
      this.setStatus({
        kind: "unknown",
        message: "Send was accepted, but New chat could not be cleared. Retry storage.",
      });
  }

  private reject(message: string, keepPreparation: boolean): void {
    this.status = { kind: "refused", message };
    if (
      !this.save({
        ...this.state,
        preparation: keepPreparation ? this.state.preparation : null,
        attempt: null,
      })
    )
      this.setStatus({ kind: "unknown", message });
  }

  private load(): void {
    try {
      const storage = this.access.storage();
      const raw = storage.getItem(storageKey);
      const restored = raw === null ? null : decodeNewChat(raw);
      if (raw !== null && restored === null) storage.removeItem(storageKey);
      this.state = restored ?? emptyNewChat();
      this.status = this.state.attempt
        ? { kind: "unknown", message: "Checking the original first Send…" }
        : { kind: "idle" };
      this.storageReadFailed = false;
      this.storageIssue = null;
    } catch (cause) {
      this.storageReadFailed = true;
      this.storageIssue = `New chat could not be read: ${errorMessage(cause)}`;
    }
  }

  private save(next: NewChatState, keepEditsOnFailure = false): boolean {
    if (this.storageReadFailed) return false;
    const previous = this.state;
    try {
      this.access.storage().setItem(storageKey, JSON.stringify(next));
    } catch (cause) {
      if (keepEditsOnFailure) this.state = next;
      this.storageIssue = `New chat could not be saved: ${errorMessage(cause)}`;
      this.publish();
      return false;
    }
    this.state = next;
    this.storageIssue = null;
    const discarded = previous.imageIds.filter((id) => !next.imageIds.includes(id));
    if (discarded.length) void this.access.images.remove(discarded).catch(() => {});
    this.publish();
    return true;
  }

  private setStatus(status: NewChatSendStatus): void {
    this.status = status;
    this.publish();
  }

  private publish(): void {
    this.access.changed(this.view);
  }
}

function sameProviders(
  existing: SubagentProviderConnectionIds,
  expected: SubagentProviderConnectionIds,
): boolean {
  return existing === null || expected === null
    ? existing === expected
    : existing.length === expected.length && expected.every((id) => existing.includes(id));
}

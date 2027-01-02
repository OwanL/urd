import { matchMessageReceipt, messageRefusalError } from "../../chat/ChatState.ts";
import { maxUserImages } from "../../chat/user-images/ImagePaste.ts";
import { errorMessage, requestErrorDescription } from "../../http/ErrorMessages.ts";
import { RequestError } from "../../http/RequestError.ts";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import type { SubagentProviderConnectionIds } from "../../providers/subagents/SubagentProviderSelection.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { SessionPreparation } from "../../sessions/SessionPreparation.ts";
import {
  submissionTextError,
  type UserMessageReceipt,
} from "../../sessions/inputs/UserMessageSubmission.ts";
import type { StartInterruptReceipt } from "../../sessions/inputs/StartOperation.ts";
import type { UserImage } from "../../sessions/transcript/Messages.ts";
import { newUuid } from "../../Uuid.ts";
import {
  decodeNewChat,
  emptyNewChat,
  type DraftPreparation,
  type FirstSendAttempt,
  type NewChatState,
} from "./NewChatState.ts";

export type NewChatSendStatus = {
  kind: "idle" | "sending" | "checking" | "unknown" | "refused" | "closed" | "invalid";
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
  | "closeSession"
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

interface FirstSendRun {
  readonly controller: AbortController;
  readonly action: "send" | "check" | "retry";
  settingsWrite?: Promise<unknown>;
}

function readDeadline(run: FirstSendRun, ms: number): AbortSignal {
  return AbortSignal.any([run.controller.signal, AbortSignal.timeout(ms)]);
}

// Owns the untabbed draft and the exact first-Send journal across navigation and reloads.
export class NewChatDraft {
  private state = emptyNewChat();
  private status: NewChatSendStatus = { kind: "idle" };
  private storageIssue: string | null = null;
  private storageReadFailed = false;
  private running: FirstSendRun | null = null;
  private interrupting: string | null = null;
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

  get stopOperationId(): string | undefined {
    const { attempt } = this.state;
    if (attempt?.phase === "submitting" || (this.running && this.running.action !== "check"))
      return attempt?.original.submissionId;
    return undefined;
  }

  canStop = (operationId: string): boolean => this.interrupting !== operationId;

  async stop(
    operationId: string,
    interrupt: (sessionId: string, operationId: string) => Promise<StartInterruptReceipt | null>,
  ): Promise<void> {
    const { attempt, preparation } = this.state;
    if (
      !attempt ||
      !preparation ||
      this.stopOperationId !== operationId ||
      !this.canStop(operationId)
    )
      return;
    if (attempt.phase === "preparing") {
      this.stopPreparation(operationId);
      return;
    }
    const { sessionId } = preparation;
    this.interrupting = operationId;
    this.publish();
    try {
      const result = await interrupt(sessionId, operationId);
      if (this.stopOperationId !== operationId) return;
      if (!result) {
        this.setStatus({ kind: "unknown", message: "Interrupt could not be confirmed." });
        return;
      }
      if (result.status === "prevented") {
        this.running?.controller.abort();
        this.running = null;
        this.reject("Start interrupted.", true);
        return;
      }
      const receipt = await this.client.getMessageReceipt(
        sessionId,
        operationId,
        AbortSignal.timeout(10_000),
      );
      if (receipt && this.stopOperationId === operationId) {
        this.running?.controller.abort();
        this.running = null;
        this.resolve(sessionId, attempt, receipt);
      }
    } catch (cause) {
      if (this.stopOperationId === operationId)
        this.setStatus({
          kind: "unknown",
          message: `Interrupt could not be confirmed: ${errorMessage(cause)}`,
        });
    } finally {
      if (this.interrupting === operationId) this.interrupting = null;
      this.publish();
    }
  }

  stopPreparation(operationId: string): void {
    const run = this.running;
    const { attempt, preparation } = this.state;
    if (
      !run ||
      !preparation ||
      attempt?.phase !== "preparing" ||
      this.stopOperationId !== operationId
    )
      return;
    run.controller.abort();
    this.running = null;
    this.status = { kind: "idle" };
    // A delayed settings write must never overwrite the next Send's settings.
    const retiring = run.settingsWrite ? preparation.sessionId : null;
    this.save({ ...this.state, attempt: null, preparation: retiring ? null : preparation }, true);
    if (retiring && run.settingsWrite) {
      const retire = () => this.client.closeSession(retiring);
      void run.settingsWrite.then(retire, retire).catch(() => {});
    }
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
    if (this.editable)
      this.save({ ...this.state, connectionIds: uniqueProviders(connectionIds) }, true);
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
    const frozenSettings = { ...settings, connectionIds: uniqueProviders(settings.connectionIds) };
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
    if (this.running || (this.status.kind !== "closed" && this.status.kind !== "invalid")) return;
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
      this.status.kind === "closed" ||
      this.status.kind === "invalid"
    )
      return;
    const { sessionId } = preparation;
    const run = { controller: new AbortController(), action };
    this.running = run;
    this.setStatus({ kind: action === "check" ? "checking" : "sending" });
    try {
      const damagedPreparation =
        attempt.phase === "preparing" && hasDuplicateProviders(preparation.original.connectionIds);
      const observed =
        action !== "send" || preparation.confirmed || damagedPreparation
          ? await this.client.getSessionPreparation(sessionId, readDeadline(run, 10_000))
          : null;
      if (this.running !== run) return;
      if (observed && (attempt.phase === "submitting" || observed.status === "visible")) {
        const receipt = await this.client.getMessageReceipt(
          sessionId,
          attempt.original.submissionId,
          readDeadline(run, 10_000),
        );
        if (this.running !== run) return;
        if (receipt !== null) {
          this.resolve(sessionId, attempt, receipt);
          return;
        }
      }
      if (observed?.status === "visible")
        throw new Error("The chat opened, but this Send could not be confirmed.");
      if (!observed && (attempt.phase === "submitting" || preparation.confirmed))
        throw new Error("The previously prepared chat could not be found.");
      // A damaged original cannot be replayed to recover a lost PUT acknowledgement.
      // Remember a prepared chat even on Check, before allowing the attempt to unlock.
      const current =
        damagedPreparation && observed && !preparation.confirmed
          ? this.confirmPreparation(preparation)
          : preparation;
      if (action === "check") {
        this.setStatus({
          kind: "unknown",
          message: "First Send is unconfirmed. Retry the original Send.",
        });
        return;
      }
      if (attempt.phase === "submitting") {
        await this.submit(sessionId, attempt, run, false);
        return;
      }
      if (damagedPreparation && !observed) {
        this.setStatus({
          kind: "invalid",
          message:
            "The saved chat preparation has duplicate providers. Keep the draft to start again.",
        });
        return;
      }
      if (
        (damagedPreparation && action === "retry") ||
        hasDuplicateProviders(attempt.settings.connectionIds)
      ) {
        this.reject("No Send was dispatched. Review the duplicate providers and send again.", true);
        return;
      }
      await this.prepareAndSubmit(attempt, current, observed !== null, run);
    } catch (cause) {
      if (this.running !== run) return;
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
      if (this.running === run) {
        this.running = null;
        this.publish();
      }
    }
  }

  private confirmPreparation(preparation: DraftPreparation): DraftPreparation {
    const confirmed = { ...preparation, confirmed: true };
    if (!this.save({ ...this.state, preparation: confirmed }))
      throw new Error("Chat preparation could not be saved locally. No Send was dispatched.");
    return confirmed;
  }

  private async prepareAndSubmit(
    attempt: FirstSendAttempt,
    preparation: DraftPreparation,
    alreadyPrepared: boolean,
    run: FirstSendRun,
  ): Promise<void> {
    const { sessionId } = preparation;
    try {
      const images = await Promise.all(
        (attempt.original.imageIds ?? []).map(async (id) => {
          const blob = await this.access.images.read(id);
          return { id, blob };
        }),
      );
      if (this.running !== run) return;
      if (images.some(({ blob }) => !blob)) {
        this.reject(
          "An attachment is missing. Remove it and paste the image again.",
          alreadyPrepared,
        );
        return;
      }
      if (!preparation.confirmed) {
        try {
          const receipt = await this.client.prepareSession(sessionId, preparation.original);
          if (this.running !== run) return;
          if (receipt.status === "visible")
            throw new Error("The prepared chat is already visible.");
        } catch (cause) {
          if (this.running !== run) return;
          if (!(cause instanceof RequestError) || cause.status !== 409) throw cause;
          this.reject("The chat preparation identity was rejected. The draft was kept.", false);
          return;
        }
      }
      this.confirmPreparation(preparation);
      if (
        preparation.confirmed ||
        preparation.original.workingDirectory !== attempt.settings.workingDirectory ||
        !sameProviders(preparation.original.connectionIds, attempt.settings.connectionIds)
      ) {
        if (!(await this.applySettings(sessionId, attempt.settings, run))) return;
      }
      if (this.running !== run) return;
      for (const { id, blob } of images) {
        await this.access.images.upload(sessionId, id, blob!, readDeadline(run, 30_000));
        if (this.running !== run) return;
      }
    } catch (cause) {
      if (this.running !== run) return;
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
    await this.submit(sessionId, submitting, run, true);
  }

  private async applySettings(
    sessionId: string,
    settings: SessionPreparation,
    run: FirstSendRun,
  ): Promise<boolean> {
    const signal = readDeadline(run, 10_000);
    const [snapshot, providers] = await Promise.all([
      this.client.getSnapshot(sessionId, signal),
      this.client.getSubagentProviders(sessionId, signal),
    ]);
    if (this.running !== run) return false;
    if (
      snapshot.sessionId !== sessionId ||
      snapshot.historyRevision !== 0 ||
      !snapshot.canChangeWorkingDirectory
    )
      throw new Error("The prepared conversation is no longer empty.");
    const { workingDirectory, connectionIds } = settings;
    const changeProviders = !sameProviders(providers.connectionIds, connectionIds);
    if (workingDirectory !== null && workingDirectory !== snapshot.workingDirectory) {
      const saving = this.client.setWorkingDirectory(sessionId, workingDirectory);
      run.settingsWrite = saving;
      const saved = await saving;
      if (this.running !== run) return false;
      delete run.settingsWrite;
      if (saved !== workingDirectory) {
        this.reject(
          `Working directory resolved to ${saved}. Select the physical directory before sending.`,
          true,
        );
        return false;
      }
    }
    if (changeProviders) {
      const saving = this.client.setSubagentProviders(sessionId, connectionIds);
      run.settingsWrite = saving;
      const saved = await saving;
      if (this.running !== run) return false;
      delete run.settingsWrite;
      if (!sameProviders(saved.connectionIds, connectionIds))
        throw new Error("The expected subagent providers were not confirmed.");
    }
    return true;
  }

  private async submit(
    sessionId: string,
    attempt: FirstSendAttempt,
    run: FirstSendRun,
    firstDispatch: boolean,
  ): Promise<void> {
    let receipt: UserMessageReceipt;
    try {
      receipt = await this.client.submitMessage(sessionId, attempt.original);
    } catch (cause) {
      if (this.running !== run) return;
      if (firstDispatch && cause instanceof RequestError && cause.status === 400) {
        this.reject(`First Send was rejected: ${requestErrorDescription(cause)}`, true);
        return;
      }
      throw cause;
    }
    if (this.running === run) this.resolve(sessionId, attempt, receipt);
  }

  private resolve(sessionId: string, attempt: FirstSendAttempt, acknowledgement: unknown): void {
    const receipt = matchMessageReceipt(sessionId, attempt.original, acknowledgement);
    if (receipt.acceptance === "refused") {
      this.reject(
        receipt.refusalReason === "stopping" && this.interrupting === attempt.original.submissionId
          ? "Start interrupted."
          : (messageRefusalError(receipt) ?? "First Send was refused."),
        true,
      );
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
      // Repair only the editable choice. An inherited choice on a malformed attempt
      // must not silently expand to today's default when the draft unlocks.
      if (restored) {
        const frozen = restored.attempt?.settings.connectionIds;
        if (restored.connectionIds !== undefined)
          restored.connectionIds = uniqueProviders(restored.connectionIds);
        else if (
          frozen &&
          (hasDuplicateProviders(frozen) ||
            (restored.preparation &&
              hasDuplicateProviders(restored.preparation.original.connectionIds)))
        )
          restored.connectionIds = uniqueProviders(frozen);
      }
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

function uniqueProviders(ids: SubagentProviderConnectionIds): SubagentProviderConnectionIds {
  return ids === null ? null : [...new Set(ids)];
}

function hasDuplicateProviders(ids: SubagentProviderConnectionIds): boolean {
  return ids !== null && new Set(ids).size !== ids.length;
}

function sameProviders(
  existing: SubagentProviderConnectionIds,
  expected: SubagentProviderConnectionIds,
): boolean {
  if (hasDuplicateProviders(existing) || hasDuplicateProviders(expected))
    throw new Error("The subagent provider list contains duplicate providers.");
  if (existing === null || expected === null) return existing === expected;
  const current = new Set(existing);
  return current.size === expected.length && expected.every((id) => current.has(id));
}

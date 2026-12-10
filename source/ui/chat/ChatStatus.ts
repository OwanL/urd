import type { LlmSelection } from "../providers/LlmSelection.ts";
import { sameContextModel } from "../providers/LlmSelection.ts";
import { pausedExecutionId, type SessionSnapshot } from "../sessions/SessionSnapshot.ts";
import { submissionTextError } from "../sessions/inputs/UserMessageSubmission.ts";
import {
  capturePromptDraft,
  matchesSubmittedDraft,
  messageSelection,
  usesSavedMessageSelection,
  type ChatState,
  type PromptDraft,
} from "./ChatState.ts";
import { maxUserImages } from "./user-images/ImagePaste.ts";
import type { ChatStopState } from "./ChatCommands.ts";

export type ChatExecutionStatus =
  | "recovery-required"
  | "recovery-can-close"
  | "blocked-run"
  | "blocked"
  | "stopping"
  | "running"
  | "accepted"
  | "compacting"
  | "paused"
  | "failed"
  | "cancelled"
  | null;

export interface ChatStatus {
  active: boolean;
  stopId: string | undefined;
  selectionLocked: boolean;
  selection: LlmSelection | null;
  selectedProviderUnavailable: boolean;
  pausedModelMessage: string | null;
  textError: string | null;
  canSend: boolean;
  canContinue: boolean;
  continuationAvailable: boolean;
  canResendNotSent: boolean;
  executionStatus: ChatExecutionStatus;
  pendingStatus: "sending" | "uncertain" | null;
}

export function canEnqueuePrompt(
  chat: ChatState,
  snapshot: SessionSnapshot,
  selection: LlmSelection | null,
  draft: PromptDraft = capturePromptDraft(chat),
  waitForReceipt = false,
): boolean {
  return Boolean(
    !snapshot.requiresRecovery &&
    (!chat.pendingPrompt ||
      (waitForReceipt &&
        chat.pendingPrompt.status === "sending" &&
        !matchesSubmittedDraft(chat.pendingPrompt, draft))) &&
    !chat.messageEdit &&
    !matchesSubmittedDraft(chat.pending, draft) &&
    selection &&
    (draft.text.trim() || draft.imageIds.length > 0) &&
    draft.imageIds.length <= maxUserImages &&
    (!draft.imageIds.length || selection.supportsImages !== false) &&
    !submissionTextError(draft.text),
  );
}

export function deriveChatStatus(
  chat: ChatState,
  snapshot: SessionSnapshot | null,
  stop: ChatStopState | undefined,
  ready: boolean,
  canPersist: boolean,
  pendingCommand = false,
  defaultSelection: LlmSelection | null = null,
  availableProviderIds: ReadonlySet<string> | null = null,
): ChatStatus {
  const active = Boolean(snapshot?.unsettledExecutionId && !snapshot.admissionFenced);
  const pausedId = pausedExecutionId(snapshot);
  const stopTargetsSnapshot = Boolean(
    stop?.pending &&
    snapshot &&
    (stop.executionId === snapshot.unsettledExecutionId ||
      (!snapshot.unsettledExecutionId &&
        stop.executionId === chat.knownExecutionId &&
        snapshot.lastSettlement?.executionId !== stop.executionId)),
  );
  const stopId = stopTargetsSnapshot ? stop?.executionId : undefined;
  const interrupting = Boolean(stopTargetsSnapshot && stop?.action === "interrupt");
  const supersedingResume = Boolean(
    interrupting &&
    stop?.expectedResumeOperationId &&
    stop.expectedResumeOperationId === chat.pendingContinuation?.original.operationId,
  );
  const checkpointId = interrupting
    ? (stop?.executionId ?? null)
    : snapshot?.unsettledExecutionId && snapshot.interruptId && snapshot.canContinue
      ? snapshot.unsettledExecutionId
      : null;
  const useSavedSelection = usesSavedMessageSelection(snapshot, active);
  const selectionLocked = Boolean(
    useSavedSelection ||
    chat.pending ||
    chat.pendingContinuation ||
    chat.messageEdit?.submission ||
    pendingCommand ||
    stopId ||
    snapshot?.stopRequested ||
    snapshot?.admissionFenced ||
    chat.knownExecutionId,
  );
  const selection =
    chat.pending?.original.llmSelection ??
    chat.pendingContinuation?.original.llmSelection ??
    messageSelection(chat, snapshot, defaultSelection, useSavedSelection);
  // Catalog misses alone do not establish that a saved connection is unavailable.
  const providerUnavailable =
    selection !== null && availableProviderIds?.has(selection.connection.id) === false;
  // A running or journaled operation keeps its original binding.
  const selectedProviderUnavailable =
    (!selectionLocked || pausedId !== null) && providerUnavailable;
  const pausedModelMessage = pausedId
    ? savedModelMessage(chat.selection, snapshot?.latestLlmSelection)
    : null;
  const textError = submissionTextError(chat.draft);
  const canResendNotSent = Boolean(
    snapshot &&
    canPersist &&
    !chat.pending &&
    !chat.pendingContinuation &&
    !chat.messageEdit &&
    !pendingCommand &&
    !snapshot.admissionFenced &&
    !snapshot.stopRequested &&
    !stopId &&
    ((useSavedSelection && !pausedId) || !providerUnavailable) &&
    (!chat.knownExecutionId ||
      snapshot.unsettledExecutionId === chat.knownExecutionId ||
      snapshot.queuedInputExecutionId === chat.knownExecutionId ||
      snapshot.lastSettlement?.executionId === chat.knownExecutionId),
  );
  const canSend = Boolean(
    ready &&
    snapshot &&
    selection &&
    (chat.draft.trim() || chat.draftImages.length > 0) &&
    !(chat.draftImages.length > 0 && selection.supportsImages === false) &&
    !textError &&
    canResendNotSent,
  );
  const resumeId = pausedId ?? checkpointId;
  const continuationAvailable = Boolean(
    interrupting ||
    (snapshot?.canContinue === true && (resumeId ?? snapshot.lastSettlement?.executionId)),
  );
  const continueSelection = resumeId ? snapshot?.latestLlmSelection : selection;
  const canContinue = Boolean(
    ready &&
    canPersist &&
    continuationAvailable &&
    snapshot !== null &&
    (!snapshot.unsettledExecutionId || resumeId !== null) &&
    !snapshot.admissionFenced &&
    (!snapshot.stopRequested || checkpointId !== null) &&
    (!snapshot.pendingResumeOperationId || interrupting) &&
    continueSelection &&
    availableProviderIds?.has(continueSelection.connection.id) !== false &&
    !chat.pending &&
    (!chat.pendingContinuation || supersedingResume) &&
    !chat.messageEdit &&
    (!chat.knownExecutionId || chat.knownExecutionId === resumeId) &&
    (!stopId || interrupting) &&
    !pendingCommand,
  );

  return {
    active,
    stopId,
    selectionLocked,
    selection,
    selectedProviderUnavailable,
    pausedModelMessage,
    textError,
    canSend,
    canResendNotSent,
    executionStatus: executionStatus(snapshot, chat.knownExecutionId, stopId),
    pendingStatus: chat.pending?.status ?? null,
    canContinue,
    continuationAvailable,
  };
}

function savedModelMessage(
  selected: LlmSelection | null,
  saved: LlmSelection | null | undefined,
): string | null {
  if (
    !selected ||
    !saved ||
    (sameContextModel(selected, saved) &&
      (selected.reasoningEffort ?? "high") === (saved.reasoningEffort ?? "high"))
  )
    return null;
  return `This run resumes on its saved model (${saved.modelId}) and reasoning settings. Stop it to change models.`;
}

export function rateLimitRetryTime(
  status: ChatExecutionStatus,
  retryAt: string | null | undefined,
): number | null {
  if ((status !== "running" && status !== "compacting") || !retryAt) return null;
  const time = Date.parse(retryAt);
  return Number.isFinite(time) ? time : null;
}

export function rateLimitLabel(retryAt: number, now: number): string {
  const seconds = Math.ceil((retryAt - now) / 1000);
  return seconds > 0 ? `Rate limited · retrying in ${seconds}s` : "Rate limited · retrying…";
}

function executionStatus(
  snapshot: SessionSnapshot | null,
  knownExecutionId: string | null,
  stopId: string | undefined,
): ChatExecutionStatus {
  if (snapshot?.requiresRecovery)
    return snapshot.canCloseAfterFailure ? "recovery-can-close" : "recovery-required";
  if (snapshot?.admissionFenced) return snapshot.unsettledExecutionId ? "blocked-run" : "blocked";
  if (stopId || snapshot?.stopRequested) return "stopping";
  if (pausedExecutionId(snapshot)) return "paused";
  if (snapshot?.unsettledExecutionId) return snapshot.isCompacting ? "compacting" : "running";
  const settlement = snapshot?.lastSettlement;
  if (snapshot && knownExecutionId && knownExecutionId !== settlement?.executionId)
    return "accepted";
  const outcome = settlement?.outcome;
  return outcome === "failed" || outcome === "cancelled" ? outcome : null;
}

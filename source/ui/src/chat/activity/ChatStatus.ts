import { sameContextModel, type LlmSelection } from "../../providers/LlmSelection.ts";
import { pausedExecutionId, type SessionSnapshot } from "../../sessions/SessionSnapshot.ts";
import { submissionTextError } from "../../sessions/inputs/UserMessageSubmission.ts";
import {
  capturePromptDraft,
  matchesSubmittedDraft,
  idleChatSelection,
  isRunningManualCompaction,
  usesSavedMessageSelection,
  type ChatState,
  type PromptDraft,
} from "../ChatState.ts";
import { maxUserImages } from "../user-images/ImagePaste.ts";
import type { ChatStopState, ChatResumeState, StartInterruptState } from "../ChatCommands.ts";
import type { StartOperation } from "../../sessions/inputs/StartOperation.ts";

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

export type ChatStatus = ReturnType<typeof deriveChatStatus>;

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

interface RunCommands {
  stop?: ChatStopState | undefined;
  resuming?: ChatResumeState | undefined;
  startInterrupt?: StartInterruptState | undefined;
  queueHold?: string | undefined;
}

// Before execution admission, Stop addresses an exact operation rather than a run.
function startingOperation(
  chat: ChatState,
  snapshot: SessionSnapshot | null,
  resume: string | null,
  queueHeld: boolean,
): StartOperation | undefined {
  const continuation = resume ?? chat.pendingContinuation?.original.operationId;
  if (continuation) return { kind: "continuation", operationId: continuation };
  if (chat.pending) return { kind: "message", operationId: chat.pending.original.submissionId };
  if (chat.queueStart) return chat.queueStart;
  if (snapshot?.promptQueueResumeOperationId)
    return { kind: "queueResume", operationId: snapshot.promptQueueResumeOperationId };
  if (!snapshot?.unsettledExecutionId && !queueHeld && chat.pendingPrompt)
    return { kind: "queue", operationId: chat.pendingPrompt.original.submissionId };
}

function runControls(chat: ChatState, snapshot: SessionSnapshot | null, commands: RunCommands) {
  const { stop, resuming, startInterrupt, queueHold } = commands;
  const active = Boolean(snapshot?.unsettledExecutionId && !snapshot.admissionFenced);
  // A receipt can lead the stream. It can never override a live execution or its own settlement.
  const accepted =
    snapshot &&
    !snapshot.unsettledExecutionId &&
    snapshot.lastSettlement?.executionId !== chat.knownExecutionId
      ? chat.knownExecutionId
      : null;
  const currentId = snapshot?.unsettledExecutionId ?? accepted;
  const stopping = stop?.pending && stop.executionId === currentId ? stop : null;
  const stopId = stopping?.executionId;
  const status = executionStatus(snapshot, accepted, stopId);
  // Only execution-fenced commands may use the accepted target. Don't publish it as a server observation.
  const target =
    accepted &&
    snapshot &&
    !snapshot.admissionFenced &&
    !snapshot.requiresRecovery &&
    (!snapshot.stopRequested || stopping || resuming?.executionId === accepted)
      ? { ...snapshot, unsettledExecutionId: accepted, stopAction: "interrupt" as const }
      : snapshot;
  const interrupting = stopping?.action === "interrupt";
  const interruptIntent = interrupting && !!target?.unsettledExecutionId;
  const resumeId =
    resuming && resuming.executionId === target?.unsettledExecutionId
      ? resuming.operationId
      : (snapshot?.pendingResumeOperationId ?? null);
  const pendingResumeOperationId =
    stop?.pending && stop.expectedResumeOperationId === resumeId ? null : resumeId;
  const queueInterruptId = queueHold ?? snapshot?.promptQueueInterruptId;
  const queueCheckpoint = snapshot?.unsettledExecutionId ? null : queueInterruptId;
  const candidate = startingOperation(
    chat,
    snapshot,
    resuming?.operationId ?? pendingResumeOperationId,
    !!queueCheckpoint,
  );
  const start =
    startInterrupt?.confirmed &&
    startInterrupt.start.kind === candidate?.kind &&
    startInterrupt.start.operationId === candidate.operationId
      ? undefined
      : candidate;
  const resumeCheckpoint =
    !pendingResumeOperationId &&
    Boolean(
      queueCheckpoint ||
      interruptIntent ||
      (status === "paused" && snapshot?.stopAction !== "interrupt") ||
      (snapshot?.interruptId && snapshot.canContinue),
    );
  const stopTarget =
    !start &&
    target &&
    !target.requiresRecovery &&
    (pendingResumeOperationId || (target.stopAction === "interrupt" && !stopping))
      ? target
      : null;
  return {
    status,
    active,
    manualCompaction: active && isRunningManualCompaction(snapshot),
    backgroundWork:
      active &&
      snapshot?.isWaitingForBackgroundTools === true &&
      !snapshot.isCompacting &&
      !snapshot.requiresRecovery,
    backgroundTools: snapshot?.backgroundTools ?? null,
    // Keep the activity popover and pressed button keyed across the receipt-to-stream handoff.
    executionId: snapshot?.unsettledExecutionId ?? chat.knownExecutionId,
    activeResumeOperationId: snapshot?.activeResumeOperationId ?? null,
    stopId,
    interrupting,
    target,
    stopTarget,
    start,
    pendingResumeOperationId,
    queueInterruptId,
    queueCheckpoint,
    resumeCheckpoint,
    releaseQueue: !target?.interruptId && !interruptIntent ? queueCheckpoint : null,
    interruptId: stop?.interruptId ?? snapshot?.interruptId ?? queueCheckpoint ?? null,
    interruptPending: interruptIntent || Boolean(snapshot?.stopRequested && snapshot.interruptId),
    interruptConfirmed: Boolean(interruptIntent ? stop?.interruptId : snapshot?.interruptId),
    working:
      Boolean(target?.unsettledExecutionId) &&
      (status !== "paused" || snapshot?.stopAction === "interrupt"),
  };
}

export function deriveChatStatus(
  chat: ChatState,
  snapshot: SessionSnapshot | null,
  commands: RunCommands = {},
  commandsReady: boolean,
  canPersist: boolean,
  pendingCommand = false,
  defaultSelection: LlmSelection | null = null,
  availableProviderIds: ReadonlySet<string> | null = null,
  queueHead?: LlmSelection | null,
) {
  const pausedId = pausedExecutionId(snapshot);
  const run = runControls(chat, snapshot, commands);
  const { active, manualCompaction, stopId, interrupting } = run;
  const { stop } = commands;
  const supersedingResume = Boolean(
    interrupting &&
    stop?.expectedResumeOperationId &&
    stop.expectedResumeOperationId === chat.pendingContinuation?.original.operationId,
  );
  const checkpointId = interrupting
    ? (stopId ?? null)
    : snapshot?.unsettledExecutionId && snapshot.interruptId && snapshot.canContinue
      ? snapshot.unsettledExecutionId
      : null;
  const queued = manualCompaction ? (queueHead ?? chat.pendingPrompt?.original.llmSelection) : null;
  const useSavedSelection = usesSavedMessageSelection(snapshot, active);
  const selectionLocked = Boolean(
    !snapshot ||
    queued ||
    useSavedSelection ||
    chat.pending ||
    chat.pendingContinuation ||
    chat.messageEdit?.submission ||
    pendingCommand ||
    stopId ||
    snapshot.stopRequested ||
    snapshot.admissionFenced ||
    chat.knownExecutionId,
  );
  const saved = snapshot?.queuedInputExecutionId
    ? snapshot.queuedInputLlmSelection
    : snapshot?.latestLlmSelection;
  const selection =
    queued ??
    chat.pending?.original.llmSelection ??
    chat.pendingContinuation?.original.llmSelection ??
    (useSavedSelection ? (saved ?? null) : idleChatSelection(chat, snapshot, defaultSelection));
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
  const resumeId = pausedId ?? checkpointId;
  const continuationAvailable = Boolean(
    interrupting ||
    (snapshot?.canContinue === true && (resumeId ?? snapshot.lastSettlement?.executionId)),
  );
  const continueSelection = resumeId ? snapshot?.latestLlmSelection : selection;
  const canContinue = Boolean(
    commandsReady &&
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
    contextSelection: manualCompaction ? (snapshot?.latestLlmSelection ?? null) : selection,
    run,
    selectionLocked,
    selection,
    selectedProviderUnavailable,
    pausedModelMessage,
    textError,
    pendingStatus: chat.pending?.status ?? null,
    canContinue,
    continuationAvailable,
  } as const;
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
  accepted: string | null,
  stopId: string | undefined,
): ChatExecutionStatus {
  if (snapshot?.requiresRecovery)
    return snapshot.canCloseAfterFailure ? "recovery-can-close" : "recovery-required";
  if (snapshot?.admissionFenced) return snapshot.unsettledExecutionId ? "blocked-run" : "blocked";
  if (stopId || snapshot?.stopRequested) return "stopping";
  if (pausedExecutionId(snapshot)) return "paused";
  if (snapshot?.unsettledExecutionId) return snapshot.isCompacting ? "compacting" : "running";
  if (accepted) return "accepted";
  const outcome = snapshot?.lastSettlement?.outcome;
  return outcome === "failed" || outcome === "cancelled" ? outcome : null;
}

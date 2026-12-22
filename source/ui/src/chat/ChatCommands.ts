import type { WorkspaceCommands } from "../workspace/commands/WorkspaceCommands.ts";
import type { StopAction } from "../sessions/inputs/Stop.ts";
import type { StartOperation } from "../sessions/inputs/StartOperation.ts";
import type { SessionSnapshot } from "../sessions/SessionSnapshot.ts";

// Status of a stop request shown by the chat.
export interface ChatStopState {
  readonly executionId: string;
  readonly pending: boolean;
  readonly error: string | null;
  readonly action?: StopAction;
  readonly interruptId?: string;
  readonly expectedResumeOperationId?: string;
}

export interface ChatResumeState {
  readonly executionId: string;
  readonly operationId: string;
  readonly interruptId?: string;
  readonly phase: "waiting-for-interrupt" | "admitting" | "accepted";
}

export interface StartInterruptState {
  readonly start: StartOperation;
  readonly pending: boolean;
  readonly confirmed: boolean;
  readonly error?: string;
}

// Status of a pending-input removal shown by the chat.
export interface PendingInputRemovalState {
  readonly sessionId: string;
  readonly executionId: string;
  readonly submissionId: string;
  readonly status: "removing" | "checking" | "uncertain";
}

// Status of a compaction shown by the chat.
export type ChatCompactionState =
  | { readonly phase: "starting"; readonly operationId: string }
  | {
      readonly phase: "observing";
      readonly operationId: string;
      readonly queued: boolean;
      readonly cancelling?: boolean;
    }
  | { readonly phase: "uncertain"; readonly operationId: string; readonly message: string }
  | { readonly phase: "settled"; readonly message: string; readonly cancelledOperationId?: string };

export function pendingCompactionId(compaction: ChatCompactionState | undefined): string | null {
  return compaction?.phase === "starting" ||
    (compaction?.phase === "observing" && !compaction.queued)
    ? compaction.operationId
    : null;
}

export function compactionAwaitingSnapshot(
  snapshot: SessionSnapshot | null | undefined,
  compaction: ChatCompactionState | undefined,
): boolean {
  const id = pendingCompactionId(compaction);
  return (
    id !== null && (snapshot?.manualCompactionId !== id || snapshot.unsettledExecutionId !== id)
  );
}

export function compactionStatus(
  snapshot: SessionSnapshot | null | undefined,
  compaction: ChatCompactionState | undefined,
): "running" | "queued" | "requesting" | null {
  if (snapshot?.manualCompactionId) return "running";
  if (
    compaction?.phase === "observing" &&
    !compaction.queued &&
    snapshot?.queuedCompactionId === compaction.operationId
  )
    return "running";
  if (
    (snapshot?.queuedCompactionId &&
      !(
        compaction?.phase === "settled" &&
        compaction.cancelledOperationId === snapshot.queuedCompactionId
      )) ||
    (compaction?.phase === "observing" && compaction.queued)
  )
    return "queued";
  if (compaction?.phase === "observing") return "running";
  return compaction?.phase === "starting" ? "requesting" : null;
}

// Chat only needs its own command view and the operations available from that pane.
export type ChatCommands = Pick<
  WorkspaceCommands,
  | "forChat"
  | "messageEditing"
  | "observeSnapshot"
  | "pendingInputRemoval"
  | "removePendingInput"
  | "checkPendingInputRemoval"
  | "saveSubagentProviders"
  | "compact"
  | "cancelCompaction"
  | "enqueuePrompt"
  | "checkPromptQueueReceipt"
  | "retryEnqueuePrompt"
  | "continueSession"
  | "stop"
  | "canInterruptStart"
  | "interruptStart"
  | "resumePromptQueue"
  | "checkReceipt"
  | "retryOriginalSubmission"
  | "checkContinuationReceipt"
  | "retryOriginalContinuation"
>;

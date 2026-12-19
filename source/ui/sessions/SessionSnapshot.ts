import type { LlmApi } from "../providers/ProviderConnection.ts";
import type { LlmSelection } from "../providers/LlmSelection.ts";
import type { ActivityPhase } from "./SessionActivity.ts";
import type { SessionExecutionResult } from "./SessionExecutionResult.ts";
import type { StopAction } from "./inputs/Stop.ts";
import type { PendingResponse } from "./transcript/Prepass.ts";

// Bounded committed session facts combined with current admission and Stop state.
export interface PendingInputPreview {
  readonly submissionId: string;
  readonly preview: string;
  readonly isClaimed: boolean;
  readonly isDurable?: boolean;
  // Missing capability fields in older fixtures are treated as non-removable.
  readonly canRemove?: boolean;
}

export type WorkingTimeCategory =
  | "model"
  | "tools"
  | "backgroundWait"
  | "retryWait"
  | "other"
  | "unattributed";

export interface WorkingTimePart {
  readonly category: WorkingTimeCategory;
  readonly kind?: string | null;
  readonly overlap?: boolean;
}

export interface SessionWorkingTime {
  readonly completedMilliseconds: number;
  readonly startedAt: string | null;
  readonly hasUnknownDuration: boolean;
  readonly breakdown?: {
    readonly completed: readonly (WorkingTimePart & { readonly milliseconds: number })[];
    readonly active: (WorkingTimePart & { readonly startedAt: string }) | null;
  } | null;
}

export interface SessionContextUsage {
  readonly usedTokens: number;
  readonly source: "measured" | "estimated" | "lastMeasured";
}

export interface SessionPruningStatus {
  readonly category: string;
  readonly state: string;
  readonly total: number;
  readonly retained: number;
  readonly error?: string | null;
}

export interface SubagentViewSnapshot {
  readonly historyRevision: number;
  readonly live: boolean;
  readonly title: string;
  readonly parentId: string;
  readonly modelId: string | null;
  readonly reasoningEffort: string | null;
  readonly contextWindow: number | null;
  readonly contextUsage: SessionContextUsage | null;
  readonly workingTime: SessionWorkingTime | null;
  readonly admissionFenced: boolean;
}

export interface SessionPause {
  readonly reason: "outage" | "quota" | "interrupted";
  readonly streamTimeout?: "model" | "transport" | null;
  readonly providerId: string | null;
  readonly providerName: string | null;
  readonly agentCount: number;
}

export function pausedExecutionId(snapshot: SessionSnapshot | null): string | null {
  return snapshot?.pauses?.length ? snapshot.unsettledExecutionId : null;
}

// Local ordering only: a read that started before a command acknowledgement cannot observe it.
let snapshotOrder = 0;
export function nextSnapshotOrder(): number {
  return ++snapshotOrder;
}

export interface BackgroundTools {
  readonly names: readonly string[];
  readonly additionalCount: number;
}

export interface SessionSnapshot {
  readonly sessionId: string;
  readonly historyRevision: number;
  readonly workingDirectory: string | null;
  readonly canChangeWorkingDirectory: boolean;
  readonly admissionFenced: boolean;
  readonly requiresRecovery?: boolean;
  readonly canCloseAfterFailure?: boolean;
  readonly canContinue: boolean;
  readonly canCompact?: boolean;
  readonly queuedCompactionId?: string | null;
  readonly manualCompactionId?: string | null;
  readonly compactionUnavailableReason?: string | null;
  readonly unsettledExecutionId: string | null;
  readonly pendingResumeOperationId?: string | null;
  readonly activeResumeOperationId?: string | null;
  readonly queuedInputExecutionId?: string | null;
  readonly queuedInputLlmSelection?: LlmSelection | null;
  readonly isCompacting?: boolean;
  readonly isWaitingForBackgroundTools?: boolean;
  readonly backgroundTools?: BackgroundTools | null;
  readonly auxiliaryWait?: ActivityPhase | null;
  readonly rateLimitRetryAt?: string | null;
  readonly pauses?: readonly SessionPause[] | null;
  readonly providerResponseWarning?: { readonly api: LlmApi; readonly location: string } | null;
  readonly stopRequested: boolean;
  readonly stopAction?: StopAction | null;
  readonly interruptId?: string | null;
  readonly promptQueueInterruptId?: string | null;
  readonly promptQueueResumeOperationId?: string | null;
  readonly promptQueueVersion?: number;
  readonly lastSettlement: SessionExecutionResult | null;
  readonly latestLlmSelection: LlmSelection | null;
  readonly firstUserPreview: string | null;
  readonly title?: string | null;
  readonly pruning?: readonly SessionPruningStatus[] | null;
  readonly pendingResponse?: PendingResponse | null;
  readonly pendingInputs: readonly PendingInputPreview[];
  readonly workingTime?: SessionWorkingTime | null;
  readonly contextUsage?: SessionContextUsage | null;
}

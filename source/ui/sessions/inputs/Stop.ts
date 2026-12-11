import type { ExecutionOutcome } from "../SessionExecutionResult.ts";

// Current Stop acknowledgement; requested does not mean cleanup has finished.
export interface StopReceipt {
  readonly executionId: string;
  readonly status: StopStatus;
  readonly outcome: ExecutionOutcome | null;
  readonly action: StopAction | null;
  readonly interruptId: string | null;
}

export type StopAction = "interrupt" | "endPaused";

export interface StopRequest {
  readonly expectedAction: StopAction;
  readonly expectedResumeOperationId?: string;
  readonly expectedInterruptId?: string;
}

// Conflicts retain their receipt in the HTTP 409 error body.
export type StopStatus = "requested" | "settled" | "notFound" | "unavailable" | "stale";

// The operation being started, before an execution or checkpoint is visible.
export interface StartOperation {
  readonly kind: "message" | "continuation" | "queue" | "queueResume";
  readonly operationId: string;
}

// A queue acknowledgement can precede admission, so retain the address separately from its payload.
export type QueueStartJournal =
  | { readonly kind: "queue"; readonly operationId: string }
  | {
      readonly kind: "queueResume";
      readonly operationId: string;
      readonly interruptId: string;
      readonly releaseConfirmed?: boolean;
    };

export interface StartInterruptReceipt {
  readonly operationId: string;
  readonly status: "prevented" | "requested" | "stale";
  readonly executionId?: string | null;
  readonly interruptId?: string | null;
}

export interface QueueResumeReceipt {
  readonly operationId: string;
  readonly interruptId: string;
  readonly status: "released" | "stale";
}
